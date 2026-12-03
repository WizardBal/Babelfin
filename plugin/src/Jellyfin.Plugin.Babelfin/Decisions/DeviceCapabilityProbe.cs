using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;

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
/// <remarks>
/// The verdicts follow Jellyfin's own StreamBuilder for a PlaybackInfo request: an audio track counts as playable only when Jellyfin
/// would direct-play the file with that track pinned, and a subtitle as showable only when Jellyfin would hand it to the app as a
/// separate or embedded track instead of burning it into the picture. A half is neutral whenever the app's limits cannot change the
/// choice there, which includes every case where something other than the audio track (the container, the video, the request)
/// already rules direct play out. Three things are not evaluated here: the server's bitrate limit for remote clients, a user's policy
/// to always convert remote sources, and the subtitle index the request itself names (the burn-in check uses the
/// subtitle Babelfin chooses). Any of them can only mean that a track counted as playable is converted after all; none of them makes
/// a track the app can play count as one it cannot.
/// </remarks>
internal static class DeviceCapabilityProbe
{
    /// <summary>What is off when Jellyfin's device-profile members are missing.</summary>
    internal const string Feature = "preferring tracks the app can play without converting";

    /// <summary>What is reduced when the request's bitrate or direct-play fields are missing.</summary>
    internal const string LimitsFeature = "the bitrate and direct-play checks of preferring tracks the app can play without converting";

    // Jellyfin assumes this bitrate for a file whose bitrate is unknown when it checks the request's limit.
    private const int UnknownBitrate = 40_000_000;

    /// <summary>null when profile or source is null; otherwise each half computed in its own try block (a failure is recorded, the half neutral).</summary>
    /// <param name="profile">The app's device profile.</param>
    /// <param name="source">The media source.</param>
    /// <param name="limits">The request's limits.</param>
    /// <returns>The verdicts, or null.</returns>
    internal static DeviceProbe? Probe(DeviceProfile? profile, MediaSourceInfo? source, PlaybackLimits limits)
    {
        if (profile is null || source is null)
        {
            return null;
        }

        limits ??= PlaybackLimits.None;
        var failures = new List<Exception>();

        // Separate try blocks: a Jellyfin member that one half needs and a later Jellyfin no longer has costs only that half.
        HashSet<int>? audio;
        try
        {
            audio = PlayableAudio(profile, source, limits);
        }
        catch (Exception ex)
        {
            failures.Add(ex);
            audio = null;
        }

        HashSet<int>? showable;
        HashSet<int> burnIn;
        try
        {
            (showable, burnIn) = Subtitles(profile, source, limits);
        }
        catch (Exception ex)
        {
            failures.Add(ex);
            (showable, burnIn) = (null, new HashSet<int>());
        }

        return new DeviceProbe(audio, showable, burnIn, failures);
    }

    /// <summary>Whether this app could direct-play this source for this request at all, whichever audio track is chosen; false (neutral)
    /// when anything about the source, the app or the request rules direct play out.</summary>
    /// <param name="profile">The app's device profile.</param>
    /// <param name="source">The media source.</param>
    /// <param name="limits">The request's limits.</param>
    /// <returns>True when the source can be direct-played; false is neutral.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool SourceCanDirectPlay(DeviceProfile profile, MediaSourceInfo source, PlaybackLimits limits)
    {
        if (!source.SupportsDirectPlay || limits.DirectPlayDisabled || !PassesSourceAndBitrateChecks(profile, source, limits, out var video))
        {
            return false;
        }

        if (!VideoCodecPasses(profile, source, video))
        {
            return false;
        }

        return VideoDirectPlayProfiles(profile, source, video).Count > 0;
    }

    /// <summary>Whether this app could direct-stream (remux with video copy) this source when direct play is unavailable.</summary>
    /// <param name="profile">The app's device profile.</param>
    /// <param name="source">The media source.</param>
    /// <param name="limits">The request's limits.</param>
    /// <returns>True when the source can copy the video stream via a streaming transcoding profile.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool SourceCanDirectStream(DeviceProfile profile, MediaSourceInfo source, PlaybackLimits limits)
    {
        if (!source.SupportsDirectStream || !source.SupportsTranscoding || limits.DirectStreamDisabled
            || !PassesSourceAndBitrateChecks(profile, source, limits, out var video))
        {
            return false;
        }

        if (!VideoCodecPasses(profile, source, video))
        {
            return false;
        }

        return VideoDirectStreamProfiles(profile, video).Count > 0;
    }

