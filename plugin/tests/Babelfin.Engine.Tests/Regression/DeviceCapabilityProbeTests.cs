using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Babelfin.Decisions;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// What the capability probe reads from an app's device profile: which audio tracks the app can play as they are (only when the file
/// can be direct-played at all and the tracks differ), which subtitles it can show and which would be burned in, and that no profile
/// shape makes it throw. <see cref="DeviceProbeConformanceTests"/> holds the same verdicts to Jellyfin's real StreamBuilder.
/// </summary>
public sealed class DeviceCapabilityProbeTests
{
    [Fact]
    public void OnlyTheTrackTheAppCanPlayIsPlayable()
    {
        var probe = Verdicts(Profile(), AacAndTrueHd());

        Assert.Equal(new[] { 1 }, Sorted(probe.PlayableAudio));
        Assert.Null(probe.ShowableSubtitles);
        Assert.Empty(probe.BurnInSubtitles);
    }

    [Theory]
    [InlineData("mp4", "h264")]
    [InlineData("mkv", "hevc")]
    public void AContainerOrVideoCodecTheAppCannotDirectPlayIsNeutral(string container, string videoCodec)
    {
        var source = Source(container, VideoTrack(codec: videoCodec), AudioTrack(1, "aac", 2), AudioTrack(2, "truehd", 8));

        Assert.Null(Verdicts(Profile(), source).PlayableAudio);
        Assert.False(DeviceCapabilityProbe.SourceCanDirectPlay(Profile(), source, PlaybackLimits.None));
    }

    [Theory]
    [InlineData(VideoType.Dvd)]
    [InlineData(VideoType.BluRay)]
    public void DiscFoldersAreNeutral(VideoType type)
    {
        var source = AacAndTrueHd();
        source.VideoType = type;

        Assert.Null(Verdicts(Profile(), source).PlayableAudio);
    }

    [Theory]
    [InlineData("hls")]
    [InlineData("applehttp")]
    [InlineData("DASH")]
    [InlineData("mkv,hls")]
    public void ManifestsAreNeutral(string container)
    {
        // The profile takes the manifest container, so only the manifest rule stands between the file and direct play.
        var profile = Profile(container: "mkv,hls,applehttp,dash");

        Assert.Null(Verdicts(profile, AacAndTrueHd(container)).PlayableAudio);
        Assert.Equal(new[] { 1 }, Sorted(Verdicts(profile, AacAndTrueHd("mkv")).PlayableAudio));
    }

    [Fact]
    public void ARequestWithoutDirectPlayIsNeutral()
    {
        Assert.Null(Verdicts(Profile(), AacAndTrueHd(), new PlaybackLimits(true, null, DirectStreamDisabled: true)).PlayableAudio);
        Assert.Equal(new[] { 1 }, Sorted(Verdicts(Profile(), AacAndTrueHd(), new PlaybackLimits(true, null, DirectStreamDisabled: false)).PlayableAudio));
        Assert.Equal(new[] { 1 }, Sorted(Verdicts(Profile(), AacAndTrueHd(), new PlaybackLimits(false, null, DirectStreamDisabled: true)).PlayableAudio));
    }

    [Fact]
    public void ALocalFileOverTheRequestsBitrateIsNeutralAndARemoteOneIsNot()
    {
        var limits = new PlaybackLimits(false, 5_000_000);

        Assert.Null(Verdicts(Profile(), AacAndTrueHd(), limits).PlayableAudio);

        var remote = AacAndTrueHd();
        remote.IsRemote = true;
        Assert.Equal(new[] { 1 }, Sorted(Verdicts(Profile(), remote, limits).PlayableAudio));
    }

    [Fact]
    public void AFileWithoutABitrateCountsAsFortyMegabits()
    {
        var source = AacAndTrueHd();
        source.Bitrate = null;

        Assert.Null(Verdicts(Profile(), source, new PlaybackLimits(false, 30_000_000)).PlayableAudio);
        Assert.Equal(new[] { 1 }, Sorted(Verdicts(Profile(), source, new PlaybackLimits(false, 40_000_000)).PlayableAudio));
    }

