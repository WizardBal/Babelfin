using System;
using System.Collections.Generic;
using System.Globalization;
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
using MediaBrowser.Model.Session;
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
public sealed class PlaybackMonitor : IHostedService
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

    /// <summary>
    /// Decides what a start or progress report calls for and updates the entry (pure apart from the entry and the process's
    /// <see cref="ManualChangeOrder"/>; runs under the registry's lock): correction for each first reported stream index,
    /// manual-change detection after the window, and the held changes that settle or drop with this report.
    /// </summary>
    /// <param name="r">The play's entry (changed in place).</param>
    /// <param name="audio">The reported audio index (null = not reported).</param>
    /// <param name="subtitle">The reported subtitle index (null = not reported, negative = off).</param>
    /// <param name="now">The time of the report (UTC).</param>
    /// <param name="correct">The correction setting.</param>
    /// <param name="manualAfterSeconds">Seconds after start from which a change counts as manual.</param>
    /// <param name="dryRun">Whether Babelfin only logs.</param>
    /// <param name="supportedCommands">The commands the app advertises (null or empty = unknown).</param>
    /// <returns>The plan.</returns>
    public static ReportPlan Evaluate(
        PlayRecord r,
        int? audio,
        int? subtitle,
        DateTime now,
        CorrectAfterStartMode correct,
        int manualAfterSeconds,
        bool dryRun,
        IReadOnlyList<GeneralCommandType>? supportedCommands)
    {
        ArgumentNullException.ThrowIfNull(r);
        r.StartedAt ??= now;
        r.Playing = true;
        r.LastProgressAt = now;
        r.ExpireCommands(now);
        // Even indexless reports must notice a new target, so an older acknowledgement
        // cannot survive a target change and later make its first application look manual.
        SyncExpectedTargets(r);
        if (!audio.HasValue && !subtitle.HasValue)
        {
            return default;
        }

        // Do not stamp baseline indices or skip startup correction while the initial choice lookup is in flight.
        if (r.ChoiceLookupPending && !r.HasExpected)
        {
            return default;
        }

        // Audio can be left to Jellyfin and can change in the same report as a subtitle reset.
        r.ObserveAudio(audio, now);

        int? sendAudio = null, sendSubtitle = null;
        // Start one shared correction window at the first indexed report. Indexless starts
        // may take up to a minute to become useful; they cannot open a window later in playback.
        r.FirstIndexedAt ??= now;
        var firstAudio = audio.HasValue && !r.LastReportedAudio.HasValue;
        var firstSubtitle = subtitle.HasValue && !r.LastReportedSubtitle.HasValue;
        var anchor = r.FirstIndexedAt.Value;
        var withinStartup = now >= anchor && now - anchor <= TimeSpan.FromSeconds(30)
            && anchor >= r.StartedAt.Value && anchor - r.StartedAt.Value <= TimeSpan.FromSeconds(60);
        if ((firstAudio || firstSubtitle) && withinStartup)
        {
            if (correct != CorrectAfterStartMode.Off && !dryRun && r.HasExpected && !r.Trusted && !r.ManualChanged)
            {
                var unknown = supportedCommands is null || supportedCommands.Count == 0;
                bool CanSend(GeneralCommandType type) => (supportedCommands?.Contains(type) ?? false) || (correct == CorrectAfterStartMode.On && unknown);

                if (firstAudio && r.ExpectedAudio.HasValue && audio != r.ExpectedAudio && CanSend(GeneralCommandType.SetAudioStreamIndex))
                {
                    sendAudio = r.ExpectedAudio;
                    r.CommandedAudio = sendAudio;
                    r.AudioCommandSentAt = now;
                }

                // Subtitles left to Jellyfin (only unlabelled tracks could fit) have an expected index only to be remembered when changed.
                if (firstSubtitle && !r.SubtitleNoCorrection && r.ExpectedSubtitle.HasValue && TrackIndices.Sub(subtitle) != TrackIndices.Sub(r.ExpectedSubtitle) && CanSend(GeneralCommandType.SetSubtitleStreamIndex))
                {
                    sendSubtitle = TrackIndices.Sub(r.ExpectedSubtitle);
                    r.CommandedSubtitle = sendSubtitle;
                    r.SubtitleCommandSentAt = now;
                }

                if (sendAudio.HasValue || sendSubtitle.HasValue)
                {
                    r.CorrectionSentAt = now;
                }
            }
        }

        var manual = false;
        var held = false;
        var dropped = false;
        int? previousAudio = null, previousSubtitle = null;
        if (r.HasReport && !dryRun
            && r.StartedAt is { } started && (now - started).TotalSeconds > Math.Max(0, manualAfterSeconds))
        {
            previousAudio = r.LastReportedAudio;
            previousSubtitle = r.LastReportedSubtitle;
            // Only a track Babelfin chose is remembered when changed by hand; a track left to the video is Jellyfin's (its own
            // "remember selections" handles it), so Babelfin never starts choosing for someone who didn't ask it to.
            // A delayed acknowledgement of tracks already requested through PlaybackInfo is no more
            // a manual change than acknowledgement of a correction command. Elapsed time cannot tell
            // us who selected those tracks. Expected indices advance with real changes, so returning
            // to an earlier choice after such a change is still remembered.
            // Audio changed by hand: no command sent now, a Babelfin-chosen track, a reported change from the baseline, not a first
            // application of the expected track or of the choice, and not a command's echo.
            bool AudioChangedByHand()
                => !sendAudio.HasValue && r.ChoiceAudio.HasValue && audio.HasValue && (previousAudio.HasValue || (firstAudio && !withinStartup)) && audio != previousAudio
                    && (audio != r.ExpectedAudio || r.ExpectedAudioAcknowledged)
                    && (r.ManualAudioChanged || audio != r.ChoiceAudio || r.ChoiceAudioAcknowledged)
                    && !r.IsAudioCommandEcho(audio, now);

            // Subtitles changed by hand: as for audio (every negative index is "off"), and also not a reset that follows an audio change.
            bool SubtitleChangedByHand()
                => !sendSubtitle.HasValue && r.ChoiceSubtitle.HasValue && subtitle.HasValue && (previousSubtitle.HasValue || (firstSubtitle && !withinStartup)) && TrackIndices.Sub(subtitle) != TrackIndices.Sub(previousSubtitle)
                    && !(r.ExpectedSubtitle.HasValue && TrackIndices.Sub(subtitle) == TrackIndices.Sub(r.ExpectedSubtitle) && !r.ExpectedSubtitleAcknowledged)
                    && (r.ManualSubtitleChanged || !(r.ChoiceSubtitle.HasValue && TrackIndices.Sub(subtitle) == TrackIndices.Sub(r.ChoiceSubtitle) && !r.ChoiceSubtitleAcknowledged))
                    && !r.IsSubtitleCommandEcho(subtitle, now)
                    && !r.IsSubtitleReset(subtitle, now);

            var audioChanged = AudioChangedByHand();
            var subtitleChanged = SubtitleChangedByHand();
            if (audioChanged || subtitleChanged)
            {
                manual = true;
                r.ManualChanged = true;
                if (!audioChanged)
                {
                    previousAudio = audio ?? previousAudio;
                }

                if (!subtitleChanged)
                {
                    previousSubtitle = subtitle ?? previousSubtitle;
                }

                r.HasExpected = true;
                var order = ManualChangeOrder.Next();
                if (audioChanged)
                {
                    r.ExpectedAudio = audio;
                    r.ManualAudioChanged = true;
                    r.ManualAudioRevision++;
                    r.ManualAudioOrder = order;
                    if (r.HoldAudioChange(audio, previousAudio, now, order)) held = true;
                    else dropped = true;
                }
                if (subtitleChanged)
                {
                    r.ExpectedSubtitle = subtitle;
                    r.ManualSubtitleChanged = true;
                    r.ManualSubtitleRevision++;
                    r.ManualSubtitleOrder = order;
                    r.LastSubtitleChangedAt = now;
                    if (r.HoldSubtitleChange(subtitle, previousSubtitle, now, order)) held = true;
                    else dropped = true;
                }
            }
        }

        // With no prepared PlaybackInfo, the first app report is only a baseline, not
        // evidence of a manual choice. Advance it when Babelfin's deferred choice arrives.
        if (audio.HasValue && audio == r.ChoiceAudio && !r.ChoiceAudioAcknowledged && sendAudio is null)
            r.ExpectedAudio = audio;
        if (subtitle.HasValue && r.ChoiceSubtitle.HasValue && TrackIndices.Sub(subtitle) == TrackIndices.Sub(r.ChoiceSubtitle)
            && !r.ChoiceSubtitleAcknowledged && sendSubtitle is null)
            r.ExpectedSubtitle = subtitle;

        // A command that took effect is spent: a later change back to it by hand counts.
        if (audio.HasValue && sendAudio is null && audio == r.CommandedAudio)
        {
            r.ClearAudioCommand();
        }

        if (subtitle.HasValue && sendSubtitle is null && r.CommandedSubtitle.HasValue && TrackIndices.Sub(subtitle) == TrackIndices.Sub(r.CommandedSubtitle))
        {
            r.ClearSubtitleCommand();
        }

        SyncExpectedTargets(r);
        r.ExpectedAudioAcknowledged |= audio.HasValue && audio == r.ExpectedAudio;
        r.ExpectedSubtitleAcknowledged |= subtitle.HasValue && r.ExpectedSubtitle.HasValue && TrackIndices.Sub(subtitle) == TrackIndices.Sub(r.ExpectedSubtitle);
        r.ChoiceAudioAcknowledged |= audio.HasValue && audio == r.ChoiceAudio;
        r.ChoiceSubtitleAcknowledged |= subtitle.HasValue && r.ChoiceSubtitle.HasValue && TrackIndices.Sub(subtitle) == TrackIndices.Sub(r.ChoiceSubtitle);
        r.LastReportedAudio = audio ?? r.LastReportedAudio;
        r.LastReportedSubtitle = subtitle ?? r.LastReportedSubtitle;
        r.HasReport = true;

        // A held change settles on a report that names its track at least SettlePeriod after it was selected.
        SettledChange? settled = null;
        if (dryRun)
        {
            // Nothing is remembered in a dry run.
            r.PendingAudio = null;
            r.PendingSubtitle = null;
        }
        else
        {
            settled = r.TakeSettled(now, audio.HasValue, subtitle.HasValue, out var gone);
            dropped |= gone;
        }

        return new ReportPlan(sendAudio, sendSubtitle, manual, audio ?? previousAudio, subtitle ?? previousSubtitle, previousAudio, previousSubtitle, settled, held, dropped);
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

    private static void SyncExpectedTargets(PlayRecord r)
    {
        if (r.ReportExpectedAudio != r.ExpectedAudio)
        {
            r.ReportExpectedAudio = r.ExpectedAudio;
            r.ExpectedAudioAcknowledged = false;
        }

        var subtitle = TrackIndices.SubOrNull(r.ExpectedSubtitle);
        if (r.ReportExpectedSubtitle != subtitle)
        {
            r.ReportExpectedSubtitle = subtitle;
            r.ExpectedSubtitleAcknowledged = false;
        }
        if (r.ReportChoiceAudio != r.ChoiceAudio)
        {
            r.ReportChoiceAudio = r.ChoiceAudio;
            r.ManualAudioChanged = false;
            r.ChoiceAudioAcknowledged = false;
        }

        var choiceSubtitle = TrackIndices.SubOrNull(r.ChoiceSubtitle);
        if (r.ReportChoiceSubtitle != choiceSubtitle)
        {
            r.ReportChoiceSubtitle = choiceSubtitle;
            r.ManualSubtitleChanged = false;
            r.ChoiceSubtitleAcknowledged = false;
        }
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

    private void HandleReport(PlaybackProgressEventArgs? e)
    {
        var config = Config();
        var session = e?.Session;
        if (e is null || session is null || string.IsNullOrEmpty(session.Id) || !config.Enabled)
        {
            return;
        }

        var item = e.Item ?? session.FullNowPlayingItem;
        if (item is null && session.NowPlayingItem is { } dto && dto.Id != Guid.Empty)
        {
            item = _libraryManager.GetItemById(dto.Id);
        }

        if (item is null || !TrackChoiceApplier.CanChooseTracks(item))
        {
            return;
        }

        // Most reports only update the registry. A database entity is needed only for a fresh choice or a manual change.
        var user = e.Users?.FirstOrDefault(u => u is not null);
        var userId = user?.Id ?? session.UserId;
        if (userId == Guid.Empty)
        {
            return;
        }

        // Jellyfin replays the last real report about once a second (IsAutomated), with its old indices, even while the app
        // restarts its stream after a change. Such a report only shows the current play is alive: it never adopts, looks up,
        // corrects, detects or settles anything, and never creates or revives a play.
        if (e.IsAutomated)
        {
            var tick = _registry.Now;
            _registry.UpdateExisting(session.Id, r =>
            {
                if (r.Playing && r.UserId == userId && r.ItemId == item.Id) r.LastProgressAt = tick;
            });
            return;
        }

        var sourceId = !string.IsNullOrEmpty(e.MediaSourceId) ? e.MediaSourceId : session.PlayState?.MediaSourceId;
        var audio = session.PlayState?.AudioStreamIndex;
        var subtitle = session.PlayState?.SubtitleStreamIndex;

        // 1. The session's entry holds this play: the one it already has, a pending one from PlaybackInfo, or a new one.
        // A play replaced here ended without a stop report: its held changes settle as they would at a stop.
        SettledChange? ended = null;
        var current = _registry.Get(session.Id);
        var same = current is not null && current.UserId == userId && current.Playing && current.ItemId == item.Id;
        if (!same && current is { Playing: true } && !config.DryRun)
        {
            _registry.UpdateExisting(session.Id, r => ended = r.PlayId == current.PlayId ? r.TakeSettled(_registry.Now, true, true, out _) : null);
        }

        var adopted = same ? null : _registry.Adopt(session.Id, session.DeviceId, session.Client, item.Id, userId);
        var resolveChoice = false;
        var entry = _registry.Update(session.Id, r =>
        {
            var sourceChanged = sourceId is not null && (r.MediaSourceId is not null || r.ChoiceLookupAttempted)
                && !string.Equals(sourceId, r.MediaSourceId, StringComparison.OrdinalIgnoreCase);
            if (sourceChanged || (adopted is null && (r.UserId != userId || r.ItemId != item.Id || (!r.Playing && !r.HasExpected))))
            {
                if (r.Playing && !config.DryRun) ended ??= r.TakeSettled(_registry.Now, true, true, out _);
                r.ResetPlay();
                r.Playing = true;
            }

            r.ItemId = item.Id;
            r.ItemName = item.Name;
            r.UserId = userId;
            r.Client = session.Client ?? r.Client;
            r.DeviceId = session.DeviceId ?? r.DeviceId;
            r.DeviceName = session.DeviceName ?? r.DeviceName;
            r.SessionToken = PlayRegistry.SessionToken(session);
            r.MediaSourceId = sourceId ?? r.MediaSourceId;
            if (!r.HasExpected && !r.ChoiceLookupAttempted && !config.DryRun)
            {
                // Reserve even a failed/empty attempt under the registry lock: progress is not a retry
                // loop. A new play/source resets it; PlaybackInfo can still supply expected tracks later.
                r.ChoiceLookupAttempted = true;
                r.ChoiceLookupPending = true;
                resolveChoice = true;
            }
        });
        try
        {
            if (ended is not null)
            {
                RememberSettled(ended, user, item);
            }

            // 2. No expected tracks yet (the app never asked PlaybackInfo with this session): Babelfin's choice, or the app's own.
            if (resolveChoice)
            {
                user ??= _userManager.GetUserById(userId);
                if (user is null) return;
                var choice = Choice(user, item, entry.MediaSourceId, config);
                if (choice.Found)
                {
                    // What the indices mean from now on, when the lookup fetched the source (a served decision fetches nothing).
                    var streams = PlayStreams.Of(choice.Source);
                    var reported = audio.HasValue || subtitle.HasValue;
                    // The cached choice was made for an app whose limits changed it (DeviceAudio/DeviceSubtitle): this play, which skipped
                    // the filter or whose registration wasn't adopted, may have received either track.
                    var device = choice.DeviceAudio is not null || choice.DeviceSubtitle is not null;
                    // Subtitles left to Jellyfin (only unlabelled tracks could fit) are Jellyfin's: never the app's own choice to trust.
                    var own = reported && (device
                        ? PlaybackInfoFilter.DiffersFromOwn(audio, choice.SubtitleNoCorrection ? null : subtitle, choice.Audio, choice.Subtitle, choice.DeviceAudio ?? choice.Audio, choice.DeviceSubtitle ?? choice.Subtitle)
                        : TrackIndices.Differs(audio, choice.SubtitleNoCorrection ? null : subtitle, choice.Audio, choice.Subtitle));
                    _registry.UpdateExisting(session.Id, r =>
                    {
                        if (r.PlayId == entry.PlayId && !r.HasExpected)
                        {
                            r.HasExpected = true;
                            r.ChoiceLookupPending = false;
                            r.ChoiceAudio = choice.Audio;
                            r.ChoiceSubtitle = choice.Subtitle;
                            r.SubtitleNoCorrection = choice.SubtitleNoCorrection;
                            if (!device)
                            {
                                r.ExpectedAudio = own ? audio ?? choice.Audio : choice.Audio;
                                r.ExpectedSubtitle = own && !choice.SubtitleNoCorrection ? subtitle ?? choice.Subtitle : choice.Subtitle;
                            }
                            else
                            {
                                // Either choice reported is expected as reported (not trusted). A stream the report doesn't name, where the
                                // two choices differ, has no expected track: correction never sends the device-free track to a play that
                                // may be on the one its app can play.
                                r.ExpectedAudio = own ? audio ?? choice.Audio : audio ?? (choice.DeviceAudio is not null ? null : choice.Audio);
                                r.ExpectedSubtitle = own && !choice.SubtitleNoCorrection ? subtitle ?? choice.Subtitle
                                    : choice.SubtitleNoCorrection ? choice.Subtitle
                                    : subtitle ?? (choice.DeviceSubtitle is not null ? null : choice.Subtitle);
                            }

                            r.Trusted |= own;
                            if (streams is not null && r.Streams?.IsFor(streams.SourceId) != true) r.Streams = streams;
                        }
                    });
                }
            }
        }
        finally
        {
            if (resolveChoice)
            {
                _registry.UpdateExisting(session.Id, r =>
                {
                    if (r.PlayId == entry.PlayId && r.ChoiceLookupPending)
                    {
                        r.ChoiceLookupPending = false;
                    }
                });
            }
        }

        // 3. The report itself.
        var plan = default(ReportPlan);
        var capabilities = session.Capabilities?.SupportedCommands;
        var now = _registry.Now;
        var after = _registry.UpdateExisting(session.Id, r =>
        {
            if (r.PlayId == entry.PlayId)
            {
                plan = Evaluate(r, audio, subtitle, now, config.CorrectAfterStart, config.ManualChangeAfterSeconds, config.DryRun, capabilities);
            }
        });
        if (after is null || after.PlayId != entry.PlayId) return;

        if (plan.HasCommands)
        {
            SendCorrection(session, userId, item, after, plan);
        }

        if (plan.Held)
        {
            _logger.LogInformation(
                "[Babelfin] {Client} changed {Item} to {Audio}/{Subtitle} during play (was {OldAudio}/{OldSubtitle}); remembered if it stays selected for {Seconds} s",
                session.Client,
                item.Name,
                plan.ManualAudio,
                plan.ManualSubtitle,
                plan.PreviousAudio,
                plan.PreviousSubtitle,
                SettlePeriod.TotalSeconds);
        }

        if (plan.Dropped)
        {
            _logger.LogInformation("[Babelfin] A track change on {Item} in {Client} didn't stay selected for {Seconds} s; not remembered", item.Name, session.Client, SettlePeriod.TotalSeconds);
        }

        if (plan.Settled is { } settled)
        {
            RememberSettled(settled, user, item);
        }
    }

    // Babelfin's choice for a play: the device-free one (the cache key has no device). DeviceAudio/DeviceSubtitle: the track a cached
    // choice made for an app's limits gave that app instead, per stream where it differs; null otherwise.
    private (bool Found, int? Audio, int? Subtitle, bool SubtitleNoCorrection, MediaSourceInfo? Source, int? DeviceAudio, int? DeviceSubtitle) Choice(User user, BaseItem item, string? sourceId, PluginConfiguration config)
    {
        var id = string.IsNullOrEmpty(sourceId) ? item.Id.ToString("N") : sourceId;
        if (_stats?.GetDecision(user.Id, item.Id, id) is { Decision: { } decision } record
            && record.Outcome == DecisionOutcome.Applied
            && record.At >= _registry.Now.AddMinutes(-Math.Max(1, config.ServedWindowMinutes)))
        {
            var used = decision.DeviceFree ?? decision;
            int? deviceAudio = decision.DeviceFree is not null && decision.AudioIndex != used.AudioIndex ? decision.AudioIndex : null;
            int? deviceSubtitle = decision.DeviceFree is not null && TrackIndices.Sub(decision.SubtitleIndex) != TrackIndices.Sub(used.SubtitleIndex) ? decision.SubtitleIndex : null;

            // A track left to the video has no expected index: the app's choice stands and is never corrected. Subtitles left only
            // because nothing but unlabelled tracks could fit take Jellyfin's own default (or off), never corrected, so a change is remembered.
            if (used.SubtitleIndex is null && used.SubtitleLeftUnlabelled)
            {
                return (true, used.AudioIndex, used.JellyfinSubtitleIndex ?? record.JellyfinSubtitleIndex ?? -1, true, null, deviceAudio, deviceSubtitle);
            }

            return (true, used.AudioIndex, used.SubtitleIndex, false, null, deviceAudio, deviceSubtitle);
        }

        // The lookup runs outside any PlaybackInfo request, so it decides without an app's limits.
        var source = Source(user, item, sourceId);
        var own = source is null || _stats is null ? null : (_stats.DecisionFor(source) ?? _stats.GetDecision(user.Id, item.Id, source.Id))?.Decision;
        own = own?.DeviceFree ?? own;
        if (source is null || (_stats is not null && own is null))
        {
            // Babelfin had nothing to say for this play.
            return (false, null, null, false, null, null, null);
        }

        var unlabelled = own is not null && own.SubtitleIndex is null && own.SubtitleLeftUnlabelled;
        return (true,
            own is not null && own.AudioIndex is null ? null : source.DefaultAudioStreamIndex,
            unlabelled ? source.DefaultSubtitleStreamIndex ?? -1 : own is not null && own.SubtitleIndex is null ? null : source.DefaultSubtitleStreamIndex,
            unlabelled,
            source,
            null,
            null);
    }

    private MediaSourceInfo? Source(User user, BaseItem item, string? sourceId)
    {
        IReadOnlyList<MediaSourceInfo>? sources;
        try
        {
            sources = StaticSources(item, user);
        }
        catch (Exception ex) when (ex is MissingMethodException || ex is MissingMemberException || ex is TypeLoadException)
        {
            // Jellyfin changed the member: no source, so Babelfin has nothing to say for this play, as for any empty lookup.
            if (Interlocked.Exchange(ref _staticSourcesChangedWarned, 1) == 0)
            {
                _logger.LogWarning(ex, "[Babelfin] Jellyfin changed IMediaSourceManager.GetStaticMediaSources; plays without a recent decision are left to the app until Babelfin is updated");
            }

            return null;
        }

        if (sources is null || sources.Count == 0)
        {
            return null;
        }

        return string.IsNullOrEmpty(sourceId)
            ? (sources.Count == 1 ? sources[0] : null)
            : sources.FirstOrDefault(s => string.Equals(s.Id, sourceId, StringComparison.OrdinalIgnoreCase));
    }

    // The call into Jellyfin's interface is bound when this method is compiled; kept apart so a member Jellyfin changed throws
    // MissingMethodException at the caller's try instead of failing the method that follows the report.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private IReadOnlyList<MediaSourceInfo>? StaticSources(BaseItem item, User user)
        => _mediaSourceManager.GetStaticMediaSources(item, true, user);

    private void SendCorrection(SessionInfo session, Guid userId, BaseItem item, PlayRecord entry, ReportPlan plan)
    {
        if (plan.SendAudio is { } audio)
        {
            _ = SendAsync(session.Id, userId, GeneralCommandType.SetAudioStreamIndex, audio, item.Name);
        }

        if (plan.SendSubtitle is { } subtitle)
        {
            _ = SendAsync(session.Id, userId, GeneralCommandType.SetSubtitleStreamIndex, subtitle, item.Name);
        }

        try
        {
            var details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ReportedAudioIndex"] = entry.LastReportedAudio?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                ["ReportedSubtitleIndex"] = entry.LastReportedSubtitle?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            };
            if (plan.SendAudio.HasValue)
            {
                details["AudioIndex"] = plan.SendAudio.Value.ToString(CultureInfo.InvariantCulture);
            }

            if (plan.SendSubtitle.HasValue)
            {
                details["SubtitleIndex"] = plan.SendSubtitle.Value.ToString(CultureInfo.InvariantCulture);
            }

            if (!string.IsNullOrWhiteSpace(session.Client))
            {
                details["Client"] = session.Client;
            }

            var app = string.IsNullOrWhiteSpace(session.Client) ? "the app" : session.Client;
            _activity.Add(new ActivityEntry(_registry.Now, ActivityKinds.CorrectionSent, userId, item.Id, "Switched " + item.Name + " to the chosen tracks in " + app, details));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Babelfin] Couldn't write an activity entry");
        }

        _logger.LogInformation(
            "[Babelfin] {Client} started {Item} with {Audio}/{Subtitle}; asked it to switch to {NewAudio}/{NewSubtitle}",
            session.Client,
            item.Name,
            entry.LastReportedAudio,
            entry.LastReportedSubtitle,
            plan.SendAudio,
            plan.SendSubtitle);
    }

    private async Task SendAsync(string sessionId, Guid userId, GeneralCommandType type, int index, string? itemName)
    {
        try
        {
            var command = new GeneralCommand
            {
                Name = type,
                ControllingUserId = userId,
                Arguments = { ["Index"] = index.ToString(CultureInfo.InvariantCulture) },
            };
            await _sessionManager.SendGeneralCommand(sessionId, sessionId, command, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Babelfin] Couldn't send {Command} for {Item}", type, itemName);
        }
    }

    // Never throws: it runs before a report's own work (a play replaced without a stop), so a failure to remember the previous
    // play must not leave the next one untracked.
    private void RememberSettled(SettledChange change, User? user, BaseItem? item)
    {
        try
        {
            RememberSettledCore(change, user, item);
        }
        catch (Exception ex)
        {
            var name = item is not null && item.Id == change.ItemId ? item.Name : change.ItemId?.ToString("N");
            _logger.LogWarning(ex, "[Babelfin] Couldn't remember a track change on {Item}", name);
        }
    }

    private static bool IsThemeMedia(BaseItem item) => item.ExtraType is ExtraType.ThemeVideo or ExtraType.ThemeSong;

    private void RememberSettledCore(SettledChange change, User? user, BaseItem? item)
    {
        user = user?.Id == change.UserId ? user : _userManager.GetUserById(change.UserId);
        item = item is not null && item.Id == change.ItemId ? item : change.ItemId is { } itemId ? _libraryManager.GetItemById(itemId) : null;
        if (user is null || item is null)
        {
            _logger.LogDebug("[Babelfin] A settled track change has no person or item any more; not remembered");
            return;
        }

        var source = Source(user, item, change.MediaSourceId);
        if (source is null)
        {
            _logger.LogDebug("[Babelfin] A track change on {Item} has no single media source to describe; not remembered", item.Name);
            return;
        }

        // The app keeps the numbering the play started with: a rescan since then (an external subtitle added) renumbered the
        // source's streams, so the indices are described against the play's snapshot of them when there is one.
        var streams = change.Streams is { } snapshot && snapshot.IsFor(source.Id) ? snapshot : null;
        if (streams is not null && streams.Fingerprint != PlayStreams.FingerprintOf(source))
        {
            _logger.LogDebug("[Babelfin] The streams of {Item} were renumbered during play; the track change is described as the play numbered them", item.Name);
        }

        // Each stream keeps the order in which its own change was observed.
        if (change.Audio is { } together && change.Subtitle is { } alongside && together.Order == alongside.Order)
        {
            _recorder.Record(user, item, source, together.Index, alongside.Index, together.Previous, alongside.Previous, change.Client, together.Order, streams);
            return;
        }

        if (change.Audio is { } audio)
        {
            _recorder.Record(user, item, source, audio.Index, null, audio.Previous, null, change.Client, audio.Order, streams);
        }

        if (change.Subtitle is { } subtitle)
        {
            _recorder.Record(user, item, source, null, subtitle.Index, null, subtitle.Previous, change.Client, subtitle.Order, streams);
        }
    }
}