    private static bool PassesSourceAndBitrateChecks(DeviceProfile profile, MediaSourceInfo source, PlaybackLimits limits, out MediaStream video)
    {
        video = null!;
        // A stream list that is missing or has a gap is not one Jellyfin could build a stream from either.
        if (string.IsNullOrEmpty(source.Container) || source.MediaStreams is not { } streams || streams.Any(s => s is null))
        {
            return false;
        }

        if (source.VideoStream is not { } foundVideo)
        {
            return false;
        }

        video = foundVideo;
        // Jellyfin remuxes or converts disc folders, and never hands a manifest to an app as a file.
        if (source.VideoType is VideoType.Dvd or VideoType.BluRay || IsManifest(source.Container))
        {
            return false;
        }

        // The request's limit, else the profile's, as Jellyfin passes it on; a remote file is never held to it.
        var max = limits.MaxStreamingBitrate ?? profile.MaxStreamingBitrate;
        return !(max > 0 && !source.IsRemote && (source.Bitrate ?? UnknownBitrate) > max);
    }

    private static bool VideoCodecPasses(DeviceProfile profile, MediaSourceInfo source, MediaStream video)
    {
        var containerFails = (profile.ContainerProfiles ?? Array.Empty<ContainerProfile>())
            .Any(p => p is not null
                && p.Type == DlnaProfileType.Video
                && p.ContainsContainer(source.Container)
                && (p.Conditions ?? Array.Empty<ProfileCondition>()).Any(c => Fails(c, source, video)));
        if (containerFails)
        {
            return false;
        }

        // A codec profile counts only when the source meets all of its apply conditions, as in Jellyfin.
        return !(profile.CodecProfiles ?? Array.Empty<CodecProfile>())
            .Any(p => p is not null
                && p.Type == CodecType.Video
                && p.ContainsAnyCodec(video.Codec, source.Container)
                && (p.ApplyConditions ?? Array.Empty<ProfileCondition>()).All(c => c is null || Satisfied(c, source, video))
                && (p.Conditions ?? Array.Empty<ProfileCondition>()).Any(c => Fails(c, source, video)));
    }

    /// <summary>The audio streams the app can direct-play or direct-stream (remux audio-copy) with that stream pinned.</summary>
    /// <param name="profile">The app's device profile.</param>
    /// <param name="source">The media source.</param>
    /// <param name="limits">The request's limits.</param>
    /// <returns>The playable audio indices, or null when neutral.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static HashSet<int>? PlayableAudio(DeviceProfile profile, MediaSourceInfo source, PlaybackLimits limits)
    {
        try
        {
            var directContainerMode = CanUseSourceContainer(profile, source, limits);
            var remuxMode = !directContainerMode && SourceCanDirectStream(profile, source, limits);
            if (!directContainerMode && !remuxMode)
            {
                return null;
            }

            var audio = source.MediaStreams.Where(s => s.Type == MediaStreamType.Audio).ToList();
            var tracks = audio.Select(a => a.Index).Distinct().Count();
            if (tracks < 2)
            {
                return null;
            }

            var directPlay = directContainerMode ? VideoDirectPlayProfiles(profile, source, source.VideoStream!) : null;
            var directStream = remuxMode ? VideoDirectStreamProfiles(profile, source.VideoStream!) : null;
            var codecProfiles = (profile.CodecProfiles ?? Array.Empty<CodecProfile>()).Where(p => p is not null && p.Type == CodecType.VideoAudio).ToList();
            var playable = new HashSet<int>();
            foreach (var a in audio)
            {
                // The track is pinned (Babelfin writes it with the User flag), so Jellyfin judges this one track and no other.
                var secondary = source.IsSecondaryAudio(a) ?? false;
                bool Met(ProfileCondition? c) => c is null
                    || ConditionProcessor.IsVideoAudioConditionSatisfied(c, a.Channels, a.BitRate, a.SampleRate, a.BitDepth, a.Profile, secondary);

                // Conditions first, for every track, as Jellyfin checks them before it looks at the codecs.
                var conditionsMet = codecProfiles
                    .Where(p => p.ContainsAnyCodec(a.Codec, source.Container) && (p.ApplyConditions ?? Array.Empty<ProfileCondition>()).All(Met))
                    .All(p => (p.Conditions ?? Array.Empty<ProfileCondition>()).All(Met));
                var codecSupported = directContainerMode
                    ? directPlay!.Any(p => p.SupportsAudioCodec(a.Codec))
                    : directStream!.Any(p => SupportsCodec(p.AudioCodec, a.Codec));
                if (conditionsMet && !a.IsExternal && codecSupported)
                {
                    playable.Add(a.Index);
                }
            }

            return playable.Count == 0 || playable.Count == tracks ? null : playable;
        }
        catch (ArgumentException ex) when (ex.GetType() == typeof(ArgumentException))
        {
            // A condition Jellyfin's ConditionProcessor rejects (a property that is not an audio one, or a value it cannot read):
            // Jellyfin itself fails on such a profile, so it says nothing about which track the app can play.
            return null;
        }
    }

