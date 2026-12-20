using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Playback;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Api;

public sealed partial class PlaybackInfoFilter
{
    // Logs the outcome, works out the play's expected tracks and any manual change, registers the play (replacing the request's
    // indices when the play accepts it), then remembers a pre-play manual choice and writes compatibility mode's selection. Sets
    // holder.Keep when the action may decide with the app's device profile.
    private void ApplyOutcome(PlaybackInfoRequest request, PlaybackInfoChoice choice, PlaybackInfoAssessment assessment, DeviceScopeHolder holder)
    {
        var config = request.Config;
        var user = request.User;
        var item = request.Item;
        var client = request.Client;
        var mode = request.Mode;
        var entry = request.Entry;
        var mediaSourceId = choice.MediaSourceId;
        var choiceAudio = choice.ChoiceAudio;
        var choiceSubtitle = choice.ChoiceSubtitle;
        var askedAudio = assessment.AskedAudio;
        var askedSubtitle = assessment.AskedSubtitle;
        var repeat = assessment.Repeat;
        var outcome = assessment.Outcome;

        if (config.DryRun)
        {
            // Nothing is written in a dry run: the action's decisions only feed the dry-run log, which then shows the app's tracks.
            holder.Keep = true;
            if (choice.BaseAudio == choiceAudio && choice.BaseSubtitle == choiceSubtitle)
            {
                _logger.LogInformation(
                    "[Babelfin] Dry run: PlaybackInfo for {Item} from {Client} ({Mode}): asked {OldAudio}/{OldSubtitle}, Babelfin {NewAudio}/{NewSubtitle} → would {Outcome}, mediaSourceId {Id}",
                    item.Name,
                    client,
                    mode,
                    request.ObservedAudio,
                    request.ObservedSubtitle,
                    choiceAudio,
                    choiceSubtitle,
                    outcome,
                    mediaSourceId);
                return;
            }

            // The manual streams a pre-play pick would have (see below): each named stream that is no echo and differs from the
            // picker's track, or from Babelfin's choice without a picker. A repeat is never rewritten, so its streams don't matter here.
            var pickerAudio = choice.Served is not null ? choice.ServedAudio : choiceAudio;
            var pickerSubtitle = choice.Served is not null ? choice.ServedSubtitle : choiceSubtitle;
            var (wouldRewriteAudio, wouldRewriteSubtitle) = Rewrites(choice, assessment,
                askedAudio.HasValue && !assessment.EchoAudio && askedAudio != pickerAudio,
                askedSubtitle.HasValue && !assessment.EchoSubtitle && (!pickerSubtitle.HasValue || TrackIndices.Sub(askedSubtitle) != TrackIndices.Sub(pickerSubtitle)));
            _logger.LogInformation(
                "[Babelfin] Dry run: PlaybackInfo for {Item} from {Client} ({Mode}): asked {OldAudio}/{OldSubtitle}, Babelfin {NewAudio}/{NewSubtitle} for this app ({FreeAudio}/{FreeSubtitle} without its limits) → would {Outcome}{Rewrite}, mediaSourceId {Id}",
                item.Name,
                client,
                mode,
                request.ObservedAudio,
                request.ObservedSubtitle,
                choiceAudio,
                choiceSubtitle,
                choice.BaseAudio,
                choice.BaseSubtitle,
                outcome,
                wouldRewriteAudio || wouldRewriteSubtitle ? ", asking for the tracks this app can play" : string.Empty,
                mediaSourceId);
            return;
        }

        int? expectedAudio, expectedSubtitle;
        if (outcome == PlaybackInfoOutcome.Replace)
        {
            // An echoed stream keeps the track the play was given (the request names it); only the other stream is replaced.
            expectedAudio = assessment.EchoAudio ? askedAudio : choiceAudio;
            expectedSubtitle = assessment.EchoSubtitle ? askedSubtitle : choiceSubtitle;
            // The replacement itself is logged once the play accepted the request (after Register).
            _logger.LogDebug(
                "[Babelfin] PlaybackInfo for {Item} from {Client} ({Mode}): Babelfin's {NewAudio}/{NewSubtitle} differs from the request's {OldAudio}/{OldSubtitle}",
                item.Name,
                client,
                mode,
                expectedAudio,
                expectedSubtitle,
                askedAudio,
                askedSubtitle);
        }
        else
        {
            expectedAudio = choice.AudioLeft ? null : askedAudio ?? (repeat ? entry!.ExpectedAudio : choiceAudio);
            expectedSubtitle = choice.SubtitleLeft && !choice.SubtitleUnlabelled ? null : askedSubtitle ?? (repeat ? entry!.ExpectedSubtitle : choiceSubtitle);
        }

        var trusted = outcome != PlaybackInfoOutcome.Replace && assessment.HasExplicit && assessment.DiffersFromChoice;
        var manualAudio = false;
        var manualSubtitle = false;
        int? previousAudio = null, previousSubtitle = null;
        if (outcome == PlaybackInfoOutcome.Manual)
        {
            // A stream the request didn't name didn't change.
            previousAudio = askedAudio is null ? expectedAudio : repeat ? entry!.ExpectedAudio : choice.Served is not null ? choice.ServedAudio : choiceAudio;
            previousSubtitle = askedSubtitle is null ? expectedSubtitle : repeat ? entry!.ExpectedSubtitle : choice.Served is not null ? choice.ServedSubtitle : choiceSubtitle;
            if (repeat)
            {
                _logger.LogInformation(
                    "[Babelfin] PlaybackInfo for {Item} from {Client}: a manual choice during play ({Audio}/{Subtitle}, was {OldAudio}/{OldSubtitle}); trusted, and remembered if it stays selected for {Seconds} s",
                    item.Name,
                    client,
                    expectedAudio,
                    expectedSubtitle,
                    previousAudio,
                    previousSubtitle,
                    PlaybackMonitor.SettlePeriod.TotalSeconds);
            }
            else
            {
                _logger.LogInformation(
                    "[Babelfin] PlaybackInfo for {Item} from {Client}: a manual choice ({Audio}/{Subtitle}, was {OldAudio}/{OldSubtitle}); trusted and remembered",
                    item.Name,
                    client,
                    expectedAudio,
                    expectedSubtitle,
                    previousAudio,
                    previousSubtitle);
            }

            // A stream repeating what an earlier response gave this app is no pick, even next to a stream changed by hand.
            manualAudio = askedAudio.HasValue && !assessment.EchoAudio && expectedAudio.HasValue && expectedAudio != previousAudio;
            manualSubtitle = askedSubtitle.HasValue && !assessment.EchoSubtitle && expectedSubtitle.HasValue
                && (!previousSubtitle.HasValue || TrackIndices.Sub(expectedSubtitle) != TrackIndices.Sub(previousSubtitle));
        }

        // A stream naming the choice without the app's limits (the picker's track) is asked for as the track this app can play.
        var (rewriteAudio, rewriteSubtitle) = Rewrites(choice, assessment, manualAudio, manualSubtitle);
        if (rewriteAudio)
        {
            expectedAudio = choiceAudio;
        }

        if (rewriteSubtitle)
        {
            expectedSubtitle = choiceSubtitle;
        }

        // A request with a rewritten stream is logged and entered once the play accepted it (after Register), so both show the track
        // the app was actually sent. Stale indices left untouched in Trust mode are not logged as the app's own choice.
        var keptEntry = outcome == PlaybackInfoOutcome.Trust && trusted && !repeat && !assessment.StaleIndices;
        if (keptEntry && !rewriteAudio && !rewriteSubtitle)
        {
            _logger.LogInformation("[Babelfin] PlaybackInfo for {Item} from {Client} ({Mode}): the app's own choice {Audio}/{Subtitle} is kept", item.Name, client, mode, askedAudio, askedSubtitle);
            // Subtitles left to the video are Jellyfin's, not Babelfin's choice.
            AddTrustedEntry(user, item, client, askedAudio, askedSubtitle, choiceAudio, choice.SubtitleLeft ? null : choiceSubtitle);
        }

        var registration = new PlaybackInfoRegistration(
            Session: request.Session,
            DeviceId: request.DeviceId,
            Client: client,
            User: user,
            Item: item,
            Source: choice.Source,
            SessionSnapshot: request.SessionSnapshot,
            PendingSnapshot: request.PendingSnapshot,
            Repeat: repeat,
            Switching: assessment.Switching,
            Outcome: outcome,
            Trusted: trusted,
            ManualAudio: manualAudio,
            ManualSubtitle: manualSubtitle,
            ExpectedAudio: expectedAudio,
            ExpectedSubtitle: expectedSubtitle,
            PreviousAudio: previousAudio,
            PreviousSubtitle: previousSubtitle,
            ChoiceAudio: choiceAudio,
            ChoiceSubtitle: choiceSubtitle,
            // The play remembers that its expected track is the one chosen for this app, so a later request of the play naming it is
            // judged by what the play was given (Assess).
            ExpectedAudioForApp: choice.BaseAudio != choiceAudio && expectedAudio.HasValue && expectedAudio == choiceAudio,
            ExpectedSubtitleForApp: TrackIndices.Sub(choice.BaseSubtitle) != TrackIndices.Sub(choiceSubtitle)
                && expectedSubtitle.HasValue && TrackIndices.Sub(expectedSubtitle) == TrackIndices.Sub(choiceSubtitle),
            SubtitleNoCorrection: choice.SubtitleUnlabelled,
            ObservedAudio: request.ObservedAudio,
            ObservedSubtitle: request.ObservedSubtitle,
            Now: request.Now,
            Order: request.Order);

        // The action decides with the app's profile only for a play registered under a session or device id: the play then expects
        // the app's tracks. Set before Register, so a failure in its callback after those were written still keeps the device.
        holder.Keep = request.Session is not null || !string.IsNullOrEmpty(request.DeviceId);
        var accepted = Register(registration,
            (audio, subtitle) =>
            {
                if (outcome == PlaybackInfoOutcome.Replace)
                {
                    var writeAudio = !choice.AudioLeft && audio && !assessment.EchoAudio;
                    var writeSubtitle = !choice.SubtitleLeft && subtitle && !assessment.EchoSubtitle;
                    Replace(request.Args, request.Dto, choice.Source, choice.SetSourceId && (writeAudio || writeSubtitle) ? mediaSourceId : null, writeAudio, writeSubtitle);
                }
                else if (rewriteAudio || rewriteSubtitle)
                {
                    var writeAudio = rewriteAudio && audio;
                    var writeSubtitle = rewriteSubtitle && subtitle;
                    Replace(request.Args, request.Dto, choice.Source, choice.SetSourceId && (writeAudio || writeSubtitle) ? mediaSourceId : null, writeAudio, writeSubtitle);
                }
            });
        holder.Keep &= accepted.Registered;

        if (keptEntry && (rewriteAudio || rewriteSubtitle))
        {
            // A rewritten stream is the track it became only when the play accepted that stream; otherwise the app plays what it named.
            var keptAudio = rewriteAudio && accepted.Audio ? choiceAudio : askedAudio;
            var keptSubtitle = rewriteSubtitle && accepted.Subtitle ? choiceSubtitle : askedSubtitle;
            _logger.LogInformation("[Babelfin] PlaybackInfo for {Item} from {Client} ({Mode}): the app's own choice {Audio}/{Subtitle} is kept", item.Name, client, mode, keptAudio, keptSubtitle);
            AddTrustedEntry(user, item, client, keptAudio, keptSubtitle, choiceAudio, choice.SubtitleLeft ? null : choiceSubtitle);
        }

        if (!accepted.Registered)
        {
            _logger.LogDebug(
                "[Babelfin] PlaybackInfo for {Item} from {Client}: the session's play changed during the request; request left unchanged ({Outcome} not applied)",
                item.Name,
                client,
                outcome);
        }
        else if (outcome == PlaybackInfoOutcome.Replace && (accepted.Audio || accepted.Subtitle))
        {
            if (assessment.StaleIndices)
            {
                _logger.LogInformation(
                    "[Babelfin] PlaybackInfo for {Item} from {Client} ({Mode}): stale stream indices ({OldAudio}/{OldSubtitle}) replaced with Babelfin's choice ({NewAudio}/{NewSubtitle}), mediaSourceId {Id}",
                    item.Name,
                    client,
                    mode,
                    request.ObservedAudio,
                    request.ObservedSubtitle,
                    expectedAudio,
                    choice.SubtitleLeft ? null : expectedSubtitle,
                    mediaSourceId);
            }
            else
            {
                _logger.LogInformation(
                    "[Babelfin] PlaybackInfo for {Item} from {Client} ({Mode}): audio {OldAudio}→{NewAudio}, subs {OldSubtitle}→{NewSubtitle}, mediaSourceId {Id}",
                    item.Name,
                    client,
                    mode,
                    askedAudio,
                    expectedAudio,
                    askedSubtitle,
                    choice.SubtitleLeft ? null : expectedSubtitle,
                    mediaSourceId);
            }
        }
        else if (assessment.StaleIndices && outcome == PlaybackInfoOutcome.Trust && assessment.DiffersFromChoice)
        {
            _logger.LogDebug(
                "[Babelfin] PlaybackInfo for {Item} from {Client} ({Mode}): stale stream indices ({OldAudio}/{OldSubtitle}) not remembered",
                item.Name,
                client,
                mode,
                request.ObservedAudio,
                request.ObservedSubtitle);
        }
        else if ((rewriteAudio && accepted.Audio) || (rewriteSubtitle && accepted.Subtitle))
        {
            _logger.LogInformation(
                "[Babelfin] PlaybackInfo for {Item} from {Client} ({Mode}): audio {OldAudio}→{NewAudio}, subs {OldSubtitle}→{NewSubtitle}, a track this app can play without converting",
                item.Name,
                client,
                mode,
                askedAudio,
                rewriteAudio && accepted.Audio ? choiceAudio : askedAudio,
                askedSubtitle,
                rewriteSubtitle && accepted.Subtitle ? choiceSubtitle : askedSubtitle);
        }

        // A change during play is held on the play until it settles (Register); a pre-play choice is remembered now.
        if (outcome == PlaybackInfoOutcome.Manual && !repeat && ((manualAudio && accepted.Audio) || (manualSubtitle && accepted.Subtitle)))
        {
            _recorder.Record(user, item, choice.Source,
                manualAudio && accepted.Audio ? expectedAudio : previousAudio,
                manualSubtitle && accepted.Subtitle ? expectedSubtitle : previousSubtitle,
                previousAudio, previousSubtitle, client, request.Order);
        }

        // Jellyfin clears a remembered index on every progress report while the person's own "remember selections" flag for that
        // stream is off, so such a write is pointless: that stream gets no value (left alone), and with both flags off nothing is written.
        // Subtitles left to the video are never written.
        if (config.CompatibilityMode && accepted.Audio && accepted.Subtitle
            && (user.RememberAudioSelections || user.RememberSubtitleSelections))
        {
            // Jellyfin remembers one selection per person and item, for every app: a stream whose value came from Babelfin's choice is
            // written as the choice without the app's limits; a stream the request named (a pick by hand) stays as named.
            var fromChoiceAudio = (outcome == PlaybackInfoOutcome.Replace || askedAudio is null || rewriteAudio || assessment.EchoAudio)
                && !(outcome == PlaybackInfoOutcome.Manual && manualAudio);
            var fromChoiceSubtitle = (outcome == PlaybackInfoOutcome.Replace || askedSubtitle is null || rewriteSubtitle || assessment.EchoSubtitle)
                && !(outcome == PlaybackInfoOutcome.Manual && manualSubtitle);
            // An echoed stream is the track an earlier request of this play received as the choice for the app, even where this
            // request's own choice is the one without the app's limits.
            var compatAudio = fromChoiceAudio && (assessment.EchoAudio || (choice.BaseAudio != choiceAudio && expectedAudio == choiceAudio))
                ? choice.BaseAudio
                : expectedAudio;
            var compatSubtitle = fromChoiceSubtitle && (assessment.EchoSubtitle || (TrackIndices.Sub(choice.BaseSubtitle) != TrackIndices.Sub(choiceSubtitle)
                    && expectedSubtitle.HasValue && TrackIndices.Sub(expectedSubtitle) == TrackIndices.Sub(choiceSubtitle)))
                ? choice.BaseSubtitle
                : expectedSubtitle;
            WriteCompatibility(user, item,
                user.RememberAudioSelections ? compatAudio : null,
                user.RememberSubtitleSelections && !choice.SubtitleLeft ? compatSubtitle : null);
        }
    }

