using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Babelfin.Decisions;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// Holds the capability probe to Jellyfin's real <see cref="StreamBuilder"/>, run the way Jellyfin's MediaInfoHelper runs it for a
/// PlaybackInfo request. For every source, app profile and audio track of the matrix, the track is pinned the way Babelfin pins it
/// (the default index with the User flag): an audio verdict must say exactly which tracks StreamBuilder direct-plays, a neutral one
/// must mean every track or none, and "direct play ruled out" must mean none. With a playable track pinned, a subtitle must stop
/// direct play exactly when the probe says it would be burned in. Where the two disagree, the probe is wrong.
/// </summary>
public sealed class DeviceProbeConformanceTests
{
    private const string MkvAac = "mkv-aac";
    private const string ChromeLike = "mp4-aac Chrome-like";
    private const string SafariHls = "mp4-aac Safari HLS";
    private const string Ac3 = "ac3-capable";
    private const string Stereo = "channel-limited 2";
    private const string NoDirectPlay = "no direct play";

    // The request's limit, given to StreamBuilder as Jellyfin passes it and to the probe as the request's own.
    private const int MaxBitrate = 200_000_000;

    private static readonly PlaybackLimits DirectPlayOnlyLimits = new(false, MaxBitrate, DirectStreamDisabled: true);
    private static readonly PlaybackLimits DirectStreamLimits = new(false, MaxBitrate, DirectStreamDisabled: false);
    private static readonly PlaybackLimits DirectPlayDisabledLimits = new(true, MaxBitrate, DirectStreamDisabled: false);
    private static readonly PlaybackLimits ForcedTranscodeLimits = new(true, MaxBitrate, DirectStreamDisabled: true);

    private static readonly TranscodeReason AudioTranscodeMask =
        TranscodeReason.AudioCodecNotSupported
        | TranscodeReason.SecondaryAudioNotSupported
        | TranscodeReason.AudioChannelsNotSupported
        | TranscodeReason.AudioBitrateNotSupported
        | TranscodeReason.AudioSampleRateNotSupported
        | TranscodeReason.AudioBitDepthNotSupported
        | TranscodeReason.AudioProfileNotSupported;

    private static readonly TranscodeReason VideoTranscodeMask =
        TranscodeReason.VideoCodecNotSupported
        | TranscodeReason.VideoResolutionNotSupported
        | TranscodeReason.VideoBitrateNotSupported
        | TranscodeReason.VideoBitDepthNotSupported
        | TranscodeReason.VideoProfileNotSupported
        | TranscodeReason.VideoLevelNotSupported
        | TranscodeReason.VideoRangeTypeNotSupported;

    private static readonly Dictionary<string, Func<DeviceProfile>> Profiles = new(StringComparer.Ordinal)
    {
        [MkvAac] = MkvAacProfile,
        [ChromeLike] = ChromeLikeProfile,
        [SafariHls] = SafariHlsProfile,
        [Ac3] = Ac3Profile,
        [Stereo] = StereoProfile,
        [NoDirectPlay] = NoDirectPlayProfile,
    };

    public static TheoryData<string> ProfileNames() => new() { MkvAac, ChromeLike, SafariHls, Ac3, Stereo, NoDirectPlay };

    [Theory]
    [MemberData(nameof(ProfileNames))]
    public void TheProbeAgreesWithStreamBuilder(string profileName)
    {
        var problems = new List<string>();
        var tally = new Tally();
        foreach (var (name, source) in Sources())
        {
            Check(profileName, name, source, problems, tally);
        }

        Assert.True(problems.Count == 0, $"The probe and StreamBuilder disagree for the {profileName} profile:\n" + string.Join("\n", problems));
    }

