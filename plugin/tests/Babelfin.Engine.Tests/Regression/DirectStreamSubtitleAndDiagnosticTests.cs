using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Languages;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Web;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Xunit;
using Fx = Babelfin.Engine.Tests.Selection.Fx;

namespace Babelfin.Engine.Tests.Regression;

public sealed class DirectStreamSubtitleAndDiagnosticTests
{
    [Fact]
    public void DeviceCapabilityProbe_DirectStreamOnlyProfile_EvaluatesPlayableAudioWhenCopyAllowed()
    {
        var profile = new DeviceProfile
        {
            DirectPlayProfiles = new[]
            {
                new DirectPlayProfile { Container = "mp4", Type = DlnaProfileType.Video, VideoCodec = "h264", AudioCodec = "aac" },
            },
            TranscodingProfiles = new[]
            {
                new TranscodingProfile
                {
                    Container = "ts",
                    Type = DlnaProfileType.Video,
                    VideoCodec = "h264",
                    AudioCodec = "aac,ac3",
                    Protocol = MediaStreamProtocol.hls,
                    Context = EncodingContext.Streaming,
                },
            },
        };

        var source = new MediaSourceInfo
        {
            Id = "src1",
            Path = "/media/Movie (2024)/Movie (2024).mkv",
            Protocol = MediaProtocol.File,
            Container = "mkv",
            Bitrate = 8_000_000,
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264", Width = 1920, Height = 1080 },
                new() { Index = 1, Type = MediaStreamType.Audio, Codec = "truehd", Channels = 8, Language = "ja" },
                new() { Index = 2, Type = MediaStreamType.Audio, Codec = "aac", Channels = 2, Language = "ja" },
            },
        };

        var directStreamLimits = new PlaybackLimits(DirectPlayDisabled: false, MaxStreamingBitrate: 200_000_000, DirectStreamDisabled: false);
        Assert.False(DeviceCapabilityProbe.SourceCanDirectPlay(profile, source, directStreamLimits));
        Assert.True(DeviceCapabilityProbe.SourceCanDirectStream(profile, source, directStreamLimits));

        var probe = DeviceCapabilityProbe.Probe(profile, source, directStreamLimits);
        Assert.NotNull(probe);
        Assert.NotNull(probe!.PlayableAudio);
        Assert.Equal(new[] { 2 }, probe.PlayableAudio!.OrderBy(i => i).ToArray());

        var directPlayDisabledLimits = new PlaybackLimits(DirectPlayDisabled: true, MaxStreamingBitrate: 200_000_000, DirectStreamDisabled: false);
        Assert.False(DeviceCapabilityProbe.SourceCanDirectPlay(profile, source, directPlayDisabledLimits));
        Assert.True(DeviceCapabilityProbe.SourceCanDirectStream(profile, source, directPlayDisabledLimits));
        Assert.Equal(new[] { 2 }, DeviceCapabilityProbe.Probe(profile, source, directPlayDisabledLimits)!.PlayableAudio!.OrderBy(i => i).ToArray());

