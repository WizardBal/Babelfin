using System;
using System.Collections.Generic;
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

namespace Jellyfin.Plugin.Babelfin.Api;

/// <summary>What Babelfin does with the indices of one PlaybackInfo request.</summary>
public enum PlaybackInfoOutcome
{
    /// <summary>Keep the request as it is (no indices, Babelfin's own indices, or the app's choice trusted).</summary>
    Trust,

    /// <summary>Replace the indices (and, for a single source, the media source id) with Babelfin's choice.</summary>
    Replace,

    /// <summary>Keep the request: it is a manual choice, which is remembered (a change during play once it has settled).</summary>
    Manual,
}

/// <summary>The facts the PlaybackInfo decision table reads.</summary>
/// <param name="HasExplicitIndices">The request carries an audio or a subtitle index.</param>
/// <param name="RepeatDuringPlay">The same session is playing the same item; replace-unless-manual also preserves long pauses.</param>
/// <param name="DiffersFromExpected">The indices differ from the play's expected tracks (only meaningful for a repeat).</param>
/// <param name="DiffersFromServed">Babelfin served this person indices for the item within the served window, and the request's differ.</param>
/// <param name="DiffersFromChoice">The request's indices differ from Babelfin's current choice.</param>
/// <param name="Mode">The app's mode.</param>
/// <param name="AutoplayWindowHit">The same session's previous (other) item stopped within the autoplay window.</param>
/// <param name="RememberPrePlayChoices">Whether this app's differing pre-play picks may be remembered.</param>
/// <param name="FreshServedChoice">A served picker newer than the last stop and at least <see cref="PlaybackInfoFilter.PickerUseTime"/> before the request, with no other item still playing, or a request outside autoplay.</param>
/// <param name="StaleIndices">The request's indices are stale for the current media source (an invalid stream index, a picker from an older stream layout, or indices matching an earlier stream layout's served defaults).</param>
public readonly record struct PlaybackInfoFacts(
    bool HasExplicitIndices,
    bool RepeatDuringPlay,
    bool DiffersFromExpected,
    bool DiffersFromServed,
    bool DiffersFromChoice,
    AppModeKind Mode,
    bool AutoplayWindowHit,
    bool RememberPrePlayChoices = true,
    bool FreshServedChoice = false,
    bool StaleIndices = false);

public sealed partial class PlaybackInfoFilter
{
    private sealed class DiscoverySave
    {
        public DateTime At { get; set; }
    }

    // A PlaybackInfo request as read (ReadRequest), before any slow lookup. ObservedAudio and ObservedSubtitle are the indices
    // the app asked for, exactly as asked; Entry is the snapshot of the play the request belongs to, when it is this person's.
    private sealed record PlaybackInfoRequest(
        PluginConfiguration Config,
        IDictionary<string, object?> Args,
        object? Dto,
        string? Client,
        string? DeviceId,
        SessionInfo? Session,
        DateTime Now,
        ManualChangeOrder Order,
        PlayRecord? SessionSnapshot,
        PlayRecord? PendingSnapshot,
        PlayRecord? Entry,
        User User,
        BaseItem Item,
        AppModeKind Mode,
        int? ObservedAudio,
        int? ObservedSubtitle,
        string? MediaSourceId);

    // The media source, Babelfin's choice and what it served (LookUpChoice). AskedAudio and AskedSubtitle are the request's
    // indices without the streams left to the video; MediaSourceId is the request's, or the only source's when SetSourceId.
    // SubtitleUnlabelled: the subtitles are left to the video only because nothing but unlabelled tracks could fit (SubtitleLeft is
    // set too); ChoiceSubtitle is then Jellyfin's own default. PickerServed is the raw PickerServe result; Served is PickerServed
    // only when its stream layout matches the current source (so a cross-layout picker is never treated as manual-pick evidence).
    // ChoiceAudio and ChoiceSubtitle are the choice for this app; BaseAudio and BaseSubtitle the choice without its limits, equal
    // to the choice when the app's limits changed nothing.
    private sealed record PlaybackInfoChoice(
        MediaSourceInfo Source,
        string? MediaSourceId,
        bool SetSourceId,
        bool AudioLeft,
        bool SubtitleLeft,
        bool SubtitleUnlabelled,
        int? AskedAudio,
        int? AskedSubtitle,
        int? ChoiceAudio,
        int? ChoiceSubtitle,
        DecisionRecord? Served,
        int? ServedAudio,
        int? ServedSubtitle,
        int? BaseAudio,
        int? BaseSubtitle,
        DecisionRecord? RawServed,
        DecisionRecord? PickerServed,
        int? LayoutFingerprint,
        DateTime WindowStart);

    // The decision (Assess): the indices compared (a repeat's command echoes and subtitle resets left out) and the outcome.
    // EchoAudio and EchoSubtitle: the request repeats the track for this app that an earlier PlaybackInfo of the same play, not
    // yet playing, already received (never a pick in the app's picker, which shows the choice without the app's limits).
    // StaleIndices: the request's indices belong to an older stream layout (for example, before an external subtitle was added).
    private sealed record PlaybackInfoAssessment(
        int? AskedAudio,
        int? AskedSubtitle,
        bool Repeat,
        bool Switching,
        bool HasExplicit,
        bool DiffersFromChoice,
        PlaybackInfoOutcome Outcome,
        bool EchoAudio,
        bool EchoSubtitle,
        bool StaleIndices);