    // The rewrite rule, per stream: outside a repeat, a replacement and stale indices, a stream naming the choice without the app's
    // limits, where the app's limits changed it, is asked for as the choice for this app, unless a pre-play pick changed that stream by hand.
    private static (bool Audio, bool Subtitle) Rewrites(PlaybackInfoChoice choice, PlaybackInfoAssessment assessment, bool manualAudio, bool manualSubtitle)
    {
        if (assessment.Repeat || assessment.Outcome == PlaybackInfoOutcome.Replace || assessment.StaleIndices)
        {
            return (false, false);
        }

        var manual = assessment.Outcome == PlaybackInfoOutcome.Manual;
        var audio = assessment.AskedAudio.HasValue && assessment.AskedAudio == choice.BaseAudio && choice.BaseAudio != choice.ChoiceAudio
            && !(manual && manualAudio);
        var subtitle = assessment.AskedSubtitle.HasValue && TrackIndices.Sub(assessment.AskedSubtitle) == TrackIndices.Sub(choice.BaseSubtitle)
            && TrackIndices.Sub(choice.BaseSubtitle) != TrackIndices.Sub(choice.ChoiceSubtitle) && !(manual && manualSubtitle);
        return (audio, subtitle);
    }

    private static bool IsNewer(ManualChangeOrder order, ManualChangeOrder? previous) =>
        previous is { } value && order.Epoch == value.Epoch && order.Sequence > value.Sequence;

