using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Babelfin.Engine.Tests.Regression;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Languages;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Playback;
using Jellyfin.Plugin.Babelfin.Resolution;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Babelfin.Engine.Tests.Settings.Ctx;

namespace Babelfin.Engine.Tests.Settings;

/// <summary>
/// Upgrade-regression tests protecting existing users across configuration/person schema migrations (R1)
/// and the full end-to-end preference precedence chain (R2).
/// </summary>
[Collection(ProcessGlobalsCollection.Name)]
public sealed class UpgradeMigrationRegressionTests : IDisposable
{
    private readonly LocalStorageTestHost _host = new();

    public void Dispose() => _host.Dispose();

    private static MediaSourceInfo MultiLanguageSource() => new()
    {
        Id = "precedence-source",
        Path = "/media/Anime/Skyward Lantern Voyage/S01E01.mkv",
        DefaultAudioStreamIndex = 1,
        DefaultSubtitleStreamIndex = 11,
        MediaStreams = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
            new() { Index = 1, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2, IsDefault = true },
            new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            new() { Index = 3, Type = MediaStreamType.Audio, Language = "fre", Codec = "aac", Channels = 2 },
            new() { Index = 4, Type = MediaStreamType.Audio, Language = "ger", Codec = "aac", Channels = 2 },
            new() { Index = 5, Type = MediaStreamType.Audio, Language = "spa", Codec = "aac", Channels = 2 },
            new() { Index = 6, Type = MediaStreamType.Audio, Language = "kor", Codec = "aac", Channels = 2 },
            new() { Index = 7, Type = MediaStreamType.Audio, Language = "ita", Codec = "aac", Channels = 2 },
            new() { Index = 10, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "srt", Title = "Signs & Songs", IsForced = true },
            new() { Index = 11, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "srt", Title = "Full Dialogue", IsDefault = true },
            new() { Index = 12, Type = MediaStreamType.Subtitle, Language = "fre", Codec = "srt", Title = "Full Dialogue" },
            new() { Index = 13, Type = MediaStreamType.Subtitle, Language = "ger", Codec = "srt", Title = "Full Dialogue" },
        },
    };

    private static Episode MakeEpisode(Guid? id = null) => new()
    {
        Id = id ?? Ids.Item,
        Name = "Episode 1",
        SeriesId = Ids.Series,
        SeasonId = Ids.Season,
        SeriesName = "Skyward Lantern Voyage",
    };

    private static User MakeUser(Guid? id = null, string name = "Viewer") => new(name, "Default", "Default")
    {
        Id = id ?? Ids.Person,
        SubtitleLanguagePreference = "eng",
    };

    private static IProfileResolver StaticResolver(PersonSettings person, PluginConfiguration config, ItemContext context)
        => CallProxy.Create<IProfileResolver>((method, args) =>
        {
            if (method.Name != nameof(IProfileResolver.Resolve))
            {
                return null;
            }

            return Ctx.Resolve(person, config, context);
        }).Proxy;

    // ── R1: Settings Schema Preservation & Upgrade Migrations ────────────

    [Fact]
    public void PluginConfigurationUpgradeChainFromVersions1Through8PreservesUserDataAndWritesBackup()
    {
        foreach (var startVersion in new[] { 1, 2, 3, 5, 8 })
        {
            using var isolated = new LocalStorageTestHost();
            var legacy = new PluginConfiguration
            {
                ConfigVersion = startVersion,
                ManualChangeAfterSeconds = 9,
                ServedWindowMinutes = 45,
                AutoplayWindowSeconds = 180,
                LibraryFactsRefreshDays = 7,
            };
            legacy.Keywords.PartialWords.Add("custom-partial-v" + startVersion);
            legacy.LanguageAliases.Add(new LanguageAlias { Raw = "aliasv" + startVersion, Code = "ja" });
            legacy.AppModes.Add(new AppMode { Client = "Custom Player v" + startVersion, Mode = AppModeKind.ReplaceUnlessManual });
            if (startVersion == 2)
            {
                legacy.ReplaceRequestIndices = true;
            }

            var plugin = isolated.CreatePlugin(legacy);
            var upgraded = plugin.Configuration;

            Assert.Equal(PluginConfiguration.CurrentVersion, upgraded.ConfigVersion);
            Assert.Contains("custom-partial-v" + startVersion, upgraded.Keywords.PartialWords);
            Assert.Contains(upgraded.LanguageAliases, a => a.Raw == "aliasv" + startVersion && a.Code == "ja");
            var customApp = upgraded.FindAppMode("Custom Player v" + startVersion);
            Assert.NotNull(customApp);
            Assert.Equal(AppModeKind.ReplaceUnlessManual, customApp!.Mode);
            Assert.Equal(9, upgraded.ManualChangeAfterSeconds);
            Assert.Equal(45, upgraded.ServedWindowMinutes);
            Assert.Equal(180, upgraded.AutoplayWindowSeconds);
            Assert.Equal(7, upgraded.LibraryFactsRefreshDays);
            Assert.Null(upgraded.ReplaceRequestIndices);
            Assert.NotNull(upgraded.FindAppMode("Jellyfin for Android"));
            Assert.NotNull(upgraded.FindAppMode("Jellyfin Desktop"));
            var upgradedXml = File.ReadAllText(plugin.ConfigurationFilePath, Encoding.UTF8);
            Assert.DoesNotContain("ActivityRetentionDays", upgradedXml, StringComparison.Ordinal);
            Assert.DoesNotContain("ReplaceRequestIndices", upgradedXml, StringComparison.Ordinal);

            var backupDir = Path.Combine(isolated.Folder, "babelfin", "backups");
            Assert.True(Directory.Exists(backupDir), $"Expected pre-upgrade backup folder for v{startVersion}");
            var backups = Directory.GetFiles(backupDir, "*.xml");
            Assert.NotEmpty(backups);
            var backupContent = File.ReadAllText(backups[0], Encoding.UTF8);
            Assert.Contains($"<ConfigVersion>{startVersion}</ConfigVersion>", backupContent, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PersonMigrationsV1ToV4ArchivesLegacyRulesActivatesGenresOnceAndIsIdempotent()
    {
        var store = _host.Store;
        var userId = Guid.NewGuid();
        var olderTime = new DateTime(2026, 9, 1, 10, 0, 0, DateTimeKind.Utc);
        var newerTime = new DateTime(2026, 10, 1, 10, 0, 0, DateTimeKind.Utc);

        var legacy = new PersonSettings
        {
            SchemaVersion = 1,
            UserId = userId,
            UserName = "LegacyUser",
            HandleNextEpisode = false,
            Everyday = new SettingsLayer
            {
                Understood = new[] { "en" },
                Reads = new[] { "en" },
                TieBreaks = new[] { TieBreak.MoreChannels },
            },
            Locks = new SettingsLayer { AudioChain = Chain(Lang("de")) },
            CollectionOrder = new List<string> { Ids.N(Ids.Cloudvale) },
            SmartRules = new List<SmartRule>
            {
                Rule("SingleGenre", new SettingsLayer { AudioChain = Chain(Lang("ja")) }, When(ConditionKind.Genre, "Anime")),
                new()
                {
                    Id = "or-genre",
                    Name = "DualGenre",
                    Match = RuleMatch.Any,
                    Conditions = new List<RuleCondition> { When(ConditionKind.Genre, "Sci-Fi", "Fantasy") },
                    Settings = new SettingsLayer { WhenAudioNotUnderstood = SubtitleWant.PartialOnly },
                },
                Rule("HiddenTitleRule", new SettingsLayer { AudioChain = Chain(Lang("fr")) }, When(ConditionKind.TitleMatches, "^Special")),
            },
            Overrides = new List<ItemOverride>
            {
                Override(Ids.Cloudvale, OverrideScope.Collection, new SettingsLayer { AudioChain = Chain(Lang("es")) }),
                new()
                {
                    ItemId = Ids.N(Ids.Series),
                    Scope = OverrideScope.Series,
                    Name = "Reconciled Show",
                    UpdatedAt = newerTime,
                    Settings = new SettingsLayer
                    {
                        AudioChain = Chain(Lang("ko")),
                        TieBreaks = new[] { TieBreak.Lossless },
                    },
                    Manual = new ManualMemory
                    {
                        At = olderTime,
                        Audio = new RememberedTrack { Language = "en", Kind = "normal" },
                        Subtitle = new RememberedTrack { Language = "fr", Kind = "full" },
                    },
                },
            },
        };

        var filePath = store.FilePath(userId);
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        var rawBefore = JsonSerializer.SerializeToUtf8Bytes(legacy, BabelfinJson.Options);
        File.WriteAllBytes(filePath, rawBefore);

        var loaded = store.TryGet(userId);
        Assert.NotNull(loaded);
        Assert.Equal(PersonSettings.CurrentSchemaVersion, loaded!.SchemaVersion);
        Assert.True(loaded.HandleNextEpisode);

        // Active genre rows: Anime, Sci-Fi, Fantasy; non-genre rule archived.
        Assert.Equal(new[] { "Anime", "Sci-Fi", "Fantasy" }, loaded.SmartRules.Select(r => r.Name).ToArray());
        Assert.Contains(loaded.Retired.GenreRules, r => r.Name == "SingleGenre");
        Assert.Contains(loaded.Retired.GenreRules, r => r.Name == "DualGenre");
        Assert.Contains(loaded.Retired.Rules, r => r.Name == "HiddenTitleRule");

        // Hidden collections, order, locks, and retired everyday/override fields preserved losslessly.
        Assert.Single(loaded.Retired.Collections, c => PersonSettings.SameId(c.ItemId, Ids.Cloudvale));
        Assert.DoesNotContain(loaded.Overrides, o => o.Scope == OverrideScope.Collection);
        Assert.Equal(new[] { Ids.N(Ids.Cloudvale) }, loaded.Retired.CollectionOrder);
        Assert.Empty(loaded.CollectionOrder);
        Assert.True(loaded.Locks.IsEmpty);
        Assert.Equal("de", loaded.Retired.Locks.AudioChain![0].Language);
        Assert.Null(loaded.Everyday.TieBreaks);
        Assert.Contains(loaded.Retired.Layers, l => l.Location == "everyday" && l.Settings.TieBreaks is { Length: 1 });

        // Override reconciliation: newer explicit AudioChain cleared older manual audio, kept untouched manual subtitle.
        var seriesOverride = loaded.FindOverride(Ids.Series);
        Assert.NotNull(seriesOverride);
        Assert.Equal("ko", seriesOverride!.Settings.AudioChain![0].Language);
        Assert.Null(seriesOverride.Settings.TieBreaks);
        Assert.NotNull(seriesOverride.Manual);
        Assert.Null(seriesOverride.Manual!.Audio);
        Assert.Equal("fr", seriesOverride.Manual.Subtitle!.Language);

        // Pre-migration backup holds exact original bytes alongside the person file (*.bak).
        var usersDir = Path.GetDirectoryName(filePath)!;
        var backups = Directory.GetFiles(usersDir, "*.bak");
        var backup = Assert.Single(backups);
        Assert.Equal(rawBefore, File.ReadAllBytes(backup));

        // Reloading via a fresh store is completely idempotent and writes no second backup.
        var notesBeforeReload = loaded.MigrationNotes.ToArray();
        var reloaded = _host.Store.TryGet(userId)!;
        Assert.False(PersonMigrations.Upgrade(reloaded));
        Assert.Equal(notesBeforeReload, reloaded.MigrationNotes);
        Assert.Equal(loaded.SmartRules.Select(r => r.Id), reloaded.SmartRules.Select(r => r.Id));
        Assert.Single(Directory.GetFiles(usersDir, "*.bak"));
    }

    [Fact]
    public void CurrentSchemaReloadPreservesExplicitHandleNextEpisodeFalseAndManualOrderWithoutExtraBackup()
    {
        var store = _host.Store;
        var userId = Guid.NewGuid();
        var epoch = Guid.NewGuid();
        var doc = new PersonSettings
        {
            SchemaVersion = PersonSettings.CurrentSchemaVersion,
            UserId = userId,
            UserName = "CurrentUser",
            HandleNextEpisode = false,
            Everyday = new SettingsLayer { Understood = new[] { "en" }, Reads = new[] { "en" } },
            Overrides = new List<ItemOverride>
            {
                new()
                {
                    ItemId = Ids.N(Ids.Series),
                    Scope = OverrideScope.Series,
                    Name = "Ordered Show",
                    Manual = new ManualMemory
                    {
                        Audio = new RememberedTrack { Language = "ja", Kind = "normal" },
                        SubtitlesOff = true,
                        At = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc),
                        Client = "Jellyfin Web",
                        AudioOrderEpoch = epoch,
                        AudioOrder = 42,
                        SubtitleOrderEpoch = epoch,
                        SubtitleOrder = 43,
                    },
                },
            },
        };
        store.Save(doc);

        var reloaded = _host.Store.TryGet(userId);
        Assert.NotNull(reloaded);
        Assert.Equal(PersonSettings.CurrentSchemaVersion, reloaded!.SchemaVersion);
        Assert.False(reloaded.HandleNextEpisode);
        var manual = Assert.Single(reloaded.Overrides).Manual!;
        Assert.Equal(epoch, manual.AudioOrderEpoch);
        Assert.Equal(42, manual.AudioOrder);
        Assert.Equal(epoch, manual.SubtitleOrderEpoch);
        Assert.Equal(43, manual.SubtitleOrder);
        Assert.True(manual.SubtitlesOff);

        var usersDir = Path.GetDirectoryName(store.FilePath(userId))!;
        Assert.Empty(Directory.GetFiles(usersDir, "*.bak"));
    }

    [Fact]
    public void LegacyV0181AdminExportImportsUpgradesAndResolvesRealTrackDecisionsEndToEnd()
    {
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "v0181-admin-export.json");
        Assert.True(File.Exists(fixturePath), "Fixture file must be copied to test output.");
        var export = JsonSerializer.Deserialize<ExportDocument>(File.ReadAllText(fixturePath, Encoding.UTF8), BabelfinJson.Options)!;
        Assert.NotNull(export.Admin);
        Assert.Equal(8, export.Admin!.ConfigVersion);

        // Attach a legacy schema-2 user representing a real user exported from v0.18.1.
        var aliceId = Guid.NewGuid();
        var legacyAlice = new PersonSettings
        {
            SchemaVersion = 2,
            UserId = aliceId,
            UserName = "Alice",
            HandleNextEpisode = false,
            Everyday = new SettingsLayer
            {
                Understood = new[] { "en" },
                Reads = new[] { "en" },
                WhenAudioNotUnderstood = SubtitleWant.Full,
                WhenAudioUnderstood = SubtitleWant.PartialOnly,
            },
            Retired = new RetiredPersonSettings
            {
                GenreRules = new List<SmartRule>
                {
                    Rule("AnimeGenre", new SettingsLayer { AudioChain = Chain(Lang("ja"), Step(AudioStepKind.FileDefault)) }, When(ConditionKind.Genre, "Anime")),
                },
            },
        };
        export.Users.Add(legacyAlice);

        PluginConfiguration? importedAdmin = null;
        var store = _host.Store;
        var targets = new[] { new ImportTargetUser(aliceId, "Alice") };
        var preview = ImportPlanner.Run(export, new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion }, targets, store, LanguageTable.Default, cfg => importedAdmin = cfg, dryRun: false);

        Assert.True(preview.Applied);
        Assert.NotNull(importedAdmin);
        Assert.Equal(PluginConfiguration.CurrentVersion, importedAdmin!.ConfigVersion);
        Assert.NotNull(importedAdmin.FindAppMode("Jellyfin for Android"));

        var storedAlice = store.TryGet(aliceId);
        Assert.NotNull(storedAlice);
        Assert.Equal(PersonSettings.CurrentSchemaVersion, storedAlice!.SchemaVersion);
        Assert.True(storedAlice.HandleNextEpisode);
        Assert.Contains(storedAlice.SmartRules, r => r.Name == "Anime");

        var plugin = _host.CreatePlugin(importedAdmin);
        var context = Ctx.Episode(libraryName: "Shows", original: "ja", genres: new[] { "Anime" });
        var decider = new EngineTrackDecider(StaticResolver(storedAlice, plugin.Configuration, context), NullLogger<EngineTrackDecider>.Instance);
        var decision = decider.Decide(MakeEpisode(), MultiLanguageSource(), MakeUser(aliceId, "Alice"));

        Assert.NotNull(decision);
        Assert.Equal(2, decision!.AudioIndex);
        Assert.Equal(11, decision.SubtitleIndex);
    }

    [Fact]
    public void MixedServerUpgradeUpgradesLegacyUserWhileKeepingFutureSchemaUserReadOnly()
    {
        var store = _host.Store;
        var legacyId = Guid.NewGuid();
        var futureId = Guid.NewGuid();
        var corruptId = Guid.NewGuid();

        var legacyDoc = new PersonSettings
        {
            SchemaVersion = 1,
            UserId = legacyId,
            UserName = "LegacyViewer",
            HandleNextEpisode = false,
            Everyday = new SettingsLayer
            {
                Understood = new[] { "en" },
                Reads = new[] { "en" },
                AudioChain = Chain(Lang("ja"), Step(AudioStepKind.FileDefault)),
                WhenAudioNotUnderstood = SubtitleWant.Full,
            },
        };
        var futureJson = $"{{\"schemaVersion\":{PersonSettings.CurrentSchemaVersion + 3},\"userId\":\"{futureId:N}\",\"userName\":\"FutureViewer\",\"everyday\":{{\"understood\":[\"en\"],\"reads\":[\"en\"]}},\"futureFlag\":true}}";
        var futureBytes = Encoding.UTF8.GetBytes(futureJson);

        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath(legacyId))!);
        File.WriteAllBytes(store.FilePath(legacyId), JsonSerializer.SerializeToUtf8Bytes(legacyDoc, BabelfinJson.Options));
        File.WriteAllBytes(store.FilePath(futureId), futureBytes);
        File.WriteAllText(store.FilePath(corruptId), "{not valid json", Encoding.UTF8);

        var freshStore = _host.Store;
        var upgradedLegacy = freshStore.TryGet(legacyId);
        Assert.NotNull(upgradedLegacy);
        Assert.Equal(PersonSettings.CurrentSchemaVersion, upgradedLegacy!.SchemaVersion);
        Assert.True(upgradedLegacy.HandleNextEpisode);

        // Future-schema user is read-only and untouched on disk.
        var conflict = freshStore.Conflict(futureId, writing: true);
        Assert.NotNull(conflict);
        Assert.Equal(futureBytes, File.ReadAllBytes(freshStore.FilePath(futureId)));
        Assert.False(freshStore.Update(futureId, _ => new PersonSettings { UserId = futureId, UserName = "Overwrite" }));
        Assert.Equal(futureBytes, File.ReadAllBytes(freshStore.FilePath(futureId)));

        // Corrupt user fails cleanly without preventing legacy user's track decisions.
        Assert.Null(freshStore.TryGet(corruptId));
        var config = new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion };
        _host.CreatePlugin(config);
        var decider = new EngineTrackDecider(StaticResolver(upgradedLegacy, config, Ctx.Episode(original: "ja")), NullLogger<EngineTrackDecider>.Instance);
        var decision = decider.Decide(MakeEpisode(), MultiLanguageSource(), MakeUser(legacyId, "LegacyViewer"));
        Assert.NotNull(decision);
        Assert.Equal(2, decision!.AudioIndex);
        Assert.Equal(11, decision.SubtitleIndex);
    }

    // ── R2: Existing Preference Precedence Chain End-to-End ──────────────

    [Fact]
    public void SevenLayerPrecedenceLadderResolvesFromTitleDownToVideoDefaultStepByStep()
    {
        var config = new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion };
        config.Starter.Enabled = true;
        config.Everyday.AudioChain = Chain(Lang("es"), Step(AudioStepKind.FileDefault));
        config.Everyday.WhenAudioNotUnderstood = SubtitleWant.Full;

        var person = Ctx.Person(new[] { "en" }, new[] { "en" });
        person.PerLibrary = true;
        person.Everyday.WhenAudioNotUnderstood = SubtitleWant.Full;
        person.Libraries.Add(MyLibrary(Ids.Anime, new SettingsLayer { AudioChain = Chain(Lang("de"), Step(AudioStepKind.FileDefault)) }));
        person.SmartRules.Add(Rule("Action", new SettingsLayer { AudioChain = Chain(Lang("fr"), Step(AudioStepKind.FileDefault)) }, When(ConditionKind.Genre, "Action")));
        person.Overrides.Add(Override(Ids.Series, OverrideScope.Series, new SettingsLayer(), new ManualMemory
        {
            Audio = new RememberedTrack { Language = "it", Kind = "normal" },
            At = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
        }));
        person.Overrides.Add(Override(Ids.Item, OverrideScope.Title, new SettingsLayer { AudioChain = Chain(Lang("ko"), Step(AudioStepKind.FileDefault)) }));

        _host.CreatePlugin(config);
        var animeFacts = Facts(Ids.Anime, "Anime", detected: true, usual: "ja");
        var context = Ctx.Episode(libraryName: "Anime", libraryId: Ids.Anime, original: "ja", genres: new[] { "Action" }, facts: animeFacts);
        var episode = MakeEpisode();
        var user = MakeUser();

        TrackDecision? Run() => new EngineTrackDecider(StaticResolver(person, config, context), NullLogger<EngineTrackDecider>.Instance)
            .Decide(episode, MultiLanguageSource(), user);

        // Remembered switch (#7 Italian) wins while active on the engine.
        var withManualAndTitle = Run();
        Assert.NotNull(withManualAndTitle);
        Assert.Equal(7, withManualAndTitle!.AudioIndex);

        // Strip Manual -> Title override (#6 Korean) wins over Genre (#3 French)
        person.Overrides.RemoveAll(o => o.Scope == OverrideScope.Series);
        Assert.Equal(6, Run()!.AudioIndex);

        // Strip Title override -> Genre rule (#3 French) wins over Library (#4 German)
        person.Overrides.Clear();
        Assert.Equal(3, Run()!.AudioIndex);

        // Strip Genre rule -> Library default (#4 German) wins over Server default (#5 Spanish)
        person.SmartRules.Clear();
        Assert.Equal(4, Run()!.AudioIndex);

        // Strip Library default -> Server Everyday default (#5 Spanish) wins over Starter (#2 Japanese)
        person.Libraries.Clear();
        person.PerLibrary = false;
        Assert.Equal(5, Run()!.AudioIndex);

        // Strip Server Everyday AudioChain -> Starter rule (OriginalAudio Anime library -> #2 Japanese) wins over Video default
        config.Everyday.AudioChain = null;
        Assert.Equal(2, Run()!.AudioIndex);

        // Disable Starter & clear subtitle wants -> Video default (null pass-through)
        config.Starter.Enabled = false;
        config.Everyday.WhenAudioNotUnderstood = null;
        person.Everyday.WhenAudioNotUnderstood = null;
        Assert.Null(Run());
    }

    [Fact]
    public void FieldByFieldPartialOverridesInheritUnsetFieldsFromLowerLayers()
    {
        var config = new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion };
        var person = Ctx.Person(new[] { "en" }, new[] { "en" });
        person.PerLibrary = true;
        person.Libraries.Add(MyLibrary(Ids.Anime, new SettingsLayer { SubtitleLanguages = new[] { "de", "fr" } }));
        person.SmartRules.Add(Rule("Action", new SettingsLayer { WhenAudioNotUnderstood = SubtitleWant.Full }, When(ConditionKind.Genre, "Action")));
        person.Overrides.Add(Override(Ids.Series, OverrideScope.Series, new SettingsLayer(), new ManualMemory
        {
            Subtitle = new RememberedTrack { Language = "fr", Kind = "full" },
            At = new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc),
        }));
        person.Overrides.Add(Override(Ids.Item, OverrideScope.Title, new SettingsLayer { AudioChain = Chain(Lang("ko"), Step(AudioStepKind.FileDefault)) }));

        _host.CreatePlugin(config);
        var context = Ctx.Episode(libraryName: "Anime", libraryId: Ids.Anime, original: "ja", genres: new[] { "Action" });
        var resolved = Ctx.Resolve(person, config, context);

        Assert.Equal("your settings for this title", resolved.Sources[SettingsFields.AudioChain]);
        Assert.Contains("Action", resolved.Sources[SettingsFields.WhenAudioNotUnderstood], StringComparison.Ordinal);
        Assert.Equal("your Anime library settings", resolved.Sources[SettingsFields.SubtitleLanguages]);
        Assert.Equal(ProfileResolver.PersonEverydayLabel, resolved.Sources[SettingsFields.Understood]);
        Assert.Equal("fr", resolved.Manual!.Subtitle!.Language);

        var decider = new EngineTrackDecider(StaticResolver(person, config, context), NullLogger<EngineTrackDecider>.Instance);
        var decision = decider.Decide(MakeEpisode(), MultiLanguageSource(), MakeUser());

        Assert.NotNull(decision);
        Assert.Equal(6, decision!.AudioIndex);      // Title override -> Korean
        Assert.Equal(12, decision.SubtitleIndex);   // Manual memory -> French full (overriding Library's German first choice)

        // Removing the manual subtitle lets Library's SubtitleLanguages ("de", "fr") + Genre's Full want pick German (#13).
        person.Overrides.RemoveAll(o => o.Scope == OverrideScope.Series);
        var withoutManual = decider.Decide(MakeEpisode(), MultiLanguageSource(), MakeUser());
        Assert.NotNull(withoutManual);
        Assert.Equal(6, withoutManual!.AudioIndex);
        Assert.Equal(13, withoutManual.SubtitleIndex);
    }

    [Fact]
    public void ExplicitTitleOverrideSavedAfterManualMemoryBeatsManualWhileManualBeatsLowerLayers()
    {
        var config = new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion };
        var person = Ctx.Person(new[] { "en" }, new[] { "en" });
        person.SmartRules.Add(Rule("Action", new SettingsLayer { AudioChain = Chain(Lang("fr"), Step(AudioStepKind.FileDefault)), WhenAudioNotUnderstood = SubtitleWant.Full }, When(ConditionKind.Genre, "Action")));
        person.Overrides.Add(new ItemOverride
        {
            ItemId = Ids.N(Ids.Series),
            Scope = OverrideScope.Series,
            Name = "Skyward Lantern Voyage",
            UpdatedAt = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc),
            Settings = new SettingsLayer(),
            Manual = new ManualMemory
            {
                Audio = new RememberedTrack { Language = "de", Kind = "normal" },
                Subtitle = new RememberedTrack { Language = "fr", Kind = "full" },
                At = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc),
            },
        });

        _host.CreatePlugin(config);
        var context = Ctx.Episode(libraryName: "Shows", original: "ja", genres: new[] { "Action" });
        var decider = new EngineTrackDecider(StaticResolver(person, config, context), NullLogger<EngineTrackDecider>.Instance);

        // Manual memory (German audio #4, French sub #12) beats Genre rule (French audio #3, English sub #11).
        var manualDecision = decider.Decide(MakeEpisode(), MultiLanguageSource(), MakeUser());
        Assert.NotNull(manualDecision);
        Assert.Equal(4, manualDecision!.AudioIndex);
        Assert.Equal(12, manualDecision.SubtitleIndex);

        // Saving an explicit Title override via OverrideEdits clears/replaces the conflicting manual choice on that override.
        var seriesOverride = person.FindOverride(Ids.Series)!;
        seriesOverride.Settings = new SettingsLayer
        {
            AudioChain = Chain(Lang("ko"), Step(AudioStepKind.FileDefault)),
            WhenAudioNotUnderstood = SubtitleWant.Full,
            SubtitleLanguages = new[] { "de" },
        };
        seriesOverride.UpdatedAt = new DateTime(2026, 11, 2, 10, 0, 0, DateTimeKind.Utc);
        person.SchemaVersion = 1;
        Assert.True(PersonMigrations.Upgrade(person));

        Assert.Null(seriesOverride.Manual);
        var explicitDecision = decider.Decide(MakeEpisode(), MultiLanguageSource(), MakeUser());
        Assert.NotNull(explicitDecision);
        Assert.Equal(6, explicitDecision!.AudioIndex);
        Assert.Equal(13, explicitDecision.SubtitleIndex);
    }

    [Fact]
    public void NeutralFreshInstallLeavesTracksToVideoWhileEnabledStarterRulesApplyAndFallbackCleanly()
    {
        var config = new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion };
        var person = Ctx.Person(new[] { "en" }, new[] { "en" });
        _host.CreatePlugin(config);

        var animeFacts = Facts(Ids.Anime, "Anime", detected: true, usual: "ja");
        var animeContext = Ctx.Episode(libraryName: "Anime", libraryId: Ids.Anime, original: "ja", genres: new[] { "Anime" }, facts: animeFacts);
        var mixedAnimeContext = Ctx.Episode(libraryName: "Shows", libraryId: Ids.Shows, original: "ja", genres: new[] { "Anime" });
        var unknownOriginalContext = Ctx.Episode(libraryName: "Shows", libraryId: Ids.Shows, original: null, genres: new[] { "Anime" });

        // Fresh install is strictly neutral (Starter.Enabled == false): passes everything through.
        Assert.False(config.Starter.Enabled);
        Assert.Null(new EngineTrackDecider(StaticResolver(person, config, animeContext), NullLogger<EngineTrackDecider>.Instance)
            .Decide(MakeEpisode(), MultiLanguageSource(), MakeUser()));

        // Explicitly enabling Starter activates OriginalAudio library and mixed-library Anime GenreRule.
        config.Starter.Enabled = true;
        var animeDecision = new EngineTrackDecider(StaticResolver(person, config, animeContext), NullLogger<EngineTrackDecider>.Instance)
            .Decide(MakeEpisode(), MultiLanguageSource(), MakeUser());
        Assert.NotNull(animeDecision);
        Assert.Equal(2, animeDecision!.AudioIndex);
        Assert.Equal(11, animeDecision.SubtitleIndex);

        var mixedDecision = new EngineTrackDecider(StaticResolver(person, config, mixedAnimeContext), NullLogger<EngineTrackDecider>.Instance)
            .Decide(MakeEpisode(), MultiLanguageSource(), MakeUser());
        Assert.NotNull(mixedDecision);
        Assert.Equal(2, mixedDecision!.AudioIndex);
        Assert.Equal(11, mixedDecision.SubtitleIndex);

        // When neither item original language nor library usual language is known, Starter falls cleanly to file default (#1 English),
        // keeping Jellyfin's subtitle policy untouched (VideoDefault -> null) since audio matches Jellyfin's default (#1).
        var unknownDecision = new EngineTrackDecider(StaticResolver(person, config, unknownOriginalContext), NullLogger<EngineTrackDecider>.Instance)
            .Decide(MakeEpisode(), MultiLanguageSource(), MakeUser());
        Assert.NotNull(unknownDecision);
        Assert.Equal(1, unknownDecision!.AudioIndex);
        Assert.Null(unknownDecision.SubtitleIndex);
        Assert.True(unknownDecision.Engine!.SubtitlesLeftToVideo);
    }

    [Fact]
    public void MultiUserResolutionIsolatesPerLibraryOverridesFromVideoDefaultOnSameMediaSource()
    {
        var config = new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion };
        _host.CreatePlugin(config);

        var userAId = Guid.NewGuid();
        var userBId = Guid.NewGuid();
        var userA = MakeUser(userAId, "Alice");
        var userB = MakeUser(userBId, "Bob");

        var docA = Ctx.Person(new[] { "en" }, new[] { "en" });
        docA.UserId = userAId;
        docA.UserName = "Alice";
        docA.PerLibrary = true;
        docA.Libraries.Add(MyLibrary(Ids.Anime, new SettingsLayer
        {
            AudioChain = Chain(Lang("ja"), Step(AudioStepKind.FileDefault)),
            WhenAudioNotUnderstood = SubtitleWant.Full,
        }));
        docA.Overrides.Add(Override(Ids.Item, OverrideScope.Title, new SettingsLayer(), new ManualMemory
        {
            Subtitle = new RememberedTrack { Language = "fr", Kind = "full" },
            At = new DateTime(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc),
        }));

        var docB = Ctx.Person(new[] { "en" }, new[] { "en" });
        docB.UserId = userBId;
        docB.UserName = "Bob";
        docB.PerLibrary = false;

        var store = new FakePersonStore();
        store.Save(docA);
        store.Save(docB);

        var context = Ctx.Episode(libraryName: "Anime", libraryId: Ids.Anime, original: "ja");
        var contextBuilder = CallProxy.Create<IItemContextBuilder>((method, _) => method.Name == nameof(IItemContextBuilder.Build) ? context : null).Proxy;
        var libraryFacts = CallProxy.Create<ILibraryFacts>().Proxy;
        var libraryManager = CallProxy.Create<ILibraryManager>().Proxy;
        using var cachedResolver = new CachedProfileResolver(store, contextBuilder, libraryFacts, libraryManager, null, NullLogger<CachedProfileResolver>.Instance);
        var decider = new EngineTrackDecider(cachedResolver, NullLogger<EngineTrackDecider>.Instance);

        var episode = MakeEpisode();
        var sharedSource = MultiLanguageSource();

        // Interleave Alice and Bob on the exact same BaseItem + MediaSourceInfo instance.
        var alice1 = decider.Decide(episode, sharedSource, userA);
        var bob1 = decider.Decide(episode, sharedSource, userB);
        var alice2 = decider.Decide(episode, sharedSource, userA);
        var bob2 = decider.Decide(episode, sharedSource, userB);

        Assert.NotNull(alice1);
        Assert.Equal((2, 12), (alice1!.AudioIndex, alice1.SubtitleIndex));
        Assert.Null(bob1);
        Assert.NotNull(alice2);
        Assert.Equal((2, 12), (alice2!.AudioIndex, alice2.SubtitleIndex));
        Assert.Null(bob2);
    }
}