    /// <summary>The subtitle streams the app can show without burning them in, and those that would force a burn-in.</summary>
    /// <param name="profile">The app's device profile.</param>
    /// <param name="source">The media source.</param>
    /// <returns>The showable indices (null when neutral) and the burn-in indices.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static (HashSet<int>? Showable, HashSet<int> BurnIn) Subtitles(DeviceProfile profile, MediaSourceInfo source)
        => Subtitles(profile, source, PlaybackLimits.None);

    /// <summary>The subtitle streams the app can show without burning them in, and those that would force a burn-in.</summary>
    /// <param name="profile">The app's device profile.</param>
    /// <param name="source">The media source.</param>
    /// <param name="limits">The request's limits.</param>
    /// <returns>The showable indices (null when neutral) and the burn-in indices.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static (HashSet<int>? Showable, HashSet<int> BurnIn) Subtitles(DeviceProfile profile, MediaSourceInfo source, PlaybackLimits limits)
    {
        var burnIn = new HashSet<int>();
        var subtitles = (source.MediaStreams ?? Array.Empty<MediaStream>()).Where(s => s is not null && s.Type == MediaStreamType.Subtitle).ToList();
        if (subtitles.Count == 0)
        {
            return (null, burnIn);
        }

        var profiles = (profile.SubtitleProfiles ?? Array.Empty<SubtitleProfile>()).Where(p => p is not null).ToArray();
        var transcoding = (profile.TranscodingProfiles ?? Array.Empty<TranscodingProfile>())
            .FirstOrDefault(p => p is not null && p.Type == DlnaProfileType.Video && p.Context == EncodingContext.Streaming);
        var usesSourceContainer = true;
        if (transcoding is not null)
        {
            try
            {
                usesSourceContainer = CanUseSourceContainer(profile, source, limits);
            }
            catch (Exception)
            {
                // Keep subtitle probing isolated if video condition evaluation throws (PlayableAudio records that failure).
                usesSourceContainer = true;
            }
        }

        var showable = new HashSet<int>();
        foreach (var s in subtitles)
        {
            if (usesSourceContainer)
            {
                // The same call Jellyfin makes when it checks a selected subtitle for direct play / HTTP direct stream.
                var method = StreamBuilder.GetSubtitleProfile(source, s, profiles, PlayMethod.DirectPlay, NoTranscoderSupport.Instance, source.Container, null).Method;
                if (method is SubtitleDeliveryMethod.External or SubtitleDeliveryMethod.Embed)
                {
                    showable.Add(s.Index);
                }
                else if (method != SubtitleDeliveryMethod.Drop)
                {
                    // Safari/iOS HLS sidecar subtitles (e.g. vtt/subrip -> Hls) remux without burning into video.
                    if (transcoding is { Protocol: MediaStreamProtocol.hls } && source.SupportsTranscoding
                        && StreamBuilder.GetSubtitleProfile(source, s, profiles, PlayMethod.Transcode, SubtitleExtractionSupport.Instance, transcoding.Container, transcoding.Protocol).Method == SubtitleDeliveryMethod.Hls)
                    {
                        showable.Add(s.Index);
                    }
                    else
                    {
                        burnIn.Add(s.Index);
                    }
                }
            }
            else
            {
                // Container, video, or limits force streaming remux/transcode: check delivery against the streaming profile.
                var method = StreamBuilder.GetSubtitleProfile(source, s, profiles, PlayMethod.Transcode, SubtitleExtractionSupport.Instance, transcoding!.Container, transcoding.Protocol).Method;
                if (method is SubtitleDeliveryMethod.External or SubtitleDeliveryMethod.Embed or SubtitleDeliveryMethod.Hls)
                {
                    showable.Add(s.Index);
                }
                else if (method != SubtitleDeliveryMethod.Drop)
                {
                    burnIn.Add(s.Index);
                }
            }
        }

        var tracks = subtitles.Select(s => s.Index).Distinct().Count();
        return (tracks < 2 || showable.Count == 0 || showable.Count == tracks ? null : showable, burnIn);
    }

