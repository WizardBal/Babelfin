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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// Uninstalling puts back what Babelfin changed in Jellyfin before the plugin is removed: compatibility writes stop, then every person's remember
/// flags are restored, then the compatibility selections are undone. Nothing throws, and a step still running is not cancelled.
/// </summary>
[Collection("Preservation safety globals")]
public sealed class PluginUninstallTests
{
    private sealed class Recorder
    {
        internal readonly List<string> Calls = new();
        internal Func<CancellationToken, Task>? RestoreFlags { get; set; }
        internal StorageTestLogger<Plugin> Logger { get; } = new();

        internal ServiceProvider Provider()
        {
            var flags = CallProxy.Create<IRememberFlags>((method, args) =>
            {
                lock (Calls) Calls.Add("flags." + method.Name);
                return method.Name == nameof(IRememberFlags.RestoreAllAsync) ? RestoreFlags?.Invoke((CancellationToken)args[0]!) ?? Task.CompletedTask : null;
            }).Proxy;
            var writer = CallProxy.Create<ICompatibilityWriter>((method, _) =>
            {
                lock (Calls) Calls.Add("writer." + method.Name);
                return method.Name == nameof(ICompatibilityWriter.UndoAllAsync) ? Task.CompletedTask : null;
            }).Proxy;
            var loggers = CallProxy.Create<ILoggerFactory>((method, _) => method.Name == nameof(ILoggerFactory.CreateLogger) ? Logger : null).Proxy;
            return new ServiceCollection().AddSingleton(flags).AddSingleton(writer).AddSingleton(loggers).BuildServiceProvider();
        }

        internal string[] Snapshot()
        {
            lock (Calls) return Calls.ToArray();
        }
    }

    private static Plugin NewPlugin(LocalStorageTestHost host) => host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion });

    [Fact]
    public void UninstallStopsWritesThenRestoresFlagsThenUndoesSelectionsOnce()
    {
        using var host = new LocalStorageTestHost();
        var plugin = NewPlugin(host);
        var recorder = new Recorder();
        using var provider = recorder.Provider();
        Plugin.Services = provider;

        plugin.OnUninstalling();

        Assert.Equal(new[] { "writer.StopWrites", "flags.RestoreAllAsync", "writer.UndoAllAsync" }, recorder.Snapshot());
        Assert.DoesNotContain(recorder.Logger.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailedFlagsRestorationStillUndoesTheSelections(bool throwsSynchronously)
    {
        using var host = new LocalStorageTestHost();
        var plugin = NewPlugin(host);
        var recorder = new Recorder
        {
            RestoreFlags = _ => throwsSynchronously ? throw new IOException("Synthetic restoration failure") : Task.FromException(new IOException("Synthetic restoration failure")),
        };
        using var provider = recorder.Provider();
        Plugin.Services = provider;

        plugin.OnUninstalling();

        Assert.Equal(new[] { "writer.StopWrites", "flags.RestoreAllAsync", "writer.UndoAllAsync" }, recorder.Snapshot());
        Assert.Contains(recorder.Logger.Entries, entry => entry.Level == LogLevel.Error && entry.Error?.GetBaseException() is IOException);
    }

    [Fact]
    public void UninstallBeforeTheServerStartedDoesNotThrow()
    {
        using var host = new LocalStorageTestHost();
        var plugin = NewPlugin(host);
        Plugin.Services = null;

        var error = Record.Exception(plugin.OnUninstalling);

        Assert.Null(error);
    }

    [Fact]
    public async Task AStepStillRunningAfterTheWaitContinuesUncancelled()
    {
        using var host = new LocalStorageTestHost();
        var plugin = NewPlugin(host);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder
        {
            RestoreFlags = async token =>
            {
                await release.Task;
                finished.SetResult(token.IsCancellationRequested);
            },
        };
        using var provider = recorder.Provider();
        Plugin.Services = provider;
        var wait = Plugin.UninstallStepWait;
        Plugin.UninstallStepWait = TimeSpan.FromMilliseconds(100);
        try
        {
            plugin.OnUninstalling();
        }
        finally
        {
            Plugin.UninstallStepWait = wait;
        }

        Assert.Contains("writer.UndoAllAsync", recorder.Snapshot());
        Assert.Contains(recorder.Logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("continues in the background", StringComparison.Ordinal));
        release.SetResult();
        Assert.False(await finished.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