    private (bool Registered, bool Audio, bool Subtitle) Register(PlaybackInfoRegistration info, Action<bool, bool> applyRequest)
    {
        var pending = info.Session is null || info.Switching;
        var snapshot = pending ? info.PendingSnapshot : info.SessionSnapshot;
        var acceptAudio = true;
        var acceptSubtitle = true;
        void Apply(PlayRecord r)
        {
            var supersededSnapshot = snapshot is not null && r.PlayId != snapshot.PlayId;
            if (snapshot is not null && !supersededSnapshot)
            {
                if (r.PlayId != snapshot.PlayId || r.UserId != snapshot.UserId || r.ItemId != snapshot.ItemId
                    || (snapshot.MediaSourceId is not null && !string.Equals(r.MediaSourceId, snapshot.MediaSourceId, StringComparison.OrdinalIgnoreCase)))
                {
                    acceptAudio = false;
                    acceptSubtitle = false;
                    return;
                }
                acceptAudio = info.Outcome == PlaybackInfoOutcome.Manual && info.ManualAudio && r.ManualAudioOrder is not null
                    ? IsNewer(info.Order, r.ManualAudioOrder)
                    : r.ManualAudioRevision == snapshot.ManualAudioRevision;
                acceptSubtitle = info.Outcome == PlaybackInfoOutcome.Manual && info.ManualSubtitle && r.ManualSubtitleOrder is not null
                    ? IsNewer(info.Order, r.ManualSubtitleOrder)
                    : r.ManualSubtitleRevision == snapshot.ManualSubtitleRevision;
            }
            var sourceChanged = r.MediaSourceId is not null && !string.Equals(r.MediaSourceId, info.Source.Id, StringComparison.OrdinalIgnoreCase);
            if ((!info.Repeat && !r.Playing && !((snapshot is null || supersededSnapshot) && r.PreparationOrder is not null)) || sourceChanged)
            {
                r.ResetPlay();
            }

            r.ExpireCommands(info.Now);
            if (info.Repeat && !sourceChanged)
            {
                if (acceptAudio) r.ObserveAudio(info.ObservedAudio, info.Now);
                // A PlaybackInfo echo acknowledges that stream once. Advance the report baseline
                // too, so its following progress report cannot turn the same echo into memory.
                if (acceptAudio && r.IsAudioCommandEcho(info.ObservedAudio, info.Now))
                {
                    r.ClearAudioCommand();
                    r.LastReportedAudio = info.ObservedAudio;
                }
                if (acceptSubtitle && r.IsSubtitleCommandEcho(info.ObservedSubtitle, info.Now))
                {
                    r.ClearSubtitleCommand();
                    r.LastReportedSubtitle = info.ObservedSubtitle;
                }
            }

            r.ItemId = info.Item.Id;
            r.ItemName = info.Item.Name;
            r.UserId = info.User.Id;
            r.Client = info.Client ?? r.Client;
            r.DeviceId = info.DeviceId ?? r.DeviceId;
            r.DeviceName = info.Session?.DeviceName ?? r.DeviceName;
            if (info.Session is not null) r.SessionToken = PlayRegistry.SessionToken(info.Session);
            r.MediaSourceId = info.Source.Id;
            // The numbering the app plays with is fixed by the play's first PlaybackInfo: a later one during the same play keeps it,
            // so a rescan that renumbers the streams mid-play cannot change what a settled change describes.
            if (r.Streams?.IsFor(info.Source.Id) != true) r.Streams = PlayStreams.Of(info.Source);
            r.HasExpected = true;
            r.ChoiceLookupPending = false;
            if (acceptAudio)
            {
                r.ExpectedAudio = info.ExpectedAudio;
                r.ChoiceAudio = info.ChoiceAudio;
                r.ExpectedAudioForApp = info.ExpectedAudioForApp;
            }
            if (acceptSubtitle)
            {
                r.ExpectedSubtitle = info.ExpectedSubtitle;
                r.ChoiceSubtitle = info.ChoiceSubtitle;
                r.ExpectedSubtitleForApp = info.ExpectedSubtitleForApp;
                r.SubtitleNoCorrection = info.SubtitleNoCorrection;
            }
            r.Trusted |= info.Trusted;
            if (info.Outcome == PlaybackInfoOutcome.Manual && ((info.ManualAudio && acceptAudio) || (info.ManualSubtitle && acceptSubtitle)))
            {
                r.ManualChanged = true;
                // Explicit PlaybackInfo picks and progress-report picks retire the same
                // per-stream startup acknowledgement. Leave the other stream untouched.
                // A change during play is held until it settles; a pre-play choice, remembered at once, replaces a held one.
                if (info.ManualAudio && acceptAudio)
                {
                    r.ReportChoiceAudio = info.ChoiceAudio;
                    r.ManualAudioChanged = true;
                    r.ManualAudioRevision++;
                    r.ManualAudioOrder = info.Order;
                    if (info.Repeat) r.HoldAudioChange(info.ExpectedAudio, info.PreviousAudio, info.Now, info.Order);
                    else r.PendingAudio = null;
                }
                if (info.ManualSubtitle && acceptSubtitle)
                {
                    r.ReportChoiceSubtitle = TrackIndices.SubOrNull(info.ChoiceSubtitle);
                    r.ManualSubtitleChanged = true;
                    r.ManualSubtitleRevision++;
                    r.ManualSubtitleOrder = info.Order;
                    r.LastSubtitleChangedAt = info.Now;
                    if (info.Repeat) r.HoldSubtitleChange(info.ExpectedSubtitle, info.PreviousSubtitle, info.Now, info.Order);
                    else r.PendingSubtitle = null;
                }
                if (info.Repeat)
                {
                    // The progress reports that follow show the new tracks: not a second manual change.
                    if (info.ManualAudio && acceptAudio) r.LastReportedAudio = info.ExpectedAudio;
                    if (info.ManualSubtitle && acceptSubtitle) r.LastReportedSubtitle = info.ExpectedSubtitle;
                    r.LastProgressAt = info.Now;
                }
            }
            applyRequest(acceptAudio, acceptSubtitle);
        }

        if (info.Session is not null || !string.IsNullOrEmpty(info.DeviceId))
        {
            if (!_registry.TryUpdatePlaybackInfo(info.Session?.Id, info.DeviceId, info.Client, info.Item.Id, info.User.Id, info.SessionSnapshot, info.PendingSnapshot, pending, info.Source.Id, info.Order, Apply, info.Repeat))
                return (false, false, false);
        }
        else
        {
            // Without a session or device there is no tracked identity to compare.
            applyRequest(true, true);
        }
        return (true, acceptAudio, acceptSubtitle);
    }

