using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Playback;

/// <summary>What one start or progress report calls for, decided under the registry's lock and carried out after it.</summary>
/// <param name="SendAudio">The audio index to command, or null.</param>
/// <param name="SendSubtitle">The subtitle index to command (-1 = off), or null.</param>
/// <param name="Manual">Whether the report shows a manual change (remembered once it has settled).</param>
/// <param name="ManualAudio">The audio index now playing.</param>
/// <param name="ManualSubtitle">The subtitle index now playing.</param>
/// <param name="PreviousAudio">The audio index before the change.</param>
/// <param name="PreviousSubtitle">The subtitle index before the change.</param>
/// <param name="Settled">The play's changes that stayed selected for <see cref="PlaybackMonitor.SettlePeriod"/>: what to remember now.</param>
/// <param name="Held">Whether the report's change is held until it settles.</param>
/// <param name="Dropped">Whether a held change was dropped: its stream returned to the track before it, or shows another track.</param>
public readonly record struct ReportPlan(
    int? SendAudio,
    int? SendSubtitle,
    bool Manual,
    int? ManualAudio,
    int? ManualSubtitle,
    int? PreviousAudio,
    int? PreviousSubtitle,
    SettledChange? Settled = null,
    bool Held = false,
    bool Dropped = false)
{
    /// <summary>Gets a value indicating whether a track-switch command is to be sent.</summary>
    public bool HasCommands => SendAudio.HasValue || SendSubtitle.HasValue;
}

/// <summary>
/// Watches Jellyfin's playback events: keeps each session's play in the <see cref="PlayRegistry"/>,
/// corrects each stream whose first reported index differs from the expected track (once, when the app accepts the commands), and turns a
/// track change made more than <see cref="PluginConfiguration.ManualChangeAfterSeconds"/> after start into a remembered override once it
/// has stayed selected for <see cref="SettlePeriod"/>.
/// Cheap to construct (events are subscribed in <see cref="StartAsync"/>); every handler catches and logs; nothing here ever
/// stops or delays playback.
/// </summary>
/// <remarks>
/// Behavior:
/// <list type="bullet">
/// <item>The start report counts as the play's first report: correction is considered once for each stream, when its first index arrives,
/// and that index becomes its baseline for manual-change detection.</item>
/// <item>A change during play (from a report, or from a repeat PlaybackInfo request) updates the play's expected tracks at once but is
/// held: it is remembered when a report at least <see cref="SettlePeriod"/> after it still names that track, or when the play stops or
/// is replaced by another item with that track still selected for at least that long. A newer change of the same stream replaces it and
/// keeps the track it started from; a return to that track, or a report naming another track, drops it. Each stream is held on its own
/// and remembered with the order in which its change was observed, so a newer remembered change is never overwritten.</item>
/// <item>A null index in a report means "not reported" (some apps never send one) and is never read as a change or as "off";
/// a negative subtitle index is "off".</item>
/// <item>A report that shows a commanded index clears the command, so a later change back to it by hand is manual.</item>
/// <item>A stop for another item than the one the session's entry holds (the next item's PlaybackInfo arrived first) only notes
/// the stop; the new play is kept.</item>
/// <item>In a dry run, the registry is kept up to date but nothing is corrected or remembered; with Babelfin switched off, the
/// monitor does nothing. A test host without a plugin instance runs with the default settings.</item>
/// <item>Babelfin's choice for a play that never went through PlaybackInfo comes from the decision cache when it is recent,
/// else from one <c>GetStaticMediaSources</c> call (noted as Babelfin's own decision, so it never counts as "served").</item>
/// </list>
/// </remarks>
public sealed partial class PlaybackMonitor : IHostedService
{
    /// <summary>A track change during play is remembered only once it has stayed selected this long: a player restarting its stream
    /// can report a passing index (jellyfin-web asks for subtitles off while it switches away from burned-in subtitles), and a change
    /// reverted within this time is not a preference.</summary>
    public static readonly TimeSpan SettlePeriod = TimeSpan.FromSeconds(10);

    private static readonly PluginConfiguration DefaultConfiguration = new();
    private static int _staticSourcesChangedWarned;

    private readonly ISessionManager _sessionManager;
    private readonly PlayRegistry _registry;
    private readonly TrackChangeRecorder _recorder;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IActivityLog _activity;
    private readonly ILogger<PlaybackMonitor> _logger;
    private readonly DecoratorStats? _stats;
    private int _subscribed;

