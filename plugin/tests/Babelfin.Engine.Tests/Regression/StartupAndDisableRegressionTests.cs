using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Plugin.Babelfin;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Storage;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

[Collection("Babelfin process globals")]
public sealed class StartupAndDisableRegressionTests
{
    [Fact]
    public void FailedStartupPreservationLogsExceptionAndRetainsConfiguration()
    {
        using var host = new LocalStorageTestHost();
        var logger = new StorageTestLogger<Plugin>();
        var version = PluginConfiguration.CurrentVersion - 1;
        var plugin = host.CreatePlugin(new PluginConfiguration { ConfigVersion = version }, logger, blockBackups: true);
        var bytes = File.ReadAllBytes(plugin.ConfigurationFilePath);
        Assert.Equal(version, plugin.Configuration.ConfigVersion);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Error && entry.Error is IOException
            && entry.Message.Contains(plugin.ConfigurationFilePath, StringComparison.Ordinal));
        Assert.ThrowsAny<IOException>(() => plugin.SaveConfiguration());
        Assert.Equal(bytes, File.ReadAllBytes(plugin.ConfigurationFilePath));
    }

    /// <summary>Counting restoration services that record the order of their calls.</summary>
    private sealed class Restorers
    {
        internal readonly List<string> Calls = new();
        internal Func<Task>? RestoreFlags { get; set; }
        internal IRememberFlags Flags { get; }
        internal ICompatibilityWriter Writer { get; }

        internal Restorers()
        {
            Flags = CallProxy.Create<IRememberFlags>((method, _) =>
            {
                lock (Calls) Calls.Add("flags." + method.Name);
                return method.Name == nameof(IRememberFlags.RestoreAllAsync) ? RestoreFlags?.Invoke() ?? Task.CompletedTask : null;
            }).Proxy;
            Writer = CallProxy.Create<ICompatibilityWriter>((method, _) =>
            {
                lock (Calls) Calls.Add("writer." + method.Name);
                return method.Name == nameof(ICompatibilityWriter.UndoAllAsync) ? Task.CompletedTask : null;
            }).Proxy;
        }

        internal ServiceProvider Provider() => new ServiceCollection().AddSingleton(Flags).AddSingleton(Writer).BuildServiceProvider();
    }

    // Every status but Disabled, and no plugin at all, through both of the host's entry points: StoppingAsync (then StopAsync, as the
    // host calls them) and StopAsync alone (a host that never calls StoppingAsync).
    public static TheoryData<PluginStatus?, bool> NormalShutdowns()
    {
        var data = new TheoryData<PluginStatus?, bool>();
        foreach (var status in new PluginStatus?[] { PluginStatus.Active, PluginStatus.Restart, PluginStatus.Deleted, null })
        {
            data.Add(status, true);
            data.Add(status, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(NormalShutdowns))]
    public async Task NormalOrUnrelatedShutdownNeverCallsRestorationServices(PluginStatus? status, bool stoppingFirst)
    {
        var restorers = new Restorers();
        using var provider = restorers.Provider();
        var logger = new StorageTestLogger<PluginDisableCleanup>();
        var cleanup = new PluginDisableCleanup(status is { } known ? Manager(known) : Missing(), provider, logger);
        if (stoppingFirst) await cleanup.StoppingAsync(CancellationToken.None);
        await cleanup.StopAsync(CancellationToken.None);
        // No StopWrites, RestoreAllAsync or UndoAllAsync on either service, and no warning or error logged.
        Assert.Empty(restorers.Calls);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitDisableRestoresBothKindsOnceInOrderAndLogsFailuresIndependently(bool failFlags)
    {
        var restorers = new Restorers();
        if (failFlags) restorers.RestoreFlags = () => Task.FromException(new IOException("Synthetic restoration failure"));
        using var provider = restorers.Provider();
        var logger = new StorageTestLogger<PluginDisableCleanup>();
        var cleanup = new PluginDisableCleanup(Manager(PluginStatus.Disabled), provider, logger);
        await cleanup.StoppingAsync(CancellationToken.None);
        // The host calls StopAsync after StoppingAsync: the restoration is not repeated.
        await cleanup.StopAsync(CancellationToken.None);
        Assert.Equal(new[] { "flags.StopWrites", "writer.StopWrites", "flags.RestoreAllAsync", "writer.UndoAllAsync" }, restorers.Calls);
        if (failFlags) Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Error && entry.Error is IOException);
        else Assert.Equal(2, logger.Entries.Count);
    }

    [Fact]
    public async Task ACancelledHostStopTokenDoesNotStopTheRestoration()
    {
        var restorers = new Restorers();
        using var provider = restorers.Provider();
        var logger = new StorageTestLogger<PluginDisableCleanup>();
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();
        await new PluginDisableCleanup(Manager(PluginStatus.Disabled), provider, logger).StoppingAsync(stopping.Token);
        Assert.Contains("flags.RestoreAllAsync", restorers.Calls);
        Assert.Contains("writer.UndoAllAsync", restorers.Calls);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public async Task StopAsyncRestoresOnlyForAHostThatNeverCalledStoppingAsync()
    {
        var restorers = new Restorers();
        using var provider = restorers.Provider();
        await new PluginDisableCleanup(Manager(PluginStatus.Disabled), provider, NullLogger<PluginDisableCleanup>.Instance).StopAsync(CancellationToken.None);
        Assert.Equal(1, restorers.Calls.Count(call => call == "flags.RestoreAllAsync"));
        Assert.Equal(1, restorers.Calls.Count(call => call == "writer.UndoAllAsync"));
    }

    [Fact]
    public async Task TheLimitBoundsNonCooperativeRestoration()
    {
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flags = CallProxy.Create<IRememberFlags>((_, _) => stalled.Task).Proxy;
        var writer = CallProxy.Create<ICompatibilityWriter>().Proxy;
        using var provider = new ServiceCollection().AddSingleton(flags).AddSingleton(writer).BuildServiceProvider();
        var logger = new StorageTestLogger<PluginDisableCleanup>();
        var cleanup = new PluginDisableCleanup(Manager(PluginStatus.Disabled), provider, logger) { Limit = TimeSpan.FromMilliseconds(100) };
        await cleanup.StoppingAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains(logger.Entries, entry => entry.Error is OperationCanceledException);
        stalled.SetResult();
    }

    private static IPluginManager Missing() => CallProxy.Create<IPluginManager>((method, _) => null).Proxy;

    private static IPluginManager Manager(PluginStatus status)
    {
        var manifest = new PluginManifest { Status = status };
        var version = typeof(Plugin).Assembly.GetName().Version!;
        var versionProperty = typeof(PluginManifest).GetProperty("Version")!;
        versionProperty.SetValue(manifest, versionProperty.PropertyType == typeof(string) ? version.ToString() : version);
        var local = new LocalPlugin(Path.GetTempPath(), true, manifest);
        return CallProxy.Create<IPluginManager>((method, args) =>
        {
            if (method.Name != "GetPlugin") return null;
            Assert.Equal(Plugin.PluginId, args[0]);
            Assert.Equal(version, args[1]);
            return local;
        }).Proxy;
    }
}