    // The device scope one request may keep for its action: opened before the lookup, narrowed to the resolved source, and kept
    // only when the play is registered under a session or device id (Keep); otherwise disposed before the action runs.
    private sealed class DeviceScopeHolder
    {
        internal DeviceProfile? Profile;
        internal PlaybackLimits Limits = PlaybackLimits.None;
        internal PlaybackDevice.Scope? Scope;
        internal bool Keep;
    }

    // What one request registers on its play (Register): its identity and snapshots, the outcome, and each stream's tracks.
    // ExpectedAudioForApp and ExpectedSubtitleForApp: the expected track is the choice for this app, which its limits changed.
    private sealed record PlaybackInfoRegistration(
        SessionInfo? Session,
        string? DeviceId,
        string? Client,
        User User,
        BaseItem Item,
        MediaSourceInfo Source,
        PlayRecord? SessionSnapshot,
        PlayRecord? PendingSnapshot,
        bool Repeat,
        bool Switching,
        PlaybackInfoOutcome Outcome,
        bool Trusted,
        bool ManualAudio,
        bool ManualSubtitle,
        int? ExpectedAudio,
        int? ExpectedSubtitle,
        int? PreviousAudio,
        int? PreviousSubtitle,
        int? ChoiceAudio,
        int? ChoiceSubtitle,
        bool ExpectedAudioForApp,
        bool ExpectedSubtitleForApp,
        bool SubtitleNoCorrection,
        int? ObservedAudio,
        int? ObservedSubtitle,
        DateTime Now,
        ManualChangeOrder Order);

    /// <summary>
    /// No indices are trusted. In-play repeats compare with expected indices. An opted-in app's fresh pre-play choice is
    /// remembered before autoplay replacement. Otherwise indices that differ from Babelfin's choice are replaced in
    /// replace-unless-manual mode and, inside the autoplay window, in replace-on-autoplay mode; all others are trusted.
    /// </summary>
    /// <param name="facts">The facts.</param>
    /// <returns>The outcome.</returns>
    public static PlaybackInfoOutcome Decide(PlaybackInfoFacts facts)
    {
        if (!facts.HasExplicitIndices)
        {
            return PlaybackInfoOutcome.Trust;
        }

        if (facts.RepeatDuringPlay)
        {
            return facts.DiffersFromExpected ? PlaybackInfoOutcome.Manual : PlaybackInfoOutcome.Trust;
        }

        if (facts.StaleIndices)
        {
            return facts.DiffersFromChoice && facts.Mode != AppModeKind.Trust
                ? PlaybackInfoOutcome.Replace
                : PlaybackInfoOutcome.Trust;
        }

        if (facts.RememberPrePlayChoices && facts.DiffersFromServed
            && (facts.FreshServedChoice || (!facts.AutoplayWindowHit && facts.DiffersFromChoice)))
        {
            return PlaybackInfoOutcome.Manual;
        }

        if (!facts.DiffersFromChoice)
        {
            return PlaybackInfoOutcome.Trust;
        }

        return facts.Mode == AppModeKind.ReplaceUnlessManual || (facts.Mode == AppModeKind.ReplaceOnAutoplay && facts.AutoplayWindowHit)
            ? PlaybackInfoOutcome.Replace
            : PlaybackInfoOutcome.Trust;
    }

    /// <summary>Whether requested indices differ from a reference choice; only the indices present in the request are compared (a subtitle below 0 is "off").</summary>
    /// <param name="audio">The requested audio index, or null.</param>
    /// <param name="subtitle">The requested subtitle index, or null.</param>
    /// <param name="refAudio">The reference audio index.</param>
    /// <param name="refSubtitle">The reference subtitle index.</param>
    /// <returns>True when they differ.</returns>
    public static bool Differs(int? audio, int? subtitle, int? refAudio, int? refSubtitle)
        => TrackIndices.Differs(audio, subtitle, refAudio, refSubtitle);

    /// <summary>Whether requested indices differ from both of Babelfin's own choices: the one for the app and the one without its limits.
    /// Only the indices present in the request are compared (a subtitle below 0 is "off"); with both choices equal this is
    /// <see cref="Differs"/>.</summary>
    /// <param name="audio">The requested audio index, or null.</param>
    /// <param name="subtitle">The requested subtitle index, or null.</param>
    /// <param name="choiceAudio">The audio index chosen for the app.</param>
    /// <param name="choiceSubtitle">The subtitle index chosen for the app.</param>
    /// <param name="baseAudio">The audio index chosen without the app's limits.</param>
    /// <param name="baseSubtitle">The subtitle index chosen without the app's limits.</param>
    /// <returns>True when a requested stream is neither choice.</returns>
    internal static bool DiffersFromOwn(int? audio, int? subtitle, int? choiceAudio, int? choiceSubtitle, int? baseAudio, int? baseSubtitle)
        => (audio.HasValue && audio != choiceAudio && audio != baseAudio)
            || (subtitle.HasValue && TrackIndices.Sub(subtitle) != TrackIndices.Sub(choiceSubtitle) && TrackIndices.Sub(subtitle) != TrackIndices.Sub(baseSubtitle));

}