        var directPlayOnlyLimits = new PlaybackLimits(DirectPlayDisabled: false, MaxStreamingBitrate: 200_000_000, DirectStreamDisabled: true);
        Assert.False(DeviceCapabilityProbe.SourceCanDirectStream(profile, source, directPlayOnlyLimits));
        Assert.Null(DeviceCapabilityProbe.PlayableAudio(profile, source, directPlayOnlyLimits));
        Assert.Null(DeviceCapabilityProbe.Probe(profile, source, directPlayOnlyLimits)?.PlayableAudio);
    }

    [Theory]
    [InlineData("/media/The Film (2020)/The Film (2020).mkv", "/media/The Film (2020)/Subs/2_English.srt", "en", SubtitleKind.Full)]
    [InlineData("/media/The Film (2020)/The Film (2020).mkv", "/media/The Film (2020)/Subtitles/English_SDH.srt", "en", SubtitleKind.Sdh)]
    [InlineData("/media/The Film (2020)/The Film (2020).mkv", "/media/The Film (2020)/Subs/The Film (2020)/3_Portuguese (BR)_Forced.srt", "pt-BR", SubtitleKind.Partial)]
    [InlineData("/media/French Connection (1971)/French Connection (1971).mkv", "/media/French Connection (1971)/Subs/English.srt", "en", SubtitleKind.Full)]
    [InlineData("Film.mkv", "Subs/2_English.srt", "en", SubtitleKind.Full)]
    public void StreamMapper_ExternalSubfolderSubtitles_ResolveExpectedLanguageAndKind(
        string mediaPath,
        string subtitlePath,
        string expectedLanguage,
        SubtitleKind expectedKind)
    {
        var stream = new MediaStream
        {
            Index = 4,
            Type = MediaStreamType.Subtitle,
            IsExternal = true,
            Path = subtitlePath,
            Codec = "subrip",
        };

        var track = StreamMapper.Map(stream, mediaPath);
        Assert.NotNull(track.FileName);
        var classified = Fx.Classifier.Classify(track);
        Assert.Equal(expectedLanguage, classified.Language?.Code);
        Assert.Equal(expectedKind, classified.SubtitleKind);
    }

    [Fact]
    public void StreamMapper_MovieStemAndUnrelatedDirectories_DoNotLeakMovieLanguageIntoClassification()
    {
        var stemSub = new MediaStream
        {
            Index = 3,
            Type = MediaStreamType.Subtitle,
            IsExternal = true,
            Path = "/media/Japanese Story (2003)/Japanese Story (2003).srt",
            Codec = "subrip",
        };
        var stemTrack = StreamMapper.Map(stemSub, "/media/Japanese Story (2003)/Japanese Story (2003).mkv");
        Assert.Equal(".srt", stemTrack.FileName);
        Assert.Null(Fx.Classifier.Classify(stemTrack).Language);

        var otherSub = new MediaStream
        {
            Index = 3,
            Type = MediaStreamType.Subtitle,
            IsExternal = true,
            Path = "/media/Other Movie (2000)/Subs/English.srt",
            Codec = "subrip",
        };
        var otherTrack = StreamMapper.Map(otherSub, "/media/The Film (2020)/The Film (2020).mkv");
        Assert.Null(otherTrack.FileName);
        Assert.Null(Fx.Classifier.Classify(otherTrack).Language);
    }

    [Theory]
    [InlineData("Movie.SD.1080p.srt", null)]
    [InlineData("Movie.UK.BluRay.srt", null)]
    [InlineData("Movie.SE.WEB-DL.srt", null)]
    [InlineData("Movie.en.2024.1080p.WEB-DL.HD.srt", null)]
    [InlineData("Movie.en.sdh.forced.srt", "en")]
    [InlineData("Movie.ja.songs.ass", "ja")]
    [InlineData("Movie.uk.forced.srt", "uk")]
    public void LanguageTable_FromFileName_StopsAtFirstNonFlagToken(string fileName, string? expectedCode)
    {
        var resolved = LanguageTable.Default.ResolveWithHints(null, null, fileName);
        Assert.Equal(expectedCode, resolved?.Code);
    }

    [Theory]
    [InlineData("日本語", "ja")]
    [InlineData("简体中文", "zh-Hans")]
    [InlineData("繁體中文", "zh-Hant")]
    [InlineData("中文", "zh")]
    [InlineData("한국어", "ko")]
    [InlineData("简体中文 / 繁體中文", "zh")]
    public void LanguageTable_FromTitle_RecognizesCjkNamesAndPreservesConflictNeutrality(string title, string expectedCode)
    {
        var resolved = LanguageTable.Default.ResolveWithHints(null, title, null);
        Assert.Equal(expectedCode, resolved?.Code);
    }

    [Fact]
    public void BabelfinController_AdminStatus_IncludesJellyfinVersionAndContractProblems()
    {
        var user = ApiSafetyHost.Person();
        var store = new FakePersonStore();
        store.Save(new PersonSettings { UserId = user.Id });
        var library = CallProxy.Create<ILibraryManager>().Proxy;
        var sources = CallProxy.Create<IMediaSourceManager>().Proxy;

        var controller = new BabelfinController(
            library,
            ApiSafetyHost.Users(user),
            sources,
            new DecoratorStats(),
            new HostSettings(),
            new ConfigurationBuilder().Build(),
            store,
            new FakeLibraryFacts())
        {
            ControllerContext = ApiSafetyHost.Admin(store).ControllerContext,
        };

        var result = Assert.IsType<OkObjectResult>(controller.AdminStatus());
        var payload = JsonSerializer.SerializeToElement(result.Value);
        var expectedJellyfin = typeof(ILibraryManager).Assembly.GetName().Version?.ToString() ?? "unknown";

        Assert.Equal(expectedJellyfin, payload.GetProperty("jellyfinVersion").GetString());
        Assert.False(string.IsNullOrWhiteSpace(payload.GetProperty("version").GetString()));
        Assert.Equal(JsonValueKind.Array, payload.GetProperty("contractProblems").ValueKind);
    }

    [Fact]
    public async Task LazyTrackDecider_ConcurrentWaitingCaller_ObservesResolvedInstanceInsideLock()
    {
        using var enteredResolve = new ManualResetEventSlim(false);
        using var allowResolveFinish = new ManualResetEventSlim(false);
        var resolves = 0;
        var inner = CallProxy.Create<ITrackDecider>().Proxy;
        var services = CallProxy.Create<IServiceProvider>((_, _) =>
        {
            Interlocked.Increment(ref resolves);
            enteredResolve.Set();
            Assert.True(allowResolveFinish.Wait(TimeSpan.FromSeconds(5)));
            return inner;
        }).Proxy;

        var lazy = new LazyTrackDecider(services);
        var item = new MediaBrowser.Controller.Entities.Movies.Movie();
        var source = new MediaSourceInfo { Id = "src1", MediaStreams = new List<MediaStream>() };
        var user = ApiSafetyHost.Person();

        var first = Task.Run(() => lazy.Decide(item, source, user));
        Assert.True(enteredResolve.Wait(TimeSpan.FromSeconds(5)));
        // Second thread passes outer `inner is null` check while first thread holds `_gate`.
        var second = Task.Run(() => lazy.Decide(item, source, user));
        Thread.Sleep(25);
        allowResolveFinish.Set();

        await Task.WhenAll(first, second);
        Assert.Equal(1, resolves);
        Assert.True(lazy.IsResolved);
    }
}
