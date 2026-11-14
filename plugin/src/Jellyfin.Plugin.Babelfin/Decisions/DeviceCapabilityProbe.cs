using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Plugin.Babelfin.Decisions;

/// <summary>The probe's verdicts for one source. A null set means neutral (the app's limits cannot change that choice here).</summary>
/// <param name="PlayableAudio">Indices of the audio streams the app can direct-play, or null when neutral.</param>
/// <param name="ShowableSubtitles">Indices of the subtitle streams the app can show without burning them in, or null when neutral.</param>
/// <param name="BurnInSubtitles">Indices of the subtitle streams that would force a burn-in under direct play (computed even when the
/// showable set is neutral; empty when unknown).</param>
/// <param name="Failures">Exceptions caught while computing one half; that half is then neutral.</param>
internal sealed record DeviceProbe(IReadOnlySet<int>? PlayableAudio, IReadOnlySet<int>? ShowableSubtitles, IReadOnlySet<int> BurnInSubtitles,
    IReadOnlyList<Exception> Failures)
{
    /// <summary>Builds the engine input, or null when both halves are neutral. The closures capture only the precomputed sets.</summary>
    /// <returns>The capabilities, or null.</returns>
    internal DeviceCapabilities? ToCapabilities()
    {
        // Locals, not the record: the engine may run the same capabilities again for a deferred trace, and must get the same answers.
        var playable = PlayableAudio;
        var showable = ShowableSubtitles;
        if (playable is null && showable is null)
        {
            return null;
        }

        Func<Track, bool>? canPlay = playable is null ? null : track => playable.Contains(track.Index);
        Func<Track, bool>? canShow = showable is null ? null : track => showable.Contains(track.Index);
        return new DeviceCapabilities(CanDirectPlayAudio: canPlay, CanShowSubtitle: canShow);
    }

    /// <summary>The same verdicts with the audio half neutral.</summary>
    /// <returns>A copy without the audio verdicts.</returns>
    internal DeviceProbe WithoutAudio() => this with { PlayableAudio = null };
}

/// <summary>
/// Works out, from the app's device profile, which audio tracks of a source the app can play without converting and which subtitle
/// tracks it can show without burning them in.
/// </summary>
internal static class DeviceCapabilityProbe
{
    /// <summary>What is off when Jellyfin's device-profile members are missing.</summary>
    internal const string Feature = "preferring tracks the app can play without converting";

    /// <summary>What is reduced when the request's bitrate or direct-play fields are missing.</summary>
    internal const string LimitsFeature = "the bitrate and direct-play checks of preferring tracks the app can play without converting";

    /// <summary>null when profile or source is null; otherwise each half computed in its own try block (a failure is recorded, the half neutral).</summary>
    /// <param name="profile">The app's device profile.</param>
    /// <param name="source">The media source.</param>
    /// <param name="limits">The request's limits.</param>
    /// <returns>The verdicts, or null.</returns>
    internal static DeviceProbe? Probe(DeviceProfile? profile, MediaSourceInfo? source, PlaybackLimits limits) => null;

    /// <summary>Whether this app could direct-play this source for this request at all, whichever audio track is chosen; false (neutral)
    /// when anything about the source, the app or the request rules direct play out.</summary>
    /// <param name="profile">The app's device profile.</param>
    /// <param name="source">The media source.</param>
    /// <param name="limits">The request's limits.</param>
    /// <returns>True when the source can be direct-played; false is neutral.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool SourceCanDirectPlay(DeviceProfile profile, MediaSourceInfo source, PlaybackLimits limits) => false;

    /// <summary>The audio streams the app can direct-play with that stream pinned.</summary>
    /// <param name="profile">The app's device profile.</param>
    /// <param name="source">The media source.</param>
    /// <param name="limits">The request's limits.</param>
    /// <returns>The playable audio indices, or null when neutral.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static HashSet<int>? PlayableAudio(DeviceProfile profile, MediaSourceInfo source, PlaybackLimits limits) => null;

    /// <summary>The subtitle streams the app can show without burning them in, and those that would force a burn-in.</summary>
    /// <param name="profile">The app's device profile.</param>
    /// <param name="source">The media source.</param>
    /// <returns>The showable indices (null when neutral) and the burn-in indices.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static (HashSet<int>? Showable, HashSet<int> BurnIn) Subtitles(DeviceProfile profile, MediaSourceInfo source) => (null, new HashSet<int>());
}
