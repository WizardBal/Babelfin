using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Serialization;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Engine.Languages;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Playback;
using Jellyfin.Plugin.Babelfin.Resolution;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Storage;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using SelectionPreference = Jellyfin.Plugin.Babelfin.Engine.Selection.Preference;

namespace Babelfin.Engine.Tests.Regression;

[Collection("Babelfin process globals")]
public sealed class BackupRetentionAndMemoryScopeTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "babelfin-retention-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    [Fact]
    public void Plugin_RepeatedStartupWithUnchangedDowngradeConfig_DeduplicatesBackup()
    {
        using var host = new LocalStorageTestHost();
        _tempDirs.Add(host.Folder);

        var paths = CallProxy.Create<IApplicationPaths>((method, _) => method.ReturnType == typeof(string) ? host.Folder : null).Proxy;
        var serializer = CallProxy.Create<IXmlSerializer>((method, args) =>
        {
            if (method.Name == "DeserializeFromFile")
            {
                using var input = File.OpenRead(args.OfType<string>().Last());
                return new XmlSerializer(args.OfType<Type>().Single()).Deserialize(input);
            }

            if (method.Name == "SerializeToFile")
            {
                using var output = File.Create(args.OfType<string>().Last());
                var value = args.OfType<BasePluginConfiguration>().Single();
                new XmlSerializer(value.GetType()).Serialize(output, value);
            }

            return null;
        }).Proxy;

        var firstConfig = new PluginConfiguration { ConfigVersion = 999, Enabled = true };
        var plugin1 = host.CreatePlugin(firstConfig);
        var backups = Directory.GetFiles(plugin1.BackupsFolder, "settings-version999-*.xml");
        Assert.Single(backups);

        // Second startup with identical XML bytes does not write another duplicate backup.
        var plugin2 = new Plugin(paths, serializer);
        backups = Directory.GetFiles(plugin2.BackupsFolder, "settings-version999-*.xml");
        Assert.Single(backups);

        // Changing the downgrade XML on disk produces one new distinct backup.
        var modified = new PluginConfiguration { ConfigVersion = 999, Enabled = false };
        using (var output = File.Create(plugin2.ConfigurationFilePath))
        {
            new XmlSerializer(typeof(PluginConfiguration)).Serialize(output, modified);
        }

        var plugin3 = new Plugin(paths, serializer);
        backups = Directory.GetFiles(plugin3.BackupsFolder, "settings-version999-*.xml");
        Assert.Equal(2, backups.Length);
    }

    [Fact]
    public void BackupRetention_PruneNewest_KeepsNewestEntriesAndLeavesUnrelatedFiles()
    {
        var folder = NewTempDir();
        for (var i = 0; i < 25; i++)
        {
            var path = Path.Combine(folder, $"settings-version99-20261129-{i:D2}.xml");
            File.WriteAllText(path, $"backup-{i}");
            File.SetLastWriteTimeUtc(path, T0.AddMinutes(i));
        }

        var unrelated = Path.Combine(folder, "keep-me.json");
        File.WriteAllText(unrelated, "{}");

        BackupRetention.PruneNewest(folder, "settings-version99-*.xml", keep: 20);

        var remaining = Directory.GetFiles(folder, "settings-version99-*.xml")
            .Select(Path.GetFileName)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(20, remaining.Length);
        Assert.DoesNotContain("settings-version99-20261129-00.xml", remaining);
        Assert.DoesNotContain("settings-version99-20261129-04.xml", remaining);
        Assert.Contains("settings-version99-20261129-05.xml", remaining);
        Assert.Contains("settings-version99-20261129-24.xml", remaining);
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public void QuarantineAndDeletedArchives_PruneToBoundedKeepCount()
    {
        var folder = NewTempDir();
        var userId = Guid.NewGuid();
        var basePath = Path.Combine(folder, "users", userId.ToString("N") + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(basePath)!);

        for (var i = 0; i < 23; i++)
        {
            File.WriteAllText(basePath, "{invalid");
            var archived = AtomicJsonFile.QuarantineCorrupt(basePath, null, NullLogger.Instance);
            Assert.NotNull(archived);
            File.SetLastWriteTimeUtc(archived!, T0.AddMinutes(i));
        }

        var corruptRemaining = Directory.GetFiles(Path.GetDirectoryName(basePath)!, userId.ToString("N") + ".json.corrupt-*");
        Assert.Equal(BackupRetention.DefaultKeepCount, corruptRemaining.Length);

        var store = new PersonStore(folder, NullLogger<PersonStore>.Instance);
        var deletedId = Guid.NewGuid();
        var deletedBase = store.FilePath(deletedId);
        for (var i = 0; i < 22; i++)
        {
            var pre = deletedBase + ".deleted-" + (T0.AddMinutes(i).Ticks) + "-" + i;
            File.WriteAllText(pre, "{}");
            File.SetLastWriteTimeUtc(pre, T0.AddMinutes(i));
        }

        store.Save(new PersonSettings { UserId = deletedId });
        Assert.True(store.Delete(deletedId));

        var deletedRemaining = Directory.GetFiles(Path.GetDirectoryName(deletedBase)!, deletedId.ToString("N") + ".json.deleted-*");
        Assert.Equal(BackupRetention.DefaultKeepCount, deletedRemaining.Length);
    }

    [Fact]
    public void TrackChangeRecorder_ManualOnlyOverrides_PrunesOldestBeyondCap_WhilePreservingExplicitAndActive()
    {
        using var host = new LocalStorageTestHost();
        _tempDirs.Add(host.Folder);
        host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion, Enabled = true });

        var user = new User("Collector", "Default", "Default") { Id = Guid.NewGuid() };
        var doc = new PersonSettings { UserId = user.Id, Enabled = true };
        var oldestExplicit = new ItemOverride
        {
            ItemId = Guid.NewGuid().ToString("N"),
            Scope = OverrideScope.Title,
            Name = "Explicit Old",
            Settings = new SettingsLayer { Format = FormatPreference.TextOnly },
            Manual = new ManualMemory { At = T0.AddDays(-100), SubtitlesOff = true },
            UpdatedAt = T0.AddDays(-100),
        };
        doc.Overrides.Add(oldestExplicit);

        var firstManualId = Guid.NewGuid();
        for (var i = 0; i < TrackChangeRecorder.MaxManualOnlyOverrides + 5; i++)
        {
            var id = i == 0 ? firstManualId : Guid.NewGuid();
            doc.Overrides.Add(new ItemOverride
            {
                ItemId = id.ToString("N"),
                Scope = OverrideScope.Series,
                Name = $"Series {i}",
                Settings = new SettingsLayer(),
                Manual = new ManualMemory { At = T0.AddMinutes(i), SubtitlesOff = true },
                UpdatedAt = T0.AddMinutes(i),
            });
        }

        var store = new FakePersonStore();
        store.Save(doc);

        var movieId = Guid.NewGuid();
        var item = new Movie { Id = movieId, Name = "Newest Pick" };
        var context = ItemContext.None with { ItemId = movieId, Name = item.Name, Kind = ContentKind.Movie };
        var resolved = ProfileResolver.Resolve(doc, new PluginConfiguration(), context, LanguageTable.Default);
        var resolver = CallProxy.Create<IProfileResolver>((method, _) =>
            method.Name == nameof(IProfileResolver.Resolve) ? resolved : null).Proxy;

        var source = new MediaSourceInfo
        {
            Id = "src1",
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "en", Codec = "aac" },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "ja", Codec = "aac" },
            },
        };

        var recorder = new TrackChangeRecorder(resolver, store, new ListActivityLog(), NullLogger<TrackChangeRecorder>.Instance);
        var recorded = recorder.Record(user, item, source, audioIndex: 2, subtitleIndex: -1, previousAudio: 1, previousSubtitle: -1, client: "Jellyfin Web");
        Assert.NotNull(recorded);

        var updated = store.TryGet(user.Id)!;
        var manualOnly = updated.Overrides.Where(o => o.Settings.IsEmpty && o.Manual is not null).ToList();
        Assert.Equal(TrackChangeRecorder.MaxManualOnlyOverrides, manualOnly.Count);
        Assert.Contains(updated.Overrides, o => PersonSettings.SameId(o.ItemId, Guid.Parse(oldestExplicit.ItemId)));
        Assert.Contains(updated.Overrides, o => PersonSettings.SameId(o.ItemId, movieId));
        Assert.DoesNotContain(updated.Overrides, o => PersonSettings.SameId(o.ItemId, firstManualId));
    }

    [Fact]
    public void ItemContextBuilder_SkipsCollectionsUntilNeeded_AndRefreshesWhenCollectionRuleAdded()
    {
        var store = new FakePersonStore();
        var user = ApiSafetyHost.Person();
        store.Save(new PersonSettings { UserId = user.Id });

        var collectionId = Guid.NewGuid();
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Hidden From Collection Scan" };
        var collectionCalls = 0;

        var library = CallProxy.Create<ILibraryManager>((method, _) =>
            method.Name == nameof(ILibraryManager.GetCollectionFolders) ? new List<Folder>() : null).Proxy;
        var collections = CallProxy.Create<ICollectionManager>((method, _) =>
        {
            if (method.Name == nameof(ICollectionManager.GetCollectionsContainingItem))
            {
                collectionCalls++;
                return new[] { new BoxSet { Id = collectionId, Name = "Studio Classics" } };
            }

            return null;
        }).Proxy;

        using var builder = new ItemContextBuilder(library, collections, new FakeLibraryFacts(), NullLogger<ItemContextBuilder>.Instance, store);

        // No collection rules exist anywhere: collection lookups stay at zero across misses and cache hits.
        var first = builder.Build(movie, user);
        var second = builder.Build(movie, user);
        Assert.Equal(0, collectionCalls);
        Assert.Empty(first.CollectionIds);
        Assert.Empty(second.CollectionIds);

        // Adding a collection override upgrades the cached item entry immediately without waiting 5 minutes.
        store.Update(user.Id, current =>
        {
            var copy = current!.Clone();
            copy.Overrides.Add(new ItemOverride
            {
                ItemId = collectionId.ToString("N"),
                Scope = OverrideScope.Collection,
                Settings = new SettingsLayer { Sdh = SelectionPreference.Prefer },
            });
            return copy;
        });

        var upgraded = builder.Build(movie, user);
        Assert.Equal(1, collectionCalls);
        Assert.Equal(new[] { collectionId }, upgraded.CollectionIds);

        // Subsequent reads reuse the upgraded cache entry without repeating the collection lookup.
        var cached = builder.Build(movie, user);
        Assert.Equal(1, collectionCalls);
        Assert.Equal(new[] { collectionId }, cached.CollectionIds);
    }
}