    /// <summary>Initializes a new instance of the <see cref="PlaybackMonitor"/> class. Resolves nothing and subscribes to nothing.</summary>
    /// <param name="sessionManager">Jellyfin's sessions.</param>
    /// <param name="registry">The play registry.</param>
    /// <param name="recorder">Remembers manual changes.</param>
    /// <param name="mediaSourceManager">The media source manager (Babelfin's decorator when wrapped).</param>
    /// <param name="userManager">User manager.</param>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="activity">Babelfin's activity log.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="stats">Babelfin's recent decisions (optional: without them the choice is always recomputed).</param>
    public PlaybackMonitor(
        ISessionManager sessionManager,
        PlayRegistry registry,
        TrackChangeRecorder recorder,
        IMediaSourceManager mediaSourceManager,
        IUserManager userManager,
        ILibraryManager libraryManager,
        IActivityLog activity,
        ILogger<PlaybackMonitor> logger,
        DecoratorStats? stats = null)
    {
        _sessionManager = sessionManager;
        _registry = registry;
        _recorder = recorder;
        _mediaSourceManager = mediaSourceManager;
        _userManager = userManager;
        _libraryManager = libraryManager;
        _activity = activity;
        _logger = logger;
        _stats = stats;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _subscribed, 1) == 0)
        {
            _sessionManager.PlaybackStart += OnPlaybackStart;
            _sessionManager.PlaybackProgress += OnPlaybackProgress;
            _sessionManager.PlaybackStopped += OnPlaybackStopped;
            _sessionManager.SessionEnded += OnSessionEnded;
            _logger.LogDebug("[Babelfin] Playback monitor started");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _subscribed, 0) == 1)
        {
            _sessionManager.PlaybackStart -= OnPlaybackStart;
            _sessionManager.PlaybackProgress -= OnPlaybackProgress;
            _sessionManager.PlaybackStopped -= OnPlaybackStopped;
            _sessionManager.SessionEnded -= OnSessionEnded;
        }

        return Task.CompletedTask;
    }

    private static PluginConfiguration Config() => Plugin.Instance?.Configuration ?? DefaultConfiguration;

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        try
        {
            HandleReport(e);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Babelfin] Couldn't follow a playback start");
        }
    }

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e)
    {
        try
        {
            HandleReport(e);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Babelfin] Couldn't follow a playback progress report");
        }
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        try
        {
            var session = e?.Session;
            var config = Config();
            if (session is null || string.IsNullOrEmpty(session.Id) || !config.Enabled)
            {
                return;
            }

            var now = _registry.Now;
            var stoppedItem = e!.Item ?? session.FullNowPlayingItem;
            var stopped = stoppedItem?.Id;
            // Only a video Babelfin chooses tracks for can precede the next item: a theme song or video, music or Live TV
            // stopping must not make the next request count as autoplay. An unknown item is the entry's own play.
            var noteStop = stoppedItem is null || (TrackChoiceApplier.CanChooseTracks(stoppedItem) && !IsThemeMedia(stoppedItem));
            SettledChange? settled = null;
            _registry.Update(session.Id, r =>
            {
                var itemId = stopped ?? r.ItemId;
                if (noteStop)
                {
                    r.LastStoppedItemId = itemId;
                    r.LastStoppedAt = now;
                }

                r.Client ??= session.Client;
                r.DeviceId ??= session.DeviceId;
                r.DeviceName ??= session.DeviceName;
                if (r.UserId == Guid.Empty)
                {
                    r.UserId = session.UserId;
                }

                // A different item may already have prepared expectations in this entry: keep them.
                if (r.ItemId is null || itemId is null || r.ItemId == itemId)
                {
                    // Only a play or a preparation ends here. An entry already idle (a second stop for the same item, which
                    // jellyfin-web sends before the next item's PlaybackInfo) keeps its PlayId, so that request still registers.
                    if (r.Playing || r.HasExpected)
                    {
                        // A held change still selected at the stop is remembered when it was selected for the settle period.
                        if (!config.DryRun) settled = r.TakeSettled(now, true, true, out _);
                        r.ResetPlay();
                    }

                    if (noteStop) r.ItemId = itemId ?? r.ItemId;
                }
            });
            if (settled is not null)
            {
                RememberSettled(settled, e.Users?.FirstOrDefault(u => u is not null), e.Item);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Babelfin] Couldn't follow a playback stop");
        }
    }

    private void OnSessionEnded(object? sender, SessionEventArgs e)
    {
        try
        {
            if (e?.SessionInfo is { Id: { Length: > 0 } id } ended)
            {
                var config = Config();
                var now = _registry.Now;
                // Without a stop report, a held change counts as selected until the play's last report. One locked step that
                // leaves the entry alone when a reconnected session (same id, another SessionInfo) already wrote it.
                Func<PlayRecord, SettledChange?>? settle = config.Enabled && !config.DryRun
                    ? r => r.TakeSettled(r.LastProgressAt ?? now, true, true, out _)
                    : null;
                _registry.EndSession(id, PlayRegistry.SessionToken(ended), settle, out var settled);
                if (settled is not null)
                {
                    RememberSettled(settled, null, null);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Babelfin] Couldn't follow a session end");
        }
    }

    // The call into Jellyfin's interface is bound when this method is compiled; kept apart so a member Jellyfin changed throws
    // MissingMethodException at the caller's try instead of failing the method that follows the report.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private IReadOnlyList<MediaSourceInfo>? StaticSources(BaseItem item, User user)
        => _mediaSourceManager.GetStaticMediaSources(item, true, user);

    private static bool IsThemeMedia(BaseItem item) => item.ExtraType is ExtraType.ThemeVideo or ExtraType.ThemeSong;

}