    [Fact]
    public void TheMatrixReachesEveryKindOfVerdict()
    {
        // Guards the comparison above against agreeing only because nothing was decided.
        var problems = new List<string>();
        var tally = new Tally();
        foreach (var profileName in Profiles.Keys)
        {
            foreach (var (name, source) in Sources())
            {
                Check(profileName, name, source, problems, tally);
            }
        }

        Assert.True(tally.Decided > 0, "no source had an audio verdict");
        Assert.True(tally.RemuxDecided > 0, "no source had a DirectStream remux audio verdict");
        Assert.True(tally.EveryTrackPlayed > 0, "no source played every audio track");
        Assert.True(tally.NoTrackPlayed > 0, "no source played no audio track while direct play was possible");
        Assert.True(tally.RuledOut > 0, "no source had direct play ruled out");
        Assert.True(tally.SubtitleKept > 0, "no subtitle was shown under direct play");
        Assert.True(tally.SubtitleBurnedIn > 0, "no subtitle stopped direct play");
        Assert.True(tally.ShowableChecked > 0, "no showable verdict was compared with the delivery Jellyfin chose");
    }

    [Fact]
    public void ForcedHlsRemuxTreatsEmbeddedPgsAsBurnInAndSafariHlsTreatsVttAsShowable()
    {
        var source = Source(
            "mkv",
            Picture("h264", "High", 41, 8, 1920, 1080, null),
            Sound(1, "aac", 2),
            Sound(2, "truehd", 8));

        // Under forced HLS remux (dp=false, ds=false), Embed PGS (#4) burns in while External ASS (#3) stays showable.
        var ac3Probe = DeviceCapabilityProbe.Probe(Ac3Profile(), source, ForcedTranscodeLimits)!;
        Assert.Empty(ac3Probe.Failures);
        Assert.Contains(4, ac3Probe.BurnInSubtitles);
        Assert.DoesNotContain(3, ac3Probe.BurnInSubtitles);
        Assert.NotNull(ac3Probe.ShowableSubtitles);
        Assert.Contains(3, ac3Probe.ShowableSubtitles!);
        Assert.DoesNotContain(4, ac3Probe.ShowableSubtitles!);

        var ac3PgsInfo = Play(Ac3, source, 1, 4, allowDirectPlay: false, allowDirectStream: false);
        var ac3AssInfo = Play(Ac3, source, 1, 3, allowDirectPlay: false, allowDirectStream: false);
        Assert.Equal(SubtitleDeliveryMethod.Encode, ac3PgsInfo.SubtitleDeliveryMethod);
        Assert.Equal(SubtitleDeliveryMethod.External, ac3AssInfo.SubtitleDeliveryMethod);

        // Safari HLS on MKV: SRT (#5) is delivered as HLS sidecar (not burn-in), while ASS (#3) and PGS (#4) burn in.
        var safariProbe = DeviceCapabilityProbe.Probe(SafariHlsProfile(), source, DirectStreamLimits)!;
        Assert.Empty(safariProbe.Failures);
        Assert.Equal(new[] { 1 }, safariProbe.PlayableAudio!.Order().ToArray());
        Assert.Equal(new[] { 5 }, safariProbe.ShowableSubtitles!.Order().ToArray());
        Assert.Equal(new[] { 3, 4 }, safariProbe.BurnInSubtitles.Order().ToArray());

        var safariSrtInfo = Play(SafariHls, source, 1, 5, allowDirectPlay: true, allowDirectStream: true);
        var safariPgsInfo = Play(SafariHls, source, 1, 4, allowDirectPlay: true, allowDirectStream: true);
        Assert.Equal(SubtitleDeliveryMethod.Hls, safariSrtInfo.SubtitleDeliveryMethod);
        Assert.Equal(SubtitleDeliveryMethod.Encode, safariPgsInfo.SubtitleDeliveryMethod);

        // EnableDirectPlay=false, EnableDirectStream=true still prefers DirectStream-copyable audio (AAC #1 over TrueHD #2).
        var dpDisabledProbe = DeviceCapabilityProbe.Probe(ChromeLikeProfile(), source, DirectPlayDisabledLimits)!;
        Assert.Empty(dpDisabledProbe.Failures);
        Assert.Equal(new[] { 1 }, dpDisabledProbe.PlayableAudio!.Order().ToArray());
    }

    private static void Check(string profileName, string sourceName, MediaSourceInfo source, List<string> problems, Tally tally)
    {
        CheckMode(profileName, sourceName, source, problems, tally, allowDirectPlay: true, allowDirectStream: false);
        CheckMode(profileName, sourceName, source, problems, tally, allowDirectPlay: true, allowDirectStream: true);
        CheckMode(profileName, sourceName, source, problems, tally, allowDirectPlay: false, allowDirectStream: true);
    }