    // The call into Jellyfin's interface is bound when this method is compiled; kept apart so a member Jellyfin changed throws
    // MissingMethodException at the caller's try instead of failing the method that handles the request.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private IReadOnlyList<MediaSourceInfo>? StaticSources(BaseItem item, User user)
        => _mediaSourceManager.GetStaticMediaSources(item, true, user);

    private void Replace(IDictionary<string, object?> args, object? dto, MediaSourceInfo source, string? setSourceId, bool audio, bool subtitle)
    {
        var willWriteAudio = audio && source.DefaultAudioStreamIndex.HasValue;
        var willWriteSubtitle = subtitle && source.DefaultSubtitleStreamIndex.HasValue;
        if (setSourceId is not null && (willWriteAudio || willWriteSubtitle))
        {
            args[MediaSourceIdArgument] = setSourceId;
            SetDtoValue(dto, DtoMediaSourceIdProperty, setSourceId);
        }

        if (willWriteAudio)
        {
            args[AudioStreamIndexArgument] = source.DefaultAudioStreamIndex;
            SetDtoValue(dto, DtoAudioStreamIndexProperty, source.DefaultAudioStreamIndex);
        }

        if (willWriteSubtitle)
        {
            args[SubtitleStreamIndexArgument] = source.DefaultSubtitleStreamIndex;
            SetDtoValue(dto, DtoSubtitleStreamIndexProperty, source.DefaultSubtitleStreamIndex);
        }
    }

