using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Storage;

/// <summary>
/// Restores Jellyfin settings when this loaded Babelfin version was explicitly disabled before shutdown.
/// Normal shutdown does not change settings. The work runs in <see cref="StoppingAsync"/>, which the host calls before stopping any service
/// (the web server included), and each restoration has Babelfin's own ten-second limit, including non-cooperative work: the host's stop token
/// is not used, because it may already be cancelled by the time the web server has drained. <see cref="StopAsync"/> never repeats it.
/// A crash, manual removal, or a Jellyfin upgrade that stops loading Babelfin bypasses this hook; recovery then requires re-enabling Babelfin
/// and restoring its changes, or the steps in docs/DATA-AND-REMOVAL.md.
/// </summary>
public sealed class PluginDisableCleanup : IHostedLifecycleService
{
    private readonly IPluginManager _plugins;
    private readonly IServiceProvider _services;
    private readonly ILogger<PluginDisableCleanup> _logger;
    private int _ran;

    /// <summary>Creates the shutdown hook without resolving restoration services or changing any settings.</summary>
    public PluginDisableCleanup(IPluginManager plugins, IServiceProvider services, ILogger<PluginDisableCleanup> logger)
    {
        _plugins = plugins;
        _services = services;
        _logger = logger;
    }

    /// <summary>Gets the time each restoration may take (ten seconds; tests shorten it).</summary>
    internal TimeSpan Limit { get; init; } = TimeSpan.FromSeconds(10);

    /// <inheritdoc />
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    /// <remarks>The host's <paramref name="cancellationToken"/> is deliberately not used: the restoration has its own limit.</remarks>
    public Task StoppingAsync(CancellationToken cancellationToken) => RunOnceAsync();

    /// <inheritdoc />
    /// <remarks>Does nothing after <see cref="StoppingAsync"/>; runs the restoration only for a host that never called it.</remarks>
    public Task StopAsync(CancellationToken cancellationToken) => RunOnceAsync();

    /// <inheritdoc />
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task RunOnceAsync()
    {
        if (Interlocked.Exchange(ref _ran, 1) != 0) return;
        try
        {
            var version = typeof(Plugin).Assembly.GetName().Version!;
            if (_plugins.GetPlugin(Plugin.PluginId, version)?.Manifest.Status != PluginStatus.Disabled) return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Babelfin] Couldn't determine whether this plugin was disabled; shutdown leaves Jellyfin settings unchanged");
            return;
        }

        IRememberFlags? remember = null;
        try
        {
            var flags = _services.GetRequiredService<IRememberFlags>();
            // Close admission before scheduling restoration.
            flags.StopWrites();
            remember = flags;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Babelfin] Plugin disabled: couldn't stop remember-flag writes; recovery records are retained");
        }

        ICompatibilityWriter? compatibility = null;
        try
        {
            var writer = _services.GetRequiredService<ICompatibilityWriter>();
            // Close admission first. This is nonblocking; the bounded background undo below acquires the ledger lock after any admitted
            // write has finished.
            writer.StopWrites();
            compatibility = writer;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Babelfin] Plugin disabled: couldn't stop compatibility writes; recovery records are retained");
        }

        if (remember is not null)
            await Restore("remember flags", ct => remember.RestoreAllAsync(ct)).ConfigureAwait(false);
        if (compatibility is not null)
            await Restore("compatibility selections", ct => compatibility.UndoAllAsync(ct)).ConfigureAwait(false);
    }

    private async Task Restore(string what, Func<CancellationToken, Task> restore)
    {
        using var deadline = new CancellationTokenSource(Limit);
        try
        {
            await Task.Run(() => restore(deadline.Token), deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            _logger.LogInformation("[Babelfin] Plugin disabled: restored {What}", what);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Babelfin] Plugin disabled: couldn't finish restoring {What}; retained recovery records may require re-enabling Babelfin to retry", what);
        }
    }
}
