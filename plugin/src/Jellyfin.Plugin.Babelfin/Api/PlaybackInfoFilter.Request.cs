using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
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
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Api;

public sealed partial class PlaybackInfoFilter
{
    private static T? Get<T>(IDictionary<string, object?> args, string name)
        => args.TryGetValue(name, out var value) && value is T typed ? typed : default;

    // PlaybackInfoDto lives in Jellyfin.Api, which plugins can't reference, so its properties are read by name.
    private static T? GetDtoValue<T>(object? dto, string property)
    {
        var info = dto?.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance);
        return info?.GetValue(dto) is T typed ? typed : default;
    }

    private static void SetDtoValue(object? dto, string property, object? value)
    {
        var info = dto?.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance);
        if (info is not null && info.CanWrite)
        {
            info.SetValue(dto, value);
        }
    }

    // The profile in the request's body, else the one the app registered with Jellyfin (Jellyfin's own order). Null when there is
    // none or it can't be read: the request is then handled as one without a profile.
    private DeviceProfile? ReadDeviceProfile(ActionExecutingContext context, PlaybackInfoRequest request)
    {
        try
        {
            // The untrimmed claim, as Jellyfin's own lookup uses it.
            return GetDtoValue<DeviceProfile>(request.Dto, DtoDeviceProfileProperty) ?? RegisteredProfile(ClaimsHelper.GetDeviceId(context.HttpContext.User));
        }
        catch (Exception)
        {
            return null;
        }
    }

    // The call into Jellyfin's interface is bound when this method is compiled; kept apart so a member Jellyfin changed throws
    // MissingMethodException at the caller's try instead of failing the method that handles the request.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private DeviceProfile? RegisteredProfile(string? deviceId) => _deviceManager?.GetCapabilities(deviceId)?.DeviceProfile;

    // Jellyfin's own order: the query argument, else the body.
    private static PlaybackLimits ReadLimits(PlaybackInfoRequest request)
        => new(
            (Get<bool?>(request.Args, EnableDirectPlayArgument) ?? GetDtoValue<bool?>(request.Dto, DtoEnableDirectPlayProperty)) == false,
            Get<int?>(request.Args, MaxStreamingBitrateArgument) ?? GetDtoValue<int?>(request.Dto, DtoMaxStreamingBitrateProperty),
            (Get<bool?>(request.Args, EnableDirectStreamArgument) ?? GetDtoValue<bool?>(request.Dto, DtoEnableDirectStreamProperty)) == false
                || (Get<bool?>(request.Args, AllowVideoStreamCopyArgument) ?? GetDtoValue<bool?>(request.Dto, DtoAllowVideoStreamCopyProperty)) == false
                || (Get<bool?>(request.Args, AllowAudioStreamCopyArgument) ?? GetDtoValue<bool?>(request.Dto, DtoAllowAudioStreamCopyProperty)) == false);

    // Who asks for which item, with the indices it names and the play it belongs to as it stood before any slow lookup.
    private PlaybackInfoRequest? ReadRequest(ActionExecutingContext context)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !config.Enabled)
        {
            return null;
        }

        var args = context.ActionArguments;
        if (!args.TryGetValue(ItemIdArgument, out var itemIdValue) || itemIdValue is not Guid itemId || itemId == Guid.Empty)
        {
            return null;
        }

        var principal = context.HttpContext.User;
        var userId = ClaimsHelper.GetUserId(principal);
        if (userId is null)
        {
            return null;
        }

        args.TryGetValue(PlaybackInfoDtoArgument, out var dto);

        // An admin asking on someone else's behalf: Jellyfin answers for that person, so stay out.
        var requestedUser = Get<Guid?>(args, UserIdArgument) ?? GetDtoValue<Guid?>(dto, DtoUserIdProperty);
        if (requestedUser.HasValue && requestedUser.Value != Guid.Empty && requestedUser.Value != userId.Value)
        {
            return null;
        }

        // Snapshot before source/resolver I/O: a request delayed there must not become a
        // newer manual choice merely because it resumes after a progress report.
        var client = ClaimsHelper.GetClient(principal)?.Trim();
        var deviceId = ClaimsHelper.GetDeviceId(principal)?.Trim();
        var session = FindSession(deviceId, client, userId.Value);
        var now = _registry.Now;
        var order = ManualChangeOrder.Next();
        var sessionSnapshot = session is null ? null : _registry.Get(session.Id);
        var pendingSnapshot = string.IsNullOrEmpty(deviceId) ? null : _registry.GetPending(deviceId, client, itemId);
        var entry = session is null ? pendingSnapshot : sessionSnapshot;
        if (entry is not null && entry.UserId != userId.Value) entry = null;

        var user = _userManager.GetUserById(userId.Value);
        if (user is null)
        {
            return null;
        }

        var item = _libraryManager.GetItemById<BaseItem>(itemId, user);
        if (item is null || !TrackChoiceApplier.CanChooseTracks(item))
        {
            return null;
        }

        var mode = AppModeFor(config, client);

        var askedAudio = Get<int?>(args, AudioStreamIndexArgument) ?? GetDtoValue<int?>(dto, DtoAudioStreamIndexProperty);
        var askedSubtitle = Get<int?>(args, SubtitleStreamIndexArgument) ?? GetDtoValue<int?>(dto, DtoSubtitleStreamIndexProperty);
        var mediaSourceId = Get<string>(args, MediaSourceIdArgument);
        if (string.IsNullOrEmpty(mediaSourceId))
        {
            mediaSourceId = GetDtoValue<string>(dto, DtoMediaSourceIdProperty);
        }

        return new PlaybackInfoRequest(
            Config: config,
            Args: args,
            Dto: dto,
            Client: client,
            DeviceId: deviceId,
            Session: session,
            Now: now,
            Order: order,
            SessionSnapshot: sessionSnapshot,
            PendingSnapshot: pendingSnapshot,
            Entry: entry,
            User: user,
            Item: item,
            Mode: mode,
            ObservedAudio: askedAudio,
            ObservedSubtitle: askedSubtitle,
            MediaSourceId: mediaSourceId);
    }

    // The media source the request plays, Babelfin's choice for it, and the indices Babelfin served this person for it.
    private PlaybackInfoChoice? LookUpChoice(PlaybackInfoRequest request, out bool keepDeviceForMultiSource)
    {
        keepDeviceForMultiSource = false;
        var config = request.Config;
        var user = request.User;
        var item = request.Item;
        var askedAudio = request.ObservedAudio;
        var askedSubtitle = request.ObservedSubtitle;
        var mediaSourceId = request.MediaSourceId;

        // This internal lookup changes diagnostic decisions, never the map of actual responses.
        IReadOnlyList<MediaSourceInfo>? sources;
        try
        {
            sources = StaticSources(item, user);
        }
        catch (Exception ex) when (ex is MissingMethodException || ex is MissingMemberException || ex is TypeLoadException)
        {
            // Jellyfin changed the member: no sources, so the request is left unchanged, as for any failed lookup.
            if (Interlocked.Exchange(ref _staticSourcesChangedWarned, 1) == 0)
            {
                _logger.LogWarning(ex, "[Babelfin] Jellyfin changed IMediaSourceManager.GetStaticMediaSources; PlaybackInfo requests are left unchanged until Babelfin is updated");
            }

            return null;
        }

        if (sources is null || sources.Count == 0)
        {
            return null;
        }

        var setSourceId = false;
        if (string.IsNullOrEmpty(mediaSourceId) && sources.Count == 1)
        {
            mediaSourceId = sources[0].Id;
            setSourceId = true;
        }

        var source = string.IsNullOrEmpty(mediaSourceId)
            ? null
            : sources.FirstOrDefault(s => string.Equals(s.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase));
        if (source is null)
        {
            if (string.IsNullOrEmpty(mediaSourceId) && sources.Count > 1)
            {
                keepDeviceForMultiSource = config.DryRun || request.Session is not null || !string.IsNullOrEmpty(request.DeviceId);
            }

            _logger.LogDebug("[Babelfin] PlaybackInfo for {Item}: no single media source to choose for; request left unchanged", item.Name);
            return null;
        }

        // The decision made for this very source object: another app's request may have recorded one under the same key since.
        var decision = (_stats.DecisionFor(source) ?? _stats.GetDecision(user.Id, item.Id, source.Id))?.Decision;
        if (decision is null)
        {
            // Babelfin had nothing to say for this person or item: Jellyfin's behaviour stands.
            return null;
        }

        // A track left to the video (Babelfin set nothing for it) belongs to the app and Jellyfin: it is never compared, replaced,
        // expected after start, remembered as a manual change or written in compatibility mode.
        var audioLeft = decision.AudioIndex is null;
        var subtitleLeft = decision.SubtitleIndex is null;
        // Subtitles left only because nothing but tracks without a language could fit: still never compared, replaced, corrected or
        // written in compatibility mode, but Jellyfin's own default (or off) is the play's choice, so a change during play is remembered.
        var subtitleUnlabelled = subtitleLeft && decision.SubtitleLeftUnlabelled;
        if (audioLeft)
        {
            askedAudio = null;
        }

        if (subtitleLeft)
        {
            askedSubtitle = null;
        }

        // Babelfin's choice: what the wrapper wrote into the source (in a dry run, the planned decision).
        int? choiceAudio = audioLeft ? null : config.DryRun ? decision.AudioIndex ?? source.DefaultAudioStreamIndex : source.DefaultAudioStreamIndex;
        int? choiceSubtitle = subtitleUnlabelled
            ? (config.DryRun ? decision.JellyfinSubtitleIndex ?? source.DefaultSubtitleStreamIndex : source.DefaultSubtitleStreamIndex) ?? -1
            : subtitleLeft ? null : config.DryRun ? decision.SubtitleIndex ?? source.DefaultSubtitleStreamIndex : source.DefaultSubtitleStreamIndex;

        // The choice without the app's limits (the one item pages show); the same as the choice when the app's limits changed nothing.
        // Which tracks are left to the video is the same in both.
        int? baseAudio = audioLeft ? null : decision.DeviceChanged ? decision.BaseAudioIndex : choiceAudio;
        int? baseSubtitle = subtitleLeft ? choiceSubtitle : decision.DeviceChanged ? decision.BaseSubtitleIndex : choiceSubtitle;

        var windowStart = request.Now.AddMinutes(-Math.Max(0, config.ServedWindowMinutes));
        var rawServed = _stats.GetServed(user.Id, item.Id, source.Id, request.DeviceId, request.Client);
        if (rawServed is not null && rawServed.At < windowStart)
        {
            rawServed = null;
        }

        var pickerServed = PickerServe(rawServed, request.Now, windowStart);
        int? layoutFingerprint = source.MediaStreams is { Count: > 0 } ? PlayStreams.FingerprintOf(source) : null;
        // A picker served from a different stream layout is never valid evidence for a pre-play manual choice on the current layout.
        var served = pickerServed is not null
            && (!pickerServed.LayoutFingerprint.HasValue || !layoutFingerprint.HasValue || pickerServed.LayoutFingerprint == layoutFingerprint)
            ? pickerServed
            : null;

        int? servedAudio = null, servedSubtitle = null;
        if (served is not null)
        {
            var applied = served.Outcome == DecisionOutcome.Applied && served.Decision is not null;
            servedAudio = applied ? served.Decision!.AudioIndex ?? served.JellyfinAudioIndex : served.JellyfinAudioIndex;
            servedSubtitle = applied ? served.Decision!.SubtitleIndex ?? served.JellyfinSubtitleIndex : served.JellyfinSubtitleIndex;
        }

        return new PlaybackInfoChoice(
            Source: source,
            MediaSourceId: mediaSourceId,
            SetSourceId: setSourceId,
            AudioLeft: audioLeft,
            SubtitleLeft: subtitleLeft,
            SubtitleUnlabelled: subtitleUnlabelled,
            AskedAudio: askedAudio,
            AskedSubtitle: askedSubtitle,
            ChoiceAudio: choiceAudio,
            ChoiceSubtitle: choiceSubtitle,
            Served: served,
            ServedAudio: servedAudio,
            ServedSubtitle: servedSubtitle,
            BaseAudio: baseAudio,
            BaseSubtitle: baseSubtitle,
            RawServed: rawServed,
            PickerServed: pickerServed,
            LayoutFingerprint: layoutFingerprint,
            WindowStart: windowStart);
    }

    // The facts of the decision table and its outcome. A repeat's command echoes and audio-driven subtitle resets are left out
    // of the compared indices (checked on a private copy of the snapshot, so neither the snapshot nor the registry's entry changes).
    private static PlaybackInfoAssessment Assess(PlaybackInfoRequest request, PlaybackInfoChoice choice)
    {
        var config = request.Config;
        var entry = request.Entry;
        var item = request.Item;
        var now = request.Now;
        var askedAudio = choice.AskedAudio;
        var askedSubtitle = choice.AskedSubtitle;

        var sameSource = entry?.MediaSourceId is null || string.Equals(entry.MediaSourceId, choice.Source.Id, StringComparison.OrdinalIgnoreCase);
        var repeat = sameSource && IsRepeat(entry, item.Id, request.Mode, now);
        if (repeat)
        {
            // Exclude command echoes and audio-driven subtitle resets from memory comparisons,
            // while leaving the app's actual request untouched. A different stream can still be manual.
            var probe = entry!.Clone();
            probe.ObserveAudio(request.ObservedAudio, now);
            if (probe.IsAudioCommandEcho(askedAudio, now)) askedAudio = null;
            if (probe.IsSubtitleCommandEcho(askedSubtitle, now) || probe.IsSubtitleReset(askedSubtitle, now)) askedSubtitle = null;
        }

        // Moving to the next item: the previous one stopped within the window, or the session is still playing another item
        // (jellyfin-web asks for the next item's playback info before its "stopped" report for the previous one arrives).
        var switching = IsActivePlay(entry, now) && entry!.ItemId is { } playingItem && playingItem != Guid.Empty && playingItem != item.Id;
        var autoplay = switching
            || (entry?.LastStoppedItemId is { } stoppedItem && stoppedItem != item.Id
                && entry.LastStoppedAt is { } stoppedAt && stoppedAt >= now.AddSeconds(-Math.Max(0, config.AutoplayWindowSeconds)));

        // A stream naming the track for this app that an earlier PlaybackInfo of this same play (not yet playing) received and
        // registered: the app repeats what it was given, never a pick in its picker (the picker shows the choice without the app's limits).
        // It is judged by what the play was given (its expected track, registered as the choice for the app), not only by this request's
        // own verdict: a retry without direct play, after the app failed to play that track, has the choice without the app's limits as
        // its own choice.
        // A play prepared while the session moved on from another item waits apart from the session until its start report, so a retry
        // that comes after the previous item's stop but before that report finds it there. It is read only during that move: a
        // preparation left behind by an autoplay that never started is not read later.
        var prepared = IsPrepared(entry, item.Id, choice.Source.Id) ? entry
            : autoplay && request.PendingSnapshot is { } pendingPlay && pendingPlay.UserId == request.User.Id
                && IsPrepared(pendingPlay, item.Id, choice.Source.Id) ? pendingPlay : null;
        var echoAudio = prepared is not null && askedAudio.HasValue && askedAudio == prepared.ExpectedAudio
            && prepared.ExpectedAudio == prepared.ChoiceAudio
            && ((choice.BaseAudio != choice.ChoiceAudio && askedAudio == choice.ChoiceAudio) || prepared.ExpectedAudioForApp);
        var echoSubtitle = prepared is not null && askedSubtitle.HasValue && prepared.ExpectedSubtitle.HasValue
            && TrackIndices.Sub(askedSubtitle) == TrackIndices.Sub(prepared.ExpectedSubtitle)
            && TrackIndices.Sub(prepared.ExpectedSubtitle) == TrackIndices.Sub(prepared.ChoiceSubtitle)
            && ((TrackIndices.Sub(choice.BaseSubtitle) != TrackIndices.Sub(choice.ChoiceSubtitle)
                    && TrackIndices.Sub(askedSubtitle) == TrackIndices.Sub(choice.ChoiceSubtitle))
                || prepared.ExpectedSubtitleForApp);

        var hasExplicit = askedAudio.HasValue || askedSubtitle.HasValue;
        // Pre-play requests carrying indices from an older stream layout (for example, an item page that kept pre-download
        // dropdown values after an external subtitle was added and shifted stream indices) are stale, never a manual pick.
        var staleIndices = !repeat && hasExplicit
            && (HasInvalidRequestedStream(choice.Source, choice.ChoiceAudio, choice.ChoiceSubtitle, request.ObservedAudio, request.ObservedSubtitle)
                || IsStaleFromServed(choice.RawServed, choice.PickerServed, choice.LayoutFingerprint, choice.WindowStart, request.ObservedAudio, request.ObservedSubtitle));
        if (staleIndices)
        {
            echoAudio = false;
            echoSubtitle = false;
        }

        // A stream naming either of Babelfin's own choices (for this app, or without its limits) is Babelfin's, and so is an echo.
        // Stale indices from an older stream layout never name this layout's device-free picker track, so compare directly against the choice.
        var differsFromChoice = staleIndices
            ? Differs(askedAudio, askedSubtitle, choice.ChoiceAudio, choice.ChoiceSubtitle)
            : DiffersFromOwn(echoAudio ? null : askedAudio, echoSubtitle ? null : askedSubtitle,
                choice.ChoiceAudio, choice.ChoiceSubtitle, choice.BaseAudio, choice.BaseSubtitle);
        var facts = new PlaybackInfoFacts(
            hasExplicit,
            repeat,
            repeat && entry!.HasExpected && Differs(askedAudio, askedSubtitle, entry.ExpectedAudio, entry.ExpectedSubtitle),
            choice.Served is not null && Differs(echoAudio ? null : askedAudio, echoSubtitle ? null : askedSubtitle, choice.ServedAudio, choice.ServedSubtitle),
            differsFromChoice,
            request.Mode,
            autoplay,
            config.RemembersPrePlayChoices(request.Client),
            IsFreshPrePlayChoice(choice.Served, entry, autoplay, now, switching),
            staleIndices);
        var outcome = Decide(facts);

        return new PlaybackInfoAssessment(
            AskedAudio: askedAudio,
            AskedSubtitle: askedSubtitle,
            Repeat: repeat,
            Switching: switching,
            HasExplicit: hasExplicit,
            DiffersFromChoice: differsFromChoice,
            Outcome: outcome,
            EchoAudio: echoAudio,
            EchoSubtitle: echoSubtitle,
            StaleIndices: staleIndices);
    }

    private static bool HasInvalidRequestedStream(MediaSourceInfo source, int? choiceAudio, int? choiceSubtitle, int? observedAudio, int? observedSubtitle)
    {
        var streams = source.MediaStreams;
        if (streams is null || streams.Count == 0)
        {
            return false;
        }

        if (observedAudio is { } audio
            && (choiceAudio is { } ca ? HasStream(streams, ca, MediaStreamType.Audio) : HasAnyStream(streams, MediaStreamType.Audio))
            && !HasStream(streams, audio, MediaStreamType.Audio))
        {
            return true;
        }

        if (observedSubtitle is { } subtitle && subtitle >= 0
            && (choiceSubtitle is { } cs
                ? (cs < 0 || HasStream(streams, cs, MediaStreamType.Subtitle))
                : (HasAnyStream(streams, MediaStreamType.Subtitle) || HasStreamIndex(streams, subtitle)))
            && !HasStream(streams, subtitle, MediaStreamType.Subtitle))
        {
            return true;
        }

        return false;
    }

    private static bool IsStaleFromServed(
        DecisionRecord? rawServed,
        DecisionRecord? pickerServed,
        int? currentLayout,
        DateTime windowStart,
        int? observedAudio,
        int? observedSubtitle)
    {
        if (!currentLayout.HasValue || (!observedAudio.HasValue && !observedSubtitle.HasValue))
        {
            return false;
        }

        // The device has never been served the current layout within the served window: the latest serve is still an older layout.
        if (rawServed is { LayoutFingerprint: { } rawLayout }
            && rawServed.At >= windowStart
            && rawLayout != currentLayout.Value)
        {
            return true;
        }

        // The current layout was only just pre-fetched while the picker serve before it was an older layout: stale when the request
        // echoes that older layout's served defaults. After a full reload on the current layout, pickerServed has currentLayout and
        // intentional post-reload picks (including Subtitles Off or returning to an earlier subtitle) are not treated as stale.
        return pickerServed is { LayoutFingerprint: { } pickerLayout }
            && pickerLayout != currentLayout.Value
            && !TrackIndices.Differs(observedAudio, observedSubtitle, pickerServed.JellyfinAudioIndex, pickerServed.JellyfinSubtitleIndex);
    }

    private static bool HasStream(IReadOnlyList<MediaStream> streams, int index, MediaStreamType type)
    {
        for (var i = 0; i < streams.Count; i++)
        {
            if (streams[i] is { } stream && stream.Index == index && stream.Type == type)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasAnyStream(IReadOnlyList<MediaStream> streams, MediaStreamType type)
    {
        for (var i = 0; i < streams.Count; i++)
        {
            if (streams[i] is { } stream && stream.Type == type)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasStreamIndex(IReadOnlyList<MediaStream> streams, int index)
    {
        for (var i = 0; i < streams.Count; i++)
        {
            if (streams[i] is { } stream && stream.Index == index)
            {
                return true;
            }
        }

        return false;
    }

}
