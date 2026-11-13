using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Xml.Serialization;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Plugin.Babelfin;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Storage;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>Atomic server settings, durable renames and durable backups.</summary>
[Collection("Preservation safety globals")]
public sealed class StorageDurabilityTests
{
    [Fact]
    public void ASerializerFailureMidwayLeavesThePreviousConfigurationByteIdenticalAndNoTempFile()
    {
        using var host = new ConfigurationHost();
        var plugin = host.CreatePlugin();
        var before = File.ReadAllBytes(plugin.ConfigurationFilePath);
        host.FailAfterPartialWrite = true;
        plugin.Configuration.CompatibilityMode = !plugin.Configuration.CompatibilityMode;

        Assert.Throws<IOException>(() => plugin.SaveConfiguration());

        // Jellyfin's own save truncates the file first; the atomic save leaves the previous bytes and no temp file.
        Assert.Equal(before, File.ReadAllBytes(plugin.ConfigurationFilePath));
        Assert.Empty(TempFiles(plugin));
        Assert.NotEmpty(host.PartialWrites);
        Assert.All(host.PartialWrites, path => Assert.NotEqual(Path.GetFullPath(plugin.ConfigurationFilePath), Path.GetFullPath(path)));
    }

    [Fact]
    public void ANormalSaveWritesExactlyTheSerializersBytesThroughATempFileBesideTheTarget()
    {
        using var host = new ConfigurationHost();
        var plugin = host.CreatePlugin();
        var stale = plugin.ConfigurationFilePath + ".stale123.tmp";
        File.WriteAllText(stale, "left by a crash");
        plugin.Configuration.CompatibilityMode = !plugin.Configuration.CompatibilityMode;

        plugin.SaveConfiguration();

        // Capture the save's own writes before the reference serialization below records another one.
        var saveWrites = host.Writes.ToList();
        var expected = Path.Combine(host.Folder, "expected.xml");
        host.Serializer.SerializeToFile(plugin.Configuration, expected);
        Assert.Equal(File.ReadAllBytes(expected), File.ReadAllBytes(plugin.ConfigurationFilePath));
        Assert.Empty(TempFiles(plugin));
        var written = Assert.Single(saveWrites);
        Assert.Equal(Path.GetDirectoryName(Path.GetFullPath(plugin.ConfigurationFilePath)), Path.GetDirectoryName(Path.GetFullPath(written)));
        Assert.EndsWith(".tmp", written, StringComparison.Ordinal);
    }