    [Fact]
    public void TheProfilesBitrateLimitAppliesWhenTheRequestNamesNone()
    {
        var profile = Profile();
        profile.MaxStreamingBitrate = 5_000_000;

        Assert.Null(Verdicts(profile, AacAndTrueHd(), PlaybackLimits.None).PlayableAudio);
        Assert.Equal(new[] { 1 }, Sorted(Verdicts(profile, AacAndTrueHd(), new PlaybackLimits(false, 10_000_000)).PlayableAudio));
    }

    [Fact]
    public void AFailedContainerConditionIsNeutral()
    {
        var tooManyStreams = Profile();
        tooManyStreams.ContainerProfiles = new[] { ContainerRule("mkv", Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.NumStreams, "2")) };
        var tooWide = Profile();
        tooWide.ContainerProfiles = new[] { ContainerRule("mkv", Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.Width, "1280")) };

        Assert.Null(Verdicts(tooManyStreams, AacAndTrueHd()).PlayableAudio);
        Assert.Null(Verdicts(tooWide, AacAndTrueHd()).PlayableAudio);
    }

    [Fact]
    public void AFailedAudioStreamCountConditionChangesNothingBecauseJellyfinIgnoresIt()
    {
        // Jellyfin's StreamBuilder evaluates the condition but gives no reason for its failure, and still direct-plays the file.
        var profile = Profile();
        profile.ContainerProfiles = new[] { ContainerRule("mkv", Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.NumAudioStreams, "1")) };

        Assert.Equal(new[] { 1 }, Sorted(Verdicts(profile, AacAndTrueHd()).PlayableAudio));
    }

    [Fact]
    public void ContainerConditionsForAnotherContainerOrForAudioFilesAreIgnored()
    {
        var failing = Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.NumStreams, "1");
        var profile = Profile();
        profile.ContainerProfiles = new[]
        {
            ContainerRule("mp4", failing),
            new ContainerProfile { Type = DlnaProfileType.Audio, Container = "mkv", Conditions = new[] { failing } },
        };

        Assert.Equal(new[] { 1 }, Sorted(Verdicts(profile, AacAndTrueHd()).PlayableAudio));
    }

    [Theory]
    [InlineData("High", true)]
    [InlineData("Constrained Baseline", true)]
    [InlineData("High 10", false)]
    public void TheVideoProfileConditionDecidesWhetherTheFileCanBeDirectPlayed(string videoProfile, bool decided)
    {
        var profile = Profile();
        profile.CodecProfiles = new[] { VideoRule("h264", Condition(ProfileConditionType.EqualsAny, ProfileConditionValue.VideoProfile, "high|main|baseline|constrained baseline")) };
        var source = Source("mkv", VideoTrack(profile: videoProfile), AudioTrack(1, "aac", 2), AudioTrack(2, "truehd", 8));

        var playable = Verdicts(profile, source).PlayableAudio;

        Assert.Equal(decided ? new[] { 1 } : null, Sorted(playable));
    }

    [Fact]
    public void AVideoLevelAboveTheAppsLimitIsNeutral()
    {
        var profile = Profile();
        profile.CodecProfiles = new[] { VideoRule("h264", Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.VideoLevel, "51")) };

        Assert.Null(Verdicts(profile, Source("mkv", VideoTrack(level: 52), AudioTrack(1, "aac", 2), AudioTrack(2, "truehd", 8))).PlayableAudio);
        Assert.Equal(new[] { 1 }, Sorted(Verdicts(profile, AacAndTrueHd()).PlayableAudio));
    }

    [Fact]
    public void AnHdrPictureOnAnAppThatShowsOnlySdrIsNeutral()
    {
        var profile = Profile();
        profile.CodecProfiles = new[] { VideoRule("h264", Condition(ProfileConditionType.EqualsAny, ProfileConditionValue.VideoRangeType, "SDR")) };

        Assert.Null(Verdicts(profile, Source("mkv", VideoTrack(colorTransfer: "smpte2084"), AudioTrack(1, "aac", 2), AudioTrack(2, "truehd", 8))).PlayableAudio);
        Assert.Equal(new[] { 1 }, Sorted(Verdicts(profile, AacAndTrueHd()).PlayableAudio));
    }

    [Fact]
    public void VideoConditionsBehindApplyConditionsTheSourceDoesNotMeetAreIgnored()
    {
        // A 4K, 10-bit, level 5.2 HDR picture: every condition below fails, but the profile only applies to pictures under 1280 wide.
        var source = Source("mkv", VideoTrack(profile: "High 10", level: 52, colorTransfer: "smpte2084"), AudioTrack(1, "aac", 2), AudioTrack(2, "truehd", 8));
        var conditions = new[]
        {
            Condition(ProfileConditionType.EqualsAny, ProfileConditionValue.VideoProfile, "high|main|baseline|constrained baseline"),
            Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.VideoLevel, "51"),
            Condition(ProfileConditionType.EqualsAny, ProfileConditionValue.VideoRangeType, "SDR"),
        };
        var narrow = Profile();
        narrow.CodecProfiles = new[] { VideoRule("h264", conditions, Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.Width, "1280")) };
        var wide = Profile();
        wide.CodecProfiles = new[] { VideoRule("h264", conditions, Condition(ProfileConditionType.GreaterThanEqual, ProfileConditionValue.Width, "1280")) };
        var otherCodec = Profile();
        otherCodec.CodecProfiles = new[] { VideoRule("hevc", conditions) };

        Assert.Equal(new[] { 1 }, Sorted(Verdicts(narrow, source).PlayableAudio));
        Assert.Equal(new[] { 1 }, Sorted(Verdicts(otherCodec, source).PlayableAudio));
        Assert.Null(Verdicts(wide, source).PlayableAudio);
    }

    [Fact]
    public void AnAudioChannelLimitMakesTheSurroundTrackUnplayable()
    {
        var profile = Profile();
        profile.CodecProfiles = new[] { AudioRule("aac", Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.AudioChannels, "2")) };

        var probe = Verdicts(profile, Source("mkv", VideoTrack(), AudioTrack(1, "aac", 6), AudioTrack(2, "aac", 2)));

        Assert.Equal(new[] { 2 }, Sorted(probe.PlayableAudio));
    }

    [Fact]
    public void AnExternalAudioTrackIsNotPlayable()
    {
        var probe = Verdicts(Profile(), Source("mkv", VideoTrack(), AudioTrack(1, "aac", 2), AudioTrack(2, "aac", 2, external: true)));

        Assert.Equal(new[] { 1 }, Sorted(probe.PlayableAudio));
    }

    [Fact]
    public void EveryTrackPlayableNoTrackPlayableOrASingleTrackIsNeutral()
    {
        var profile = Profile();

        Assert.Null(Verdicts(profile, Source("mkv", VideoTrack(), AudioTrack(1, "aac", 2), AudioTrack(2, "aac", 6))).PlayableAudio);
        Assert.Null(Verdicts(profile, Source("mkv", VideoTrack(), AudioTrack(1, "truehd", 8), AudioTrack(2, "dts", 6))).PlayableAudio);
        Assert.Null(Verdicts(profile, Source("mkv", VideoTrack(), AudioTrack(1, "aac", 2))).PlayableAudio);
        Assert.True(DeviceCapabilityProbe.SourceCanDirectPlay(profile, Source("mkv", VideoTrack(), AudioTrack(1, "aac", 2)), PlaybackLimits.None));
    }

    [Fact]
    public void AnAppThatPlaysOnlyTheFirstAudioTrackCanPlayNoOther()
    {
        // As jellyfin-web describes a browser without audioTracks support.
        var secondaryOff = Condition(ProfileConditionType.Equals, ProfileConditionValue.IsSecondaryAudio, "false");
        var profile = Profile();
        profile.CodecProfiles = new[] { AudioRule("aac", secondaryOff), AudioRule(null, secondaryOff) };

        Assert.Equal(new[] { 1 }, Sorted(Verdicts(profile, AacAndTrueHd()).PlayableAudio));
        Assert.Null(Verdicts(profile, Source("mkv", VideoTrack(), AudioTrack(1, "truehd", 8), AudioTrack(2, "aac", 2))).PlayableAudio);

        // Even an app that takes both codecs plays only the first track.
        profile.DirectPlayProfiles = new[] { DirectPlay("mkv", "h264", "aac,truehd") };
        Assert.Equal(new[] { 1 }, Sorted(Verdicts(profile, Source("mkv", VideoTrack(), AudioTrack(1, "truehd", 8), AudioTrack(2, "aac", 2))).PlayableAudio));
    }

    [Fact]
    public void AnAudioConditionOnAVideoPropertyIsNeutralAndNotAFailure()
    {
        var profile = Profile();
        profile.CodecProfiles = new[] { AudioRule("aac", Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.Width, "1920")) };

        var probe = Verdicts(profile, AacAndTrueHd());

        Assert.Null(probe.PlayableAudio);
        Assert.Empty(probe.Failures);
        Assert.Null(DeviceCapabilityProbe.PlayableAudio(profile, AacAndTrueHd(), PlaybackLimits.None));
    }

    [Fact]
    public void AConditionJellyfinCannotEvaluateCostsOnlyTheAudioHalf()
    {
        // "Greater than or equal" on a text property: Jellyfin's ConditionProcessor throws InvalidOperationException.
        var profile = Profile();
        profile.CodecProfiles = new[] { VideoRule("h264", Condition(ProfileConditionType.GreaterThanEqual, ProfileConditionValue.VideoProfile, "high")) };
        profile.SubtitleProfiles = new[] { SubtitleRule("ass", SubtitleDeliveryMethod.External) };

        var probe = DeviceCapabilityProbe.Probe(profile, WithSubtitles(SubtitleTrack(3, "ass"), SubtitleTrack(4, "pgssub")), PlaybackLimits.None);

        Assert.NotNull(probe);
        Assert.Null(probe!.PlayableAudio);
        Assert.IsType<InvalidOperationException>(Assert.Single(probe.Failures));
        Assert.Equal(new[] { 3 }, Sorted(probe.ShowableSubtitles));
        Assert.Equal(new[] { 4 }, Sorted(probe.BurnInSubtitles));
    }

    [Fact]
    public void AStreamListThatCannotBeReadFailsBothHalvesWithoutThrowing()
    {
        var source = AacAndTrueHd();
        source.MediaStreams = new UnreadableStreams();

        var probe = DeviceCapabilityProbe.Probe(Profile(), source, PlaybackLimits.None);

        Assert.NotNull(probe);
        Assert.Null(probe!.PlayableAudio);
        Assert.Null(probe.ShowableSubtitles);
        Assert.Empty(probe.BurnInSubtitles);
        Assert.Equal(2, probe.Failures.Count);
        Assert.All(probe.Failures, failure => Assert.IsType<InvalidOperationException>(failure));
    }

    [Fact]
    public void MissingArraysAndConditionsDoNotThrow()
    {
        var source = WithSubtitles(SubtitleTrack(3, "ass"), SubtitleTrack(4, "pgssub"));
        var empty = new DeviceProfile
        {
            DirectPlayProfiles = null!,
            TranscodingProfiles = null!,
            ContainerProfiles = null!,
            CodecProfiles = null!,
            SubtitleProfiles = null!,
        };

        var probe = Verdicts(empty, source);

        Assert.Null(probe.PlayableAudio);
        Assert.Null(probe.ShowableSubtitles);
        Assert.Equal(new[] { 3, 4 }, Sorted(probe.BurnInSubtitles));
        Assert.False(DeviceCapabilityProbe.SourceCanDirectPlay(empty, source, PlaybackLimits.None));
    }

    [Fact]
    public void GapsInTheProfileAreSkipped()
    {
        var profile = Profile();
        profile.DirectPlayProfiles = new[] { null!, DirectPlay("mkv", "h264", "aac") };
        profile.ContainerProfiles = new[]
        {
            null!,
            new ContainerProfile { Type = DlnaProfileType.Video, Conditions = null! },
            new ContainerProfile { Type = DlnaProfileType.Video, Conditions = new ProfileCondition[] { null! } },
        };
        profile.CodecProfiles = new[]
        {
            null!,
            new CodecProfile { Type = CodecType.Video, Codec = "h264", Conditions = null!, ApplyConditions = null! },
            new CodecProfile { Type = CodecType.Video, Codec = "h264", Conditions = new ProfileCondition[] { null! }, ApplyConditions = new ProfileCondition[] { null! } },
            new CodecProfile { Type = CodecType.VideoAudio, Codec = "aac", Conditions = null!, ApplyConditions = null! },
            new CodecProfile
            {
                Type = CodecType.VideoAudio,
                Codec = "aac",
                Conditions = new[] { null!, Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.AudioChannels, "2") },
                ApplyConditions = new ProfileCondition[] { null! },
            },
        };
        profile.SubtitleProfiles = new[] { null!, SubtitleRule("ass", SubtitleDeliveryMethod.External) };

        var probe = Verdicts(profile, WithSubtitles(SubtitleTrack(3, "ass"), SubtitleTrack(4, "pgssub")));

        Assert.Equal(new[] { 1 }, Sorted(probe.PlayableAudio));
        Assert.Equal(new[] { 3 }, Sorted(probe.ShowableSubtitles));
        Assert.Equal(new[] { 4 }, Sorted(probe.BurnInSubtitles));
    }

    [Fact]
    public void MissingCodecNamesDoNotThrow()
    {
        // A profile entry without codecs takes every codec; a track without a codec name matches no named codec.
        var anyCodec = Profile();
        anyCodec.DirectPlayProfiles = new[] { new DirectPlayProfile { Container = "mkv", Type = DlnaProfileType.Video, VideoCodec = null, AudioCodec = "aac" } };
        anyCodec.CodecProfiles = new[] { new CodecProfile { Type = CodecType.VideoAudio, Codec = null, Container = null, Conditions = new[] { Condition(ProfileConditionType.LessThanEqual, ProfileConditionValue.AudioChannels, "8") } } };
        anyCodec.SubtitleProfiles = new[] { new SubtitleProfile { Format = null!, Method = SubtitleDeliveryMethod.External } };
        var source = Source("mkv", VideoTrack(), AudioTrack(1, "aac", 2), AudioTrack(2, null, 2), SubtitleTrack(3, null), SubtitleTrack(4, "ass"));

        var probe = Verdicts(anyCodec, source);
        Assert.Equal(new[] { 1 }, Sorted(probe.PlayableAudio));

        var unnamedVideo = Source("mkv", VideoTrack(codec: null), AudioTrack(1, "aac", 2), AudioTrack(2, "truehd", 8));
        Assert.Null(Verdicts(Profile(), unnamedVideo).PlayableAudio);
    }

    [Fact]
    public void ASourceThatCannotBeDirectPlayedIsNeutral()
    {
        var noDirectPlay = AacAndTrueHd();
        noDirectPlay.SupportsDirectPlay = false;
        noDirectPlay.SupportsDirectStream = false;
        var noContainer = AacAndTrueHd();
        noContainer.Container = string.Empty;
        var noVideo = Source("mkv", AudioTrack(1, "aac", 2), AudioTrack(2, "truehd", 8));

        Assert.All(new[] { noDirectPlay, noContainer, noVideo }, source =>
        {
            Assert.Null(Verdicts(Profile(), source).PlayableAudio);
            Assert.False(DeviceCapabilityProbe.SourceCanDirectPlay(Profile(), source, PlaybackLimits.None));
        });

        // When only SupportsDirectPlay is false while SupportsDirectStream is true, HTTP DirectStream still prefers AAC.
        var directStreamOnly = AacAndTrueHd();
        directStreamOnly.SupportsDirectPlay = false;
        Assert.False(DeviceCapabilityProbe.SourceCanDirectPlay(Profile(), directStreamOnly, PlaybackLimits.None));
        Assert.Equal(new[] { 1 }, Sorted(Verdicts(Profile(), directStreamOnly).PlayableAudio));
    }

    [Fact]
    public void ANullProfileOrSourceGivesNoVerdicts()
    {
        Assert.Null(DeviceCapabilityProbe.Probe(null, AacAndTrueHd(), PlaybackLimits.None));
        Assert.Null(DeviceCapabilityProbe.Probe(Profile(), null, PlaybackLimits.None));
        Assert.Equal(new[] { 1 }, Sorted(DeviceCapabilityProbe.Probe(Profile(), AacAndTrueHd(), null!)!.PlayableAudio));
    }

    [Fact]
    public void TextTheAppTakesIsShowableAndAPictureSubtitleItCannotTakeIsBurnedIn()
    {
        var profile = Profile();
        profile.SubtitleProfiles = new[] { SubtitleRule("ass", SubtitleDeliveryMethod.External), SubtitleRule("pgssub", SubtitleDeliveryMethod.Encode) };

        var probe = Verdicts(profile, WithSubtitles(SubtitleTrack(3, "ass"), SubtitleTrack(4, "pgssub")));

        Assert.Equal(new[] { 3 }, Sorted(probe.ShowableSubtitles));
        Assert.Equal(new[] { 4 }, Sorted(probe.BurnInSubtitles));
    }

    [Fact]
    public void ATextSubtitleJellyfinCanConvertIsShowable()
    {
        var profile = Profile();
        profile.SubtitleProfiles = new[] { SubtitleRule("vtt", SubtitleDeliveryMethod.External) };

        var probe = Verdicts(profile, WithSubtitles(SubtitleTrack(3, "srt"), SubtitleTrack(4, "pgssub")));

        Assert.Equal(new[] { 3 }, Sorted(probe.ShowableSubtitles));
        Assert.Equal(new[] { 4 }, Sorted(probe.BurnInSubtitles));
    }

    [Fact]
    public void AnAssSubtitleIsBurnedInWhenTheAppTakesOnlyVtt()
    {
        // Jellyfin cannot convert ASS or SSA.
        var profile = Profile();
        profile.SubtitleProfiles = new[] { SubtitleRule("vtt", SubtitleDeliveryMethod.External) };

        var probe = Verdicts(profile, WithSubtitles(SubtitleTrack(3, "ass"), SubtitleTrack(4, "srt")));

        Assert.Equal(new[] { 4 }, Sorted(probe.ShowableSubtitles));
        Assert.Equal(new[] { 3 }, Sorted(probe.BurnInSubtitles));
    }

    [Fact]
    public void AnEmbeddedSubtitleAndASeparateSubtitleFileAreShowable()
    {
        var profile = Profile();
        profile.SubtitleProfiles = new[] { SubtitleRule("pgssub", SubtitleDeliveryMethod.Embed), SubtitleRule("srt", SubtitleDeliveryMethod.External) };

        var probe = Verdicts(profile, WithSubtitles(SubtitleTrack(3, "pgssub"), SubtitleTrack(4, "ass"), SubtitleTrack(5, "srt", external: true)));

        Assert.Equal(new[] { 3, 5 }, Sorted(probe.ShowableSubtitles));
        Assert.Equal(new[] { 4 }, Sorted(probe.BurnInSubtitles));
    }

    [Fact]
    public void ADropProfileIsNotOneJellyfinChoosesSoThePictureSubtitleIsBurnedIn()
    {
        // Jellyfin's subtitle choice looks only at Embed, External and Hls profiles, so it never answers Drop.
        var profile = Profile();
        profile.SubtitleProfiles = new[] { SubtitleRule("ass", SubtitleDeliveryMethod.External), SubtitleRule("pgssub", SubtitleDeliveryMethod.Drop) };

        var probe = Verdicts(profile, WithSubtitles(SubtitleTrack(3, "ass"), SubtitleTrack(4, "pgssub")));

        Assert.Equal(new[] { 3 }, Sorted(probe.ShowableSubtitles));
        Assert.Equal(new[] { 4 }, Sorted(probe.BurnInSubtitles));
    }

    [Fact]
    public void EverySubtitleShowableOrNoneShowableIsNeutral()
    {
        var all = Profile();
        all.SubtitleProfiles = new[] { SubtitleRule("ass", SubtitleDeliveryMethod.External), SubtitleRule("srt", SubtitleDeliveryMethod.External) };
        var allProbe = Verdicts(all, WithSubtitles(SubtitleTrack(3, "ass"), SubtitleTrack(4, "srt")));
        var noneProbe = Verdicts(Profile(), WithSubtitles(SubtitleTrack(3, "ass"), SubtitleTrack(4, "pgssub")));

        Assert.Null(allProbe.ShowableSubtitles);
        Assert.Empty(allProbe.BurnInSubtitles);
        Assert.Null(noneProbe.ShowableSubtitles);
        Assert.Equal(new[] { 3, 4 }, Sorted(noneProbe.BurnInSubtitles));
    }

    [Fact]
    public void ASinglePictureSubtitleTheAppCannotTakeIsNeutralButBurnedIn()
    {
        var profile = Profile();
        profile.SubtitleProfiles = new[] { SubtitleRule("ass", SubtitleDeliveryMethod.External) };

        var probe = Verdicts(profile, WithSubtitles(SubtitleTrack(3, "pgssub")));

        Assert.Null(probe.ShowableSubtitles);
        Assert.Equal(new[] { 3 }, Sorted(probe.BurnInSubtitles));
    }

    [Fact]
    public void BothHalvesNeutralGiveNoCapabilities()
    {
        var probe = Verdicts(Profile(container: "mp4"), WithSubtitles(SubtitleTrack(3, "ass"), SubtitleTrack(4, "pgssub")));

        Assert.Null(probe.PlayableAudio);
        Assert.Null(probe.ShowableSubtitles);
        Assert.Null(probe.ToCapabilities());
    }

    [Fact]
    public void WithoutAudioKeepsTheSubtitleVerdicts()
    {
        var profile = Profile();
        profile.SubtitleProfiles = new[] { SubtitleRule("ass", SubtitleDeliveryMethod.External) };
        var probe = Verdicts(profile, WithSubtitles(SubtitleTrack(3, "ass"), SubtitleTrack(4, "pgssub")));
        Assert.Equal(new[] { 1 }, Sorted(probe.PlayableAudio));

        var subtitlesOnly = probe.WithoutAudio();
        var caps = subtitlesOnly.ToCapabilities();

        Assert.Null(subtitlesOnly.PlayableAudio);
        Assert.Equal(new[] { 3 }, Sorted(subtitlesOnly.ShowableSubtitles));
        Assert.Equal(new[] { 4 }, Sorted(subtitlesOnly.BurnInSubtitles));
        Assert.NotNull(caps);
        Assert.Null(caps!.CanDirectPlayAudio);
        Assert.True(caps.CanShowSubtitle!(Selection.Fx.Sub(3, "eng")));
        Assert.False(caps.CanShowSubtitle(Selection.Fx.Sub(4, "eng")));
        Assert.True(probe.ToCapabilities()!.CanDirectPlayAudio!(Selection.Fx.Audio(1, "eng")));
    }

    [Fact]
    public void NoTranscoderSupportAnswersFalseAndImplementsNoJellyfinInterfaceItself()
    {
        var support = NoTranscoderSupport.Instance;

        Assert.False(support.CanEncodeToAudioCodec("aac"));
        Assert.False(support.CanEncodeToSubtitleCodec("srt"));
        Assert.False(support.CanExtractSubtitles("ass"));
        Assert.IsAssignableFrom<NoTranscoderSupport>(support);
        Assert.Same(support, NoTranscoderSupport.Instance);
        Assert.Empty(typeof(NoTranscoderSupport).GetInterfaces());
    }

    private static DeviceProbe Verdicts(DeviceProfile profile, MediaSourceInfo source, PlaybackLimits? limits = null)
    {
        var probe = DeviceCapabilityProbe.Probe(profile, source, limits ?? PlaybackLimits.None);
        Assert.NotNull(probe);
        Assert.Empty(probe!.Failures);
        return probe;
    }

    private static int[]? Sorted(IReadOnlySet<int>? indices) => indices?.Order().ToArray();

    /// <summary>An app that direct-plays one container, video codec and audio codec list, and takes no subtitles.</summary>
    private static DeviceProfile Profile(string container = "mkv", string video = "h264", string audio = "aac") => new()
    {
        Name = "probe test",
        MaxStreamingBitrate = 120_000_000,
        DirectPlayProfiles = new[] { DirectPlay(container, video, audio) },
        TranscodingProfiles = Array.Empty<TranscodingProfile>(),
        ContainerProfiles = Array.Empty<ContainerProfile>(),
        CodecProfiles = Array.Empty<CodecProfile>(),
        SubtitleProfiles = Array.Empty<SubtitleProfile>(),
    };

    private static DirectPlayProfile DirectPlay(string container, string video, string audio)
        => new() { Container = container, Type = DlnaProfileType.Video, VideoCodec = video, AudioCodec = audio };

    private static ProfileCondition Condition(ProfileConditionType type, ProfileConditionValue property, string value) => new(type, property, value);

    private static ContainerProfile ContainerRule(string container, params ProfileCondition[] conditions)
        => new() { Type = DlnaProfileType.Video, Container = container, Conditions = conditions };

    private static CodecProfile VideoRule(string codec, params ProfileCondition[] conditions) => VideoRule(codec, conditions, Array.Empty<ProfileCondition>());

    private static CodecProfile VideoRule(string codec, ProfileCondition[] conditions, params ProfileCondition[] applyConditions)
        => new() { Type = CodecType.Video, Codec = codec, Conditions = conditions, ApplyConditions = applyConditions };

    private static CodecProfile AudioRule(string? codec, params ProfileCondition[] conditions)
        => new() { Type = CodecType.VideoAudio, Codec = codec, Conditions = conditions };

    private static SubtitleProfile SubtitleRule(string format, SubtitleDeliveryMethod method) => new() { Format = format, Method = method };

    /// <summary>English AAC stereo (first) and English TrueHD 7.1 next to an h264 picture.</summary>
    private static MediaSourceInfo AacAndTrueHd(string container = "mkv") => Source(container, VideoTrack(), AudioTrack(1, "aac", 2), AudioTrack(2, "truehd", 8));

    private static MediaSourceInfo WithSubtitles(params MediaStream[] subtitles)
        => Source("mkv", new[] { VideoTrack(), AudioTrack(1, "aac", 2), AudioTrack(2, "truehd", 8) }.Concat(subtitles).ToArray());

    private static MediaSourceInfo Source(string container, params MediaStream[] streams) => new()
    {
        Id = "source",
        Path = "/media/Movie (2044)/Movie (2044)." + container,
        Protocol = MediaProtocol.File,
        Container = container,
        Bitrate = 8_000_000,
        SupportsDirectPlay = true,
        SupportsDirectStream = true,
        SupportsTranscoding = true,
        VideoType = VideoType.VideoFile,
        DefaultAudioStreamIndex = 1,
        DefaultSubtitleStreamIndex = -1,
        MediaStreams = streams.ToList(),
    };

    /// <summary>A 1080p 8-bit h264 picture, High profile level 4.1, SDR unless a transfer is named.</summary>
    private static MediaStream VideoTrack(string? codec = "h264", string profile = "High", double level = 41, string? colorTransfer = null) => new()
    {
        Index = 0,
        Type = MediaStreamType.Video,
        Codec = codec,
        Profile = profile,
        Level = level,
        Width = 1920,
        Height = 1080,
        BitDepth = 8,
        BitRate = 6_000_000,
        AverageFrameRate = 23.976f,
        RealFrameRate = 23.976f,
        ColorTransfer = colorTransfer,
        IsDefault = true,
    };

    private static MediaStream AudioTrack(int index, string? codec, int channels, bool external = false) => new()
    {
        Index = index,
        Type = MediaStreamType.Audio,
        Codec = codec,
        Language = "eng",
        Channels = channels,
        SampleRate = 48000,
        IsDefault = index == 1,
        IsExternal = external,
        Path = external ? "/media/Movie (2044)/Movie (2044).eng.m4a" : null,
    };

    private static MediaStream SubtitleTrack(int index, string? codec, bool external = false) => new()
    {
        Index = index,
        Type = MediaStreamType.Subtitle,
        Codec = codec,
        Language = "eng",
        IsExternal = external,
        SupportsExternalStream = true,
        Path = external ? "/media/Movie (2044)/Movie (2044).eng." + codec : null,
    };

    /// <summary>A stream list whose enumeration fails.</summary>
    private sealed class UnreadableStreams : IReadOnlyList<MediaStream>
    {
        public int Count => 3;

        public MediaStream this[int index] => throw new InvalidOperationException("Test stream failure");

        public IEnumerator<MediaStream> GetEnumerator() => throw new InvalidOperationException("Test stream failure");

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