    internal static bool CanUseSourceContainer(DeviceProfile profile, MediaSourceInfo source, PlaybackLimits limits)
        => SourceCanDirectPlay(profile, source, limits)
            || (source.SupportsDirectStream && !limits.DirectStreamDisabled
                && PassesSourceAndBitrateChecks(profile, source, limits, out var video)
                && VideoCodecPasses(profile, source, video)
                && VideoDirectPlayProfiles(profile, source, video).Count > 0);

    // The app's video direct-play profiles that take this container and this video codec; the audio codec is checked per track.
    private static List<DirectPlayProfile> VideoDirectPlayProfiles(DeviceProfile profile, MediaSourceInfo source, MediaStream video)
        => (profile.DirectPlayProfiles ?? Array.Empty<DirectPlayProfile>())
            .Where(p => p is not null && p.Type == DlnaProfileType.Video && p.SupportsContainer(source.Container) && p.SupportsVideoCodec(video.Codec))
            .ToList();

    private static List<TranscodingProfile> VideoDirectStreamProfiles(DeviceProfile profile, MediaStream video)
        => (profile.TranscodingProfiles ?? Array.Empty<TranscodingProfile>())
            .Where(p => p is not null
                && p.Type == DlnaProfileType.Video
                && p.Context == EncodingContext.Streaming
                && SupportsCodec(p.VideoCodec, video.Codec))
            .ToList();

    private static bool SupportsCodec(string? codecList, string? codec)
        => !string.IsNullOrWhiteSpace(codecList)
            && !string.IsNullOrWhiteSpace(codec)
            && codecList.Split(',').Any(c => string.Equals(c.Trim(), codec.Trim(), StringComparison.OrdinalIgnoreCase));

    // The manifest containers Jellyfin never direct-plays, matched the way it matches them: each comma-separated part as it is.
    private static bool IsManifest(string container)
        => container.Split(',').Any(part => part.Equals("hls", StringComparison.OrdinalIgnoreCase)
            || part.Equals("applehttp", StringComparison.OrdinalIgnoreCase)
            || part.Equals("dash", StringComparison.OrdinalIgnoreCase));

    // A container or video codec condition that stops direct play. Jellyfin evaluates every condition but gives no transcode reason
    // for a failure on these properties, and a failure without a reason does not stop direct play.
    private static bool Fails(ProfileCondition? condition, MediaSourceInfo source, MediaStream video)
        => condition is not null
            && !Satisfied(condition, source, video)
            && condition.Property is not (ProfileConditionValue.IsAvc or ProfileConditionValue.PacketLength or ProfileConditionValue.NumAudioStreams
                or ProfileConditionValue.NumVideoStreams or ProfileConditionValue.VideoTimestamp);

    // Exactly the inputs Jellyfin's StreamBuilder passes when it checks a video's container and codec conditions.
    private static bool Satisfied(ProfileCondition condition, MediaSourceInfo source, MediaStream video)
        => ConditionProcessor.IsVideoConditionSatisfied(
            condition,
            video.Width,
            video.Height,
            video.BitDepth,
            video.BitRate,
            video.Profile,
            video.VideoRangeType,
            video.Level,
            video.ReferenceFrameRate ?? 0,
            video.PacketLength,
            source.Timestamp,
            video.IsAnamorphic,
            video.IsInterlaced,
            video.RefFrames,
            source.MediaStreams.Count,
            source.GetStreamCount(MediaStreamType.Video),
            source.GetStreamCount(MediaStreamType.Audio),
            video.CodecTag,
            video.IsAVC,
            video.Rotation);
}
