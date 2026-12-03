using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Playback;

public sealed partial class PlaybackMonitor
{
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
                                if (!own && audio.HasValue && choice.DeviceAudio.HasValue && audio == choice.DeviceAudio)
                                {
                                    r.ReportChoiceAudio = choice.Audio;
                                    r.ChoiceAudioAcknowledged = true;
                                }

                                if (!own && !choice.SubtitleNoCorrection && subtitle.HasValue && choice.DeviceSubtitle.HasValue
                                    && TrackIndices.Sub(subtitle) == TrackIndices.Sub(choice.DeviceSubtitle))
                                {
                                    r.ReportChoiceSubtitle = TrackIndices.SubOrNull(choice.Subtitle);
                                    r.ChoiceSubtitleAcknowledged = true;
                                }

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

}