    [Fact]
    public void TheConfigurationFolderIsSyncedAfterTheRename()
    {
        using var host = new ConfigurationHost();
        var plugin = host.CreatePlugin();
        plugin.Configuration.CompatibilityMode = !plugin.Configuration.CompatibilityMode;
        var expected = plugin.Configuration.CompatibilityMode;
        var synced = new List<(string Folder, bool OnDisk)>();
        DirectorySync.Override = folder =>
        {
            // Read what the target holds at sync time: the rename must already have happened.
            using (var input = File.OpenRead(plugin.ConfigurationFilePath))
            {
                synced.Add((folder, ((PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(input)!).CompatibilityMode));
            }

            throw new IOException("A sync failure must not fail the save.");
        };
        try
        {
            plugin.SaveConfiguration();
        }
        finally
        {
            DirectorySync.Override = null;
        }

        var sync = Assert.Single(synced);
        Assert.Equal(Path.GetDirectoryName(Path.GetFullPath(plugin.ConfigurationFilePath)), sync.Folder);
        Assert.Equal(expected, sync.OnDisk);
    }

    [Fact]
    public void TrySyncNeverThrowsForAMissingFolderOrAFilePath()
    {
        var root = Path.Combine(Path.GetTempPath(), "babelfin-dirsync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "file.json");
        File.WriteAllText(file, "{}");

        Assert.False(DirectorySync.TrySync(Path.Combine(root, "missing", "folder")));
        var fileResult = DirectorySync.TrySync(file);
        Assert.False(DirectorySync.TrySync(null));
        Assert.False(DirectorySync.TrySync(string.Empty));
        var folderResult = DirectorySync.TrySync(root);
        if (OperatingSystem.IsWindows())
        {
            Assert.False(fileResult);
            Assert.False(folderResult);
        }
    }

    [Fact]
    public void WriteSucceedsWhenTheSyncHookThrowsAndSyncsOnlyAfterTheRename()
    {
        var root = Path.Combine(Path.GetTempPath(), "babelfin-dirsync-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "doc.json");
        AtomicJsonFile.Write(path, new PersonSettings { UserId = Guid.NewGuid() }, BabelfinJson.Options);
        var next = new PersonSettings { UserId = Guid.NewGuid() };
        var calls = new List<(string Folder, byte[] OnDisk)>();
        DirectorySync.Override = folder =>
        {
            calls.Add((folder, File.ReadAllBytes(path)));
            throw new IOException("sync failed");
        };
        try
        {
            AtomicJsonFile.Write(path, next, BabelfinJson.Options);
        }
        finally
        {
            DirectorySync.Override = null;
        }

        var call = Assert.Single(calls);
        Assert.Equal(Path.GetFullPath(root), call.Folder);
        Assert.Equal(Serialized(next), call.OnDisk);
        Assert.Equal(Serialized(next), File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
    }

    [Fact]
    public void DurableBackupsHaveTheSameBytesAndNeverReplaceAFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "babelfin-dirsync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var source = Path.Combine(root, "settings.json");
        var bytes = Encoding.UTF8.GetBytes("{ \"schemaVersion\": 1, \"note\": \"été\" }\r\n");
        File.WriteAllBytes(source, bytes);
        var target = source + ".schema-1-1.bak";

        AtomicJsonFile.CopyDurably(source, target);

        Assert.Equal(bytes, File.ReadAllBytes(target));
        File.WriteAllText(source, "changed");
        Assert.Throws<IOException>(() => AtomicJsonFile.CopyDurably(source, target));
        Assert.Equal(bytes, File.ReadAllBytes(target));
    }

    [Fact]
    public void TheUpgradeBackupOfTheConfigurationHasTheOriginalBytes()
    {
        using var host = new ConfigurationHost();
        var original = host.WriteInitial(new PluginConfiguration { ConfigVersion = 7 });
        var plugin = host.CreatePlugin(writeInitial: false);

        var backup = Assert.Single(Directory.GetFiles(plugin.BackupsFolder, "settings-version7-*.xml"));
        Assert.Equal(original, File.ReadAllBytes(backup));
    }

    private static byte[] Serialized(PersonSettings value)
    {
        using var stream = new MemoryStream();
        System.Text.Json.JsonSerializer.Serialize(stream, value, BabelfinJson.Options);
        return stream.ToArray();
    }

    private static string[] TempFiles(Plugin plugin)
        => Directory.GetFiles(Path.GetDirectoryName(plugin.ConfigurationFilePath)!, Path.GetFileName(plugin.ConfigurationFilePath) + ".*.tmp");

    private sealed class ConfigurationHost : IDisposable
    {
        private readonly Plugin? _previous = Plugin.Instance;
        private readonly IApplicationPaths _paths;

        internal ConfigurationHost()
        {
            Directory.CreateDirectory(Folder);
            _paths = CallProxy.Create<IApplicationPaths>((method, _) => method.ReturnType == typeof(string) ? Folder : null).Proxy;
            Serializer = CallProxy.Create<IXmlSerializer>((method, args) =>
            {
                if (method.Name == "DeserializeFromFile")
                {
                    using var input = File.OpenRead(args.OfType<string>().Last());
                    return new XmlSerializer(args.OfType<Type>().Single()).Deserialize(input);
                }

                if (method.Name == "SerializeToFile")
                {
                    var path = args.OfType<string>().Last();
                    var value = args.OfType<BasePluginConfiguration>().Single();
                    // Like Jellyfin's MyXmlSerializer: FileMode.Create truncates, then the content is written.
                    using var output = new FileStream(path, FileMode.Create, FileAccess.Write);
                    if (FailAfterPartialWrite)
                    {
                        PartialWrites.Add(path);
                        output.Write(Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><Plugin"));
                        throw new IOException("No space left on device");
                    }

                    new XmlSerializer(value.GetType()).Serialize(output, value);
                    Writes.Add(path);
                }

                return null;
            }).Proxy;
        }

        internal string Folder { get; } = Path.Combine(Path.GetTempPath(), "babelfin-config-durability-" + Guid.NewGuid().ToString("N"));

        internal IXmlSerializer Serializer { get; }

        internal bool FailAfterPartialWrite { get; set; }

        internal List<string> PartialWrites { get; } = new();

        internal List<string> Writes { get; } = new();

        internal byte[] WriteInitial(PluginConfiguration configuration)
        {
            var path = new Plugin(_paths, Serializer).ConfigurationFilePath;
            using (var output = File.Create(path))
            {
                new XmlSerializer(typeof(PluginConfiguration)).Serialize(output, configuration);
            }

            return File.ReadAllBytes(path);
        }

        internal Plugin CreatePlugin(bool writeInitial = true)
        {
            if (writeInitial)
            {
                WriteInitial(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion });
            }

            var plugin = new Plugin(_paths, Serializer);
            Writes.Clear();
            return plugin;
        }

        public void Dispose()
        {
            typeof(Plugin).GetField("<Instance>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, _previous);
        }
    }
}