    private static void CheckMode(string profileName, string sourceName, MediaSourceInfo source, List<string> problems, Tally tally, bool allowDirectPlay, bool allowDirectStream)
    {
        var limits = !allowDirectPlay
            ? DirectPlayDisabledLimits
            : allowDirectStream ? DirectStreamLimits : DirectPlayOnlyLimits;
        var modeLabel = !allowDirectPlay ? "DirectPlayDisabled" : allowDirectStream ? "DirectStream" : "DirectPlayOnly";
        var where = $"{profileName} / {sourceName} / {modeLabel}";
        var profile = Profiles[profileName]();
        var probe = DeviceCapabilityProbe.Probe(profile, source, limits);
        if (probe is null || probe.Failures.Count > 0)
        {
            problems.Add($"{where}: the probe failed ({string.Join("; ", probe?.Failures.Select(f => f.Message) ?? new[] { "no verdicts" })})");
            return;
        }

        var canDirectPlay = DeviceCapabilityProbe.SourceCanDirectPlay(profile, source, limits);
        var canUseSourceContainer = DeviceCapabilityProbe.CanUseSourceContainer(profile, source, limits);
        var canDirectStream = !canUseSourceContainer && DeviceCapabilityProbe.SourceCanDirectStream(profile, source, limits);

        var audio = source.MediaStreams.Where(s => s.Type == MediaStreamType.Audio).Select(s => s.Index).ToList();
        var played = new List<int>();
        foreach (var index in audio)
        {
            bool compatible;
            StreamInfo info;
            if (allowDirectPlay && !allowDirectStream)
            {
                info = Play(profileName, source, index, null, allowDirectPlay: true, allowDirectStream: false);
                compatible = info.PlayMethod == PlayMethod.DirectPlay;
            }
            else if (allowDirectPlay && allowDirectStream)
            {
                // Matches MediaInfoHelper: DirectPlay when possible, else TranscodingUrl remux (EnableDirectStream: false).
                info = Play(profileName, source, index, null, allowDirectPlay: true, allowDirectStream: false);
                compatible = info.PlayMethod == PlayMethod.DirectPlay
                    || (info.TranscodeReasons & (VideoTranscodeMask | AudioTranscodeMask)) == 0;
            }
            else
            {
                info = Play(profileName, source, index, null, allowDirectPlay: false, allowDirectStream: true);
                if (info.PlayMethod == PlayMethod.DirectStream
                    && (info.TranscodeReasons & (TranscodeReason.ContainerNotSupported | VideoTranscodeMask | AudioTranscodeMask)) == 0)
                {
                    compatible = true;
                }
                else if (info.PlayMethod != PlayMethod.DirectStream
                    || (info.TranscodeReasons & TranscodeReason.ContainerNotSupported) != 0)
                {
                    var remux = Play(profileName, source, index, null, allowDirectPlay: true, allowDirectStream: false);
                    compatible = (remux.TranscodeReasons & (VideoTranscodeMask | AudioTranscodeMask)) == 0;
                }
                else
                {
                    compatible = false;
                }
            }

            if (!compatible)
            {
                continue;
            }

            played.Add(index);
            if (info.PlayMethod == PlayMethod.DirectPlay && info.AudioStreamIndex != index)
            {
                problems.Add($"{where}: audio #{index} was pinned, but StreamBuilder direct-plays #{info.AudioStreamIndex}");
            }
        }

        if (probe.PlayableAudio is { } playable)
        {
            tally.Decided++;
            if (canDirectStream)
            {
                tally.RemuxDecided++;
            }

            foreach (var index in audio.Where(index => playable.Contains(index) != played.Contains(index)))
            {
                problems.Add($"{where}: audio #{index} is {(playable.Contains(index) ? "playable" : "not playable")} to the probe, "
                    + $"but StreamBuilder {(played.Contains(index) ? "copies it" : "transcodes it")}");
            }
        }
        else if (played.Count > 0 && played.Count < audio.Count)
        {
            problems.Add($"{where}: the probe is neutral, but StreamBuilder supports only audio {string.Join(", ", played.Select(i => "#" + i))}");
        }

        if (allowDirectStream)
        {
            if (played.Count > 0 && canDirectStream)
            {
                var dsPinned = played[0];
                var subDirectStream = canUseSourceContainer;
                foreach (var subtitle in source.MediaStreams.Where(s => s.Type == MediaStreamType.Subtitle).Select(s => s.Index))
                {
                    var info = Play(profileName, source, dsPinned, subtitle, allowDirectPlay, allowDirectStream: subDirectStream);
                    var encodes = info.SubtitleDeliveryMethod == SubtitleDeliveryMethod.Encode;
                    var burnedIn = probe.BurnInSubtitles.Contains(subtitle);
                    if (encodes != burnedIn)
                    {
                        problems.Add($"{where}: subtitle #{subtitle} with audio #{dsPinned} is {(burnedIn ? "burned in" : "not burned in")} to the probe, "
                            + $"but StreamBuilder delivers it as {info.SubtitleDeliveryMethod}");
                    }
                }
            }

            return;
        }

        if (!canDirectPlay)
        {
            if (played.Count > 0)
            {
                problems.Add($"{where}: the probe rules direct play out, but StreamBuilder direct-plays audio {string.Join(", ", played.Select(i => "#" + i))}");
            }
            else
            {
                tally.RuledOut++;
            }

            return;
        }

        if (played.Count == 0)
        {
            tally.NoTrackPlayed++;
            return;
        }

        if (played.Count == audio.Count)
        {
            tally.EveryTrackPlayed++;
        }

        var pinned = played[0];
        foreach (var subtitle in source.MediaStreams.Where(s => s.Type == MediaStreamType.Subtitle).Select(s => s.Index))
        {
            var info = Play(profileName, source, pinned, subtitle, allowDirectPlay: true, allowDirectStream: false);
            var encodes = info.SubtitleDeliveryMethod == SubtitleDeliveryMethod.Encode;
            var burnedIn = probe.BurnInSubtitles.Contains(subtitle);
            if (encodes != burnedIn)
            {
                problems.Add($"{where}: subtitle #{subtitle} with audio #{pinned} is {(burnedIn ? "burned in" : "not burned in")} to the probe, "
                    + $"but StreamBuilder delivers it as {info.SubtitleDeliveryMethod}");
            }

            if (encodes)
            {
                tally.SubtitleBurnedIn++;
                continue;
            }

            tally.SubtitleKept++;
            if (probe.ShowableSubtitles is { } showable)
            {
                tally.ShowableChecked++;
                var shown = info.SubtitleDeliveryMethod is SubtitleDeliveryMethod.External or SubtitleDeliveryMethod.Embed or SubtitleDeliveryMethod.Hls;
                if (shown != showable.Contains(subtitle))
                {
                    problems.Add($"{where}: subtitle #{subtitle} is {(showable.Contains(subtitle) ? "showable" : "not showable")} to the probe, "
                        + $"but StreamBuilder delivers it as {info.SubtitleDeliveryMethod}");
                }
            }
        }
    }

    /// <summary>Calls Jellyfin's StreamBuilder on a JSON clone of the source with the audio track pinned.</summary>
    private static StreamInfo Play(string profileName, MediaSourceInfo source, int audio, int? subtitle, bool allowDirectPlay = true, bool allowDirectStream = false)
    {
        var clone = JsonSerializer.Deserialize<MediaSourceInfo[]>(JsonSerializer.SerializeToUtf8Bytes(new[] { source }))![0];
        clone.DefaultAudioStreamIndex = audio;
        clone.DefaultAudioIndexSource = AudioIndexSource.User;
        clone.DefaultSubtitleStreamIndex = -1;

        var transcoder = CallProxy.Create<ITranscoderSupport>((m, _) => m.Name switch
        {
            nameof(ITranscoderSupport.CanEncodeToAudioCodec) => allowDirectStream || !allowDirectPlay,
            nameof(ITranscoderSupport.CanExtractSubtitles) => true,
            _ => false,
        }).Proxy;
        var builder = new StreamBuilder(transcoder, NullLogger.Instance);
        var info = builder.GetOptimalVideoStream(new MediaOptions
        {
            ItemId = Guid.NewGuid(),
            MediaSourceId = clone.Id,
            MediaSources = new[] { clone },
            Profile = Profiles[profileName](),
            DeviceId = "device",
            MaxBitrate = MaxBitrate,
            AllowVideoStreamCopy = true,
            AllowAudioStreamCopy = true,
            EnableDirectPlay = allowDirectPlay,
            EnableDirectStream = allowDirectStream,
            SubtitleStreamIndex = subtitle,
        });
        return Assert.IsType<StreamInfo>(info);
    }

    /// <summary>Containers × pictures × audio pairs, each pair in both orders; every source carries the same three subtitles.</summary>
    private static IEnumerable<(string Name, MediaSourceInfo Source)> Sources()
    {
        var pictures = new (string Name, Func<MediaStream> Stream)[]
        {
            ("h264 High L4.1 SDR", () => Picture("h264", "High", 41, 8, 1920, 1080, null)),
            ("h264 High 10 L5.2", () => Picture("h264", "High 10", 52, 10, 1920, 1080, null)),
            ("hevc Main 10 HDR10", () => Picture("hevc", "Main 10", 153, 10, 3840, 2160, "smpte2084")),
        };
        var pairs = new ((string Codec, int Channels) First, (string Codec, int Channels) Second)[]
        {
            (("aac", 2), ("truehd", 8)),
            (("ac3", 6), ("aac", 2)),
            (("aac", 2), ("aac", 6)),
            (("eac3", 6), ("dts", 6)),
        };

        foreach (var container in new[] { "mkv", "mp4" })
        {
            foreach (var (pictureName, picture) in pictures)
            {
                foreach (var (first, second) in pairs)
                {
                    foreach (var (one, two) in new[] { (first, second), (second, first) })
                    {
                        var name = $"{container}, {pictureName}, #1 {one.Codec} {one.Channels}ch, #2 {two.Codec} {two.Channels}ch";
                        yield return (name, Source(container, picture(), Sound(1, one.Codec, one.Channels), Sound(2, two.Codec, two.Channels)));
                    }
                }
            }
        }
    }

    private static MediaSourceInfo Source(string container, MediaStream picture, MediaStream first, MediaStream second) => new()
    {
        Id = "source",
        Path = "/media/Movie (2044)/Movie (2044)." + container,
        Protocol = MediaProtocol.File,
        Container = container,
        Bitrate = 8_000_000,
        Timestamp = TransportStreamTimestamp.Valid,
        SupportsDirectPlay = true,
        SupportsDirectStream = true,
        SupportsTranscoding = true,
        VideoType = VideoType.VideoFile,
        DefaultAudioStreamIndex = 1,
        DefaultSubtitleStreamIndex = -1,
        MediaStreams = new List<MediaStream>
        {
            picture,
            first,
            second,
            new() { Index = 3, Type = MediaStreamType.Subtitle, Codec = "ass", Language = "eng", SupportsExternalStream = true },
            new() { Index = 4, Type = MediaStreamType.Subtitle, Codec = "pgssub", Language = "eng", SupportsExternalStream = true },
            new() { Index = 5, Type = MediaStreamType.Subtitle, Codec = "srt", Language = "eng", IsExternal = true, SupportsExternalStream = true, Path = "/media/Movie (2044)/Movie (2044).eng.srt" },
        },
    };

    private static MediaStream Picture(string codec, string profile, double level, int bitDepth, int width, int height, string? colorTransfer) => new()
    {
        Index = 0,
        Type = MediaStreamType.Video,
        Codec = codec,
        Profile = profile,
        Level = level,
        BitDepth = bitDepth,
        Width = width,
        Height = height,
        BitRate = 6_000_000,
        PacketLength = 188,
        IsAVC = codec == "h264",
        AverageFrameRate = 23.976f,
        RealFrameRate = 23.976f,
        ColorTransfer = colorTransfer,
        ColorPrimaries = colorTransfer is null ? null : "bt2020",
        ColorSpace = colorTransfer is null ? null : "bt2020nc",
        IsDefault = true,
    };

    private static MediaStream Sound(int index, string codec, int channels) => new()
    {
        Index = index,
        Type = MediaStreamType.Audio,
        Codec = codec,
        Language = "eng",
        Channels = channels,
        SampleRate = 48000,
        BitRate = channels * 128_000,
        IsDefault = index == 1,
    };

    /// <summary>
    /// Direct play of Matroska with AAC only; ASS and SRT as separate files. The container conditions hold the picture to 1920 wide,
    /// which rules the hevc picture out, and add one failing condition on each property Jellyfin evaluates but does not act on. The
    /// h264 level limit applies only to 10-bit pictures, so it rules out the High 10 picture and leaves the 8-bit one alone.
    /// </summary>
    private static DeviceProfile MkvAacProfile() => Profile(
        MkvAac,
        new[] { DirectPlay("mkv", "h264,hevc", "aac") },
        new[]
        {
            new ContainerProfile
            {
                Type = DlnaProfileType.Video,
                Container = "mkv",
                Conditions = new[]
                {
                    Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.Width, "1920"),
                    Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.NumVideoStreams, "0"),
                    Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.NumAudioStreams, "1"),
                    Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.PacketLength, "100"),
                    Condition(ProfileConditionType.Equals, ProfileConditionValue.IsAvc, "false"),
                    Condition(ProfileConditionType.Equals, ProfileConditionValue.VideoTimestamp, "None"),
                },
            },
        },
        new[]
        {
            new CodecProfile
            {
                Type = CodecType.Video,
                Codec = "h264",
                ApplyConditions = new[] { Condition(ProfileConditionType.GreaterThanEqual, ProfileConditionValue.VideoBitDepth, "10") },
                Conditions = new[] { Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.VideoLevel, "40") },
            },
        },
        new[] { Subtitle("ass", SubtitleDeliveryMethod.External), Subtitle("srt", SubtitleDeliveryMethod.External) });

    /// <summary>
    /// The shape of jellyfin-web's profile in Chrome: MP4 with AAC, only the first audio track (no audioTracks support), h264 limited
    /// in profile, level and range, hevc Main SDR only, VTT and ASS/SSA as separate files. The container conditions add a stream
    /// limit the files meet and an audio stream limit they fail, which Jellyfin evaluates but does not act on.
    /// </summary>
    private static DeviceProfile ChromeLikeProfile()
    {
        var firstTrackOnly = Condition(ProfileConditionType.Equals, ProfileConditionValue.IsSecondaryAudio, "false");
        return Profile(
            ChromeLike,
            new[] { DirectPlay("mp4,m4v", "h264,hevc", "aac,mp3") },
            new[]
            {
                new ContainerProfile
                {
                    Type = DlnaProfileType.Video,
                    Conditions = new[]
                    {
                        Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.NumStreams, "32"),
                        Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.NumAudioStreams, "1"),
                    },
                },
            },
            new[]
            {
                new CodecProfile { Type = CodecType.VideoAudio, Codec = "aac", Conditions = new[] { firstTrackOnly } },
                new CodecProfile
                {
                    Type = CodecType.VideoAudio,
                    Conditions = new[] { Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.AudioChannels, "6"), firstTrackOnly },
                },
                new CodecProfile
                {
                    Type = CodecType.Video,
                    Codec = "h264",
                    Conditions = new[]
                    {
                        Condition(ProfileConditionType.EqualsAny, ProfileConditionValue.VideoProfile, "high|main|baseline|constrained baseline"),
                        Condition(ProfileConditionType.EqualsAny, ProfileConditionValue.VideoRangeType, "SDR"),
                        Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.VideoLevel, "51"),
                    },
                },
                new CodecProfile
                {
                    Type = CodecType.Video,
                    Codec = "hevc",
                    Conditions = new[]
                    {
                        Condition(ProfileConditionType.EqualsAny, ProfileConditionValue.VideoProfile, "main"),
                        Condition(ProfileConditionType.EqualsAny, ProfileConditionValue.VideoRangeType, "SDR"),
                        Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.VideoLevel, "120"),
                    },
                },
            },
            new[]
            {
                Subtitle("vtt", SubtitleDeliveryMethod.External),
                Subtitle("ass", SubtitleDeliveryMethod.External),
                Subtitle("ssa", SubtitleDeliveryMethod.External),
            });
    }

    /// <summary>Safari/iOS-style profile: MP4 direct play, HLS ts remux, VTT delivered via HLS sidecar playlist, PGS burned in.</summary>
    private static DeviceProfile SafariHlsProfile() => Profile(
        SafariHls,
        new[] { DirectPlay("mp4", "h264", "aac") },
        Array.Empty<ContainerProfile>(),
        Array.Empty<CodecProfile>(),
        new[] { Subtitle("vtt", SubtitleDeliveryMethod.Hls), Subtitle("pgssub", SubtitleDeliveryMethod.Encode) });

    /// <summary>Matroska and MP4 with AAC, AC-3 and E-AC-3; PGS embedded, ASS as a separate file.</summary>
    private static DeviceProfile Ac3Profile() => Profile(
        Ac3,
        new[] { DirectPlay("mkv,mp4", "h264,hevc", "aac,ac3,eac3") },
        Array.Empty<ContainerProfile>(),
        Array.Empty<CodecProfile>(),
        new[] { Subtitle("pgssub", SubtitleDeliveryMethod.Embed), Subtitle("ass", SubtitleDeliveryMethod.External) });

    /// <summary>Every codec of the matrix, but no more than two channels; a Drop profile for PGS, which Jellyfin never chooses.</summary>
    private static DeviceProfile StereoProfile() => Profile(
        Stereo,
        new[] { DirectPlay("mkv,mp4", "h264,hevc", "aac,ac3,eac3,dts,truehd") },
        Array.Empty<ContainerProfile>(),
        new[] { new CodecProfile { Type = CodecType.VideoAudio, Conditions = new[] { Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.AudioChannels, "2") } } },
        new[]
        {
            Subtitle("srt", SubtitleDeliveryMethod.External),
            Subtitle("ass", SubtitleDeliveryMethod.External),
            Subtitle("pgssub", SubtitleDeliveryMethod.Drop),
        });

    /// <summary>No direct play at all: everything is converted and subtitles are burned in.</summary>
    private static DeviceProfile NoDirectPlayProfile() => Profile(
        NoDirectPlay,
        Array.Empty<DirectPlayProfile>(),
        Array.Empty<ContainerProfile>(),
        Array.Empty<CodecProfile>(),
        new[] { Subtitle("pgssub", SubtitleDeliveryMethod.Encode), Subtitle("ass", SubtitleDeliveryMethod.Encode) });

    private static DeviceProfile Profile(string name, DirectPlayProfile[] directPlay, ContainerProfile[] containers, CodecProfile[] codecs, SubtitleProfile[] subtitles) => new()
    {
        Name = name,
        MaxStreamingBitrate = 120_000_000,
        DirectPlayProfiles = directPlay,
        TranscodingProfiles = new[]
        {
            new TranscodingProfile { Container = "ts", Type = DlnaProfileType.Video, VideoCodec = "h264", AudioCodec = "aac", Protocol = MediaStreamProtocol.hls, Context = EncodingContext.Streaming },
        },
        ContainerProfiles = containers,
        CodecProfiles = codecs,
        SubtitleProfiles = subtitles,
    };

    private static DirectPlayProfile DirectPlay(string container, string video, string audio)
        => new() { Container = container, Type = DlnaProfileType.Video, VideoCodec = video, AudioCodec = audio };

    private static ProfileCondition Condition(ProfileConditionType type, ProfileConditionValue property, string value) => new(type, property, value);

    private static SubtitleProfile Subtitle(string format, SubtitleDeliveryMethod method) => new() { Format = format, Method = method };

    /// <summary>How many comparisons of each kind were made.</summary>
    private sealed class Tally
    {
        public int Decided { get; set; }

        public int RemuxDecided { get; set; }

        public int EveryTrackPlayed { get; set; }

        public int NoTrackPlayed { get; set; }

        public int RuledOut { get; set; }

        public int SubtitleKept { get; set; }

        public int SubtitleBurnedIn { get; set; }

        public int ShowableChecked { get; set; }
    }
}