    private SessionInfo? FindSession(string? deviceId, string? client, Guid userId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return null;
        }

        SessionInfo? fallback = null;
        foreach (var session in _sessionManager.Sessions ?? Enumerable.Empty<SessionInfo>())
        {
            if (session is not null
                && !string.IsNullOrEmpty(session.Id)
                && string.Equals(session.DeviceId, deviceId, StringComparison.Ordinal)
                && (string.IsNullOrEmpty(client) || string.Equals(session.Client, client, StringComparison.OrdinalIgnoreCase)))
            {
                if (session.UserId == userId)
                {
                    return session;
                }

                if (session.UserId == Guid.Empty && fallback is null)
                {
                    fallback = session;
                }
            }
        }

        return fallback;
    }

    /// <summary>Whether a play has actually started and still has a recent server-received progress report.</summary>
    /// <param name="entry">The session's play.</param>
    /// <param name="now">Current server time.</param>
    /// <returns>True only for a reported, recent play; preparing PlaybackInfo is not playback.</returns>
    public static bool IsActivePlay(PlayRecord? entry, DateTime now)
        => entry is { Playing: true, StartedAt: { } started, LastProgressAt: { } progress }
            && started <= progress && progress <= now && progress >= now - RepeatWindow;

    /// <summary>A paused play remains a repeat in replace-unless-manual mode, even after the progress window.</summary>
    public static bool IsRepeat(PlayRecord? entry, Guid itemId, AppModeKind mode, DateTime now)
        => entry is not null && entry.Playing && entry.ItemId == itemId
            && ((mode == AppModeKind.ReplaceUnlessManual && entry.StartedAt.HasValue) || entry.LastProgressAt >= now - RepeatWindow);

    // A play an earlier PlaybackInfo registered for this item and source that has not started playing.
    private static bool IsPrepared(PlayRecord? play, Guid itemId, string sourceId)
        => play is { HasExpected: true, Playing: false } && play.ItemId == itemId
            && (play.MediaSourceId is null || string.Equals(play.MediaSourceId, sourceId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a served picker belongs to the new choice rather than the preceding autoplay transition: during autoplay, the item was
    /// served after the last stop and at least <see cref="PickerUseTime"/> before <paramref name="now"/>, by the latest or the previous serve.</summary>
    public static bool IsFreshPrePlayChoice(DecisionRecord? served, PlayRecord? entry, bool autoplay, DateTime now, bool switching = false)
        // While another item still plays, its last stop belongs to an older transition. A response may just be a prefetch.
        => served is not null && !switching && (!autoplay
            || (entry?.LastStoppedAt is { } lastStop && (UsableAfter(served.At, lastStop, now) || UsableAfter(served.PreviousServedAt, lastStop, now))));

    /// <summary>The serve a pre-play picker was filled from. A serve younger than <see cref="PickerUseTime"/> at the request is the app's
    /// fetch right before PlaybackInfo (jellyfin-web always makes one), which shows Babelfin's current choice, never what the page's
    /// picker showed: the newest earlier serve at least <see cref="PickerUseTime"/> before the request (or else the immediate previous
    /// serve within the served window) is the picker. With no earlier serve inside the served window there is no picker evidence.</summary>
    /// <param name="served">The newest serve within the served window, or null.</param>
    /// <param name="now">The time of the request (UTC).</param>
    /// <param name="windowStart">The start of the served window (UTC).</param>
    /// <returns>The picker serve, or null when there is none.</returns>
    public static DecisionRecord? PickerServe(DecisionRecord? served, DateTime now, DateTime windowStart)
    {
        if (served is null || served.At <= now - PickerUseTime)
        {
            return served;
        }

        var pickerCutoff = now - PickerUseTime;
        if (served.RecentServes is { Count: > 1 } recent)
        {
            ServedEntry? fallback = null;
            for (var i = 1; i < recent.Count; i++)
            {
                var candidate = recent[i];
                if (candidate.At < windowStart)
                {
                    continue;
                }

                fallback ??= candidate;
                if (candidate.At <= pickerCutoff)
                {
                    return new DecisionRecord(
                        candidate.At,
                        candidate.AudioIndex,
                        candidate.SubtitleIndex,
                        null,
                        DecisionOutcome.PassedThrough,
                        LayoutFingerprint: candidate.LayoutFingerprint);
                }
            }

            if (fallback is not null)
            {
                return new DecisionRecord(
                    fallback.At,
                    fallback.AudioIndex,
                    fallback.SubtitleIndex,
                    null,
                    DecisionOutcome.PassedThrough,
                    LayoutFingerprint: fallback.LayoutFingerprint);
            }

            return null;
        }

        return served.PreviousServedAt is { } previous && previous >= windowStart
            ? new DecisionRecord(
                previous,
                served.PreviousServedAudio,
                served.PreviousServedSubtitle,
                null,
                DecisionOutcome.PassedThrough,
                LayoutFingerprint: served.PreviousServedLayout)
            : null;
    }

    private static bool UsableAfter(DateTime? servedAt, DateTime lastStop, DateTime now)
        => servedAt > lastStop && servedAt <= now - PickerUseTime;

    private AppModeKind AppModeFor(PluginConfiguration config, string? client)
    {
        client = client?.Trim();
        if (string.IsNullOrEmpty(client) || client.Length > SettingsValidator.MaxClientLength)
        {
            return config.UnknownAppMode;
        }

        var configLock = Plugin.Instance?.ConfigLock ?? FallbackConfigLock;
        if (config.ConfigVersion > PluginConfiguration.CurrentVersion)
        {
            // A future schema is read-only until an explicit admin save, including discovery metadata.
            lock (configLock)
            {
                return config.FindAppMode(client)?.Mode ?? config.UnknownAppMode;
            }
        }

        lock (configLock)
        {
            var now = _registry.Now;
            if (!SeenMarks.TryGetValue(client, out var marked) || marked < now - SeenInterval)
            {
                foreach (var key in SeenMarks.Where(p => p.Value < now - SeenInterval).Select(p => p.Key).ToList())
                {
                    SeenMarks.TryRemove(key, out _);
                }

                while (SeenMarks.Count >= SettingsValidator.MaxAppModes)
                {
                    SeenMarks.TryRemove(SeenMarks.MinBy(p => p.Value).Key, out _);
                }

                SeenMarks[client] = now;
                try
                {
                    var save = DiscoverySaves.GetValue(config, _ => new DiscoverySave());
                    if (config.NoteAppSeen(client, now) && now - save.At >= SeenInterval)
                    {
                        // Client names are untrusted: bound writes across names, including failed attempts.
                        save.At = now;
                        // Discovery metadata must not invalidate decision caches or raise ConfigurationChanged.
                        Plugin.Instance?.SaveConfiguration();
                    }
                }
                catch (Exception ex)
                {
                    SeenMarks.TryRemove(client, out _);
                    _logger.LogWarning(ex, "[Babelfin] Couldn't save when the app {Client} was last seen", client);
                }
            }

            return config.FindAppMode(client)?.Mode ?? config.UnknownAppMode;
        }
    }

    private void AddTrustedEntry(User user, BaseItem item, string? client, int? audio, int? subtitle, int? choiceAudio, int? choiceSubtitle)
    {
        try
        {
            var details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AudioIndex"] = audio?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                ["SubtitleIndex"] = subtitle?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                ["BabelfinAudioIndex"] = choiceAudio?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                ["BabelfinSubtitleIndex"] = choiceSubtitle?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            };
            if (!string.IsNullOrWhiteSpace(client))
            {
                details["Client"] = client;
            }

            var app = string.IsNullOrWhiteSpace(client) ? "the app" : client;
            _activity.Add(new ActivityEntry(_registry.Now, ActivityKinds.ManualTrusted, user.Id, item.Id, "Kept the tracks " + app + " asked for on " + item.Name, details));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Babelfin] Couldn't write an activity entry");
        }
    }

    private void WriteCompatibility(User user, BaseItem item, int? audio, int? subtitle)
    {
        var compatibility = _compatibility;
        var logger = _logger;

        // The background write outlives the request and decides nothing: it never sees the request's device.
        using var suppressed = PlaybackDevice.Suppress();
        _ = Task.Run(async () =>
        {
            try
            {
                await compatibility.WriteAsync(user, item, audio, subtitle, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[Babelfin] Compatibility mode couldn't write the remembered selection for {Item}", item.Name);
            }
        });
    }

}
