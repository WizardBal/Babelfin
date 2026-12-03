using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Playback;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// Preferring tracks the app can play, from end to end: the real decider and capability probe behind Babelfin's media-source proxy,
/// the PlaybackInfo filter in front of them, and Jellyfin's real <see cref="StreamBuilder"/> deciding how the app plays what was
/// chosen. The file has audio 1 English AAC stereo, audio 2 English TrueHD 7.1 (default-flagged, Jellyfin's own choice) and one English
/// subtitle track; the app direct-plays Matroska with h264 and AAC and converts everything else. The person has Babelfin's defaults with
/// English as their language and first in their audio order: without the app's limits the TrueHD track wins on channels, and this app
/// would have it converted; for the app the AAC track wins, which it plays as it is.
/// </summary>
[Collection(ProcessGlobalsCollection.Name)]
public sealed class DeviceEndToEndTests : IDisposable
{
    private const string SourceId = "source";
    private const string Client = "Jellyfin Web";
    private const string DeviceId = "device";
    private const string CheckedAtPlayback = "checked against the app when playback starts";
    private const string RewriteEnding = ", a track this app can play without converting";

    // The bitrate the app allows and asks for; the file's is far below it, so the bitrate never rules direct play out here.
    private const int MaxBitrate = 120_000_000;

    private static readonly DateTime T0 = new(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc);

    private readonly LocalStorageTestHost _host = new();
    private readonly Plugin _plugin;
    private readonly User _user = new("Device end-to-end test", "Default", "Default") { Id = Ids.Person };
    private readonly Movie _item = new() { Id = Guid.NewGuid(), Name = "Device Test" };
    private readonly ResolvedProfileResult _resolved = EnglishFirst();
    private readonly DecoratorStats _stats;
    private readonly IMediaSourceManager _manager;
    private readonly PlayRegistry _registry;
    private readonly TrackChangeRecorder _recorder;
    private readonly ListActivityLog _activity = new();
    private readonly StorageTestLogger<PlaybackInfoFilter> _log = new();
    private readonly ConcurrentQueue<(int? Audio, int? Subtitle)> _writes = new();
    private DateTime _now = T0;

    // Jellyfin's own audio and subtitle for the file: its defaults, unless a test has it remember other tracks for the person.
    private int _jellyfinAudio = 2;
    private int _jellyfinSubtitle = -1;

    public DeviceEndToEndTests()
    {
        _plugin = _host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion });
        PlaybackInfoFilter.ResetForTests();
        _stats = new DecoratorStats(() => _now);
        _registry = new PlayRegistry(() => _now);
        var resolver = CallProxy.Create<IProfileResolver>((method, _) => method.Name == nameof(IProfileResolver.Resolve) ? _resolved : null).Proxy;
        _recorder = new TrackChangeRecorder(resolver, new FakePersonStore(), _activity, NullLogger<TrackChangeRecorder>.Instance);
        var inner = CallProxy.Create<IMediaSourceManager>((method, _) => method.Name switch
        {
            // A new source for every call, as Jellyfin makes them, so Babelfin's earlier choice never becomes Jellyfin's own.
            nameof(IMediaSourceManager.GetStaticMediaSources) => new List<MediaSourceInfo> { Source(_jellyfinAudio, _jellyfinSubtitle) },
            nameof(IMediaSourceManager.GetPlaybackMediaSources) => Task.FromResult<IReadOnlyList<MediaSourceInfo>>(new[] { Source(_jellyfinAudio, _jellyfinSubtitle) }),
            _ => null,
        }).Proxy;

        // The real decider with the real probe: nothing between the app's profile and the choice is a stand-in.
        var decider = new EngineTrackDecider(resolver, NullLogger<EngineTrackDecider>.Instance, null, _stats);
        _manager = BabelfinMediaSourceProxy.Create(inner, decider, _stats, NullLogger.Instance);
    }

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task TheAppsScopePinsTheTrackItCanPlayAndJellyfinDirectPlaysIt()
    {
        var app = App();
        MediaSourceInfo forApp;
        using (PlaybackDevice.Open(app, PlaybackLimits.None, _item.Id, null))
        {
            forApp = await PlaybackSource();
        }

        var withoutScope = await PlaybackSource();

        // For the app: the AAC track, pinned with the User flag, so StreamBuilder keeps it although the request names no index.
        Assert.Equal(1, forApp.DefaultAudioStreamIndex);
        Assert.Equal(AudioIndexSource.User, forApp.DefaultAudioIndexSource);
        Assert.Equal(2, _stats.DecisionFor(forApp)!.Decision!.DeviceFree!.AudioIndex);
        var played = Build(forApp, app);
        Assert.Equal(PlayMethod.DirectPlay, played.PlayMethod);
        Assert.Equal(1, played.AudioStreamIndex);

        // Outside it: the TrueHD track, which this app gets only by converting it.
        Assert.Equal(2, withoutScope.DefaultAudioStreamIndex);
        Assert.Equal(AudioIndexSource.User, withoutScope.DefaultAudioIndexSource);
        var converted = Build(withoutScope, app);
        Assert.Equal(PlayMethod.Transcode, converted.PlayMethod);
        Assert.Equal(2, converted.AudioStreamIndex);
    }

    [Fact]
    public async Task ADetailsPageRequestForTheDeviceFreeTrackIsRewrittenAndDirectPlayed()
    {
        var app = App();

        // The details page was fetched outside any PlaybackInfo request: its picker shows the TrueHD track, and jellyfin-web asks for it.
        _now = T0.AddSeconds(-20);
        var page = Assert.Single(_manager.GetStaticMediaSources(_item, true, _user));
        _stats.RecordResponse(_user.Id, page, DeviceId, Client);
        _now = T0;
        Assert.Equal(2, page.DefaultAudioStreamIndex);

        var (context, played) = await Request(app, audio: 2);

        var body = Assert.IsType<Body>(context.ActionArguments["playbackInfoDto"]);
        Assert.Equal(1, context.ActionArguments["audioStreamIndex"]);
        Assert.Equal(1, body.AudioStreamIndex);
        Assert.Equal(1, played.DefaultAudioStreamIndex);
        var play = _registry.Get("session")!;
        Assert.Equal(1, play.ExpectedAudio);
        Assert.False(play.Trusted);
        Assert.False(play.ManualChanged);
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Information && e.Message.EndsWith(RewriteEnding, StringComparison.Ordinal));

        // Jellyfin's action plays the request's index (the query's, else the body's): the AAC track, as it is.
        var requested = context.ActionArguments.TryGetValue("audioStreamIndex", out var query) ? (int?)query : body.AudioStreamIndex;
        var info = Build(played, app, requested);
        Assert.Equal(PlayMethod.DirectPlay, info.PlayMethod);
        Assert.Equal(1, info.AudioStreamIndex);

        // As asked, the app would have had the TrueHD track converted.
        Assert.Equal(PlayMethod.Transcode, Build(played, app, 2).PlayMethod);
    }

    [Fact]
    public async Task APictureTheAppCannotPlayLeavesTheChoiceAsItIs()
    {
        // The app plays h264 up to level 4.0 and the file's is 4.1: Jellyfin converts the file whichever audio track is pinned.
        var app = App(new CodecProfile
        {
            Type = CodecType.Video,
            Codec = "h264",
            Conditions = new[] { new ProfileCondition(ProfileConditionType.LessThanEqual, ProfileConditionValue.VideoLevel, "40") },
        });
        MediaSourceInfo forApp;
        using (PlaybackDevice.Open(app, PlaybackLimits.None, _item.Id, null))
        {
            forApp = await PlaybackSource();
        }

        var withoutScope = await PlaybackSource();

        foreach (var source in new[] { forApp, withoutScope })
        {
            Assert.Equal(2, source.DefaultAudioStreamIndex);
            Assert.Null(_stats.DecisionFor(source)!.Decision!.DeviceFree);
            var info = Build(source, app);
            Assert.Equal(PlayMethod.Transcode, info.PlayMethod);
            Assert.Equal(2, info.AudioStreamIndex);
        }

        // The AAC track would be converted too, so giving up the TrueHD track would have gained nothing.
        Assert.Equal(PlayMethod.Transcode, Build(forApp, app, 1).PlayMethod);
    }

    [Fact]
    public async Task WithTheDefaultSubtitleSettingTheSubtitlesStayJellyfinsAndCompatibilityModeWritesTheDeviceFreeAudio()
    {
        // Babelfin's defaults leave the subtitles to the video while the audio is understood, and Jellyfin's own audio is the
        // TrueHD track, the choice without the app's limits.
        Assert.Equal(SubtitleWant.VideoDefault, _resolved.Profile.WhenAudioUnderstood);
        _plugin.Configuration.CompatibilityMode = true;
        _user.RememberAudioSelections = true;
        _user.RememberSubtitleSelections = true;

        var (_, played) = await Request(App(), audio: null);

        var decision = _stats.DecisionFor(played)!.Decision!;
        Assert.Equal(1, decision.AudioIndex);
        Assert.Null(decision.SubtitleIndex);
        Assert.True(decision.Engine!.SubtitlesLeftToVideo);
        var free = Assert.IsType<TrackDecision>(decision.DeviceFree);
        Assert.Equal(2, free.AudioIndex);
        Assert.Null(free.SubtitleIndex);
        Assert.True(free.Engine!.SubtitlesLeftToVideo);
        Assert.Equal(1, played.DefaultAudioStreamIndex);
        Assert.Equal(-1, played.DefaultSubtitleStreamIndex);
        var play = _registry.Get("session")!;
        Assert.Equal(1, play.ExpectedAudio);
        Assert.Null(play.ExpectedSubtitle);

        // Jellyfin remembers one selection per person and item, for every app: the audio without the app's limits, and no subtitle.
        Assert.True(SpinWait.SpinUntil(() => !_writes.IsEmpty, TimeSpan.FromSeconds(10)));
        await Task.Yield();
        Assert.Equal(((int?)2, (int?)null), Assert.Single(_writes));
    }

    [Fact]
    public void ADeviceFreeViewNotesThatTheAppIsCheckedWhenPlaybackStarts()
    {
        var page = Assert.Single(_manager.GetStaticMediaSources(_item, true, _user));

        Assert.Equal(2, page.DefaultAudioStreamIndex);
        var decision = _stats.DecisionFor(page)!.Decision!;
        Assert.Contains(decision.Engine!.Trace, l => l.Code == TraceCodes.AudioTieBreakDeviceUnchecked && l.TrackIndex == 2);
        Assert.Contains(CheckedAtPlayback, decision.Explanation, StringComparison.Ordinal);

        _plugin.Configuration.PreferPlayableTracks = false;
        var off = Assert.Single(_manager.GetStaticMediaSources(_item, true, _user));

        Assert.Equal(2, off.DefaultAudioStreamIndex);
        var offDecision = _stats.DecisionFor(off)!.Decision!;
        Assert.DoesNotContain(offDecision.Engine!.Trace, l => l.Code == TraceCodes.AudioTieBreakDeviceUnchecked);
        Assert.DoesNotContain(CheckedAtPlayback, offDecision.Explanation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JellyfinRememberingTheAppsTrackLeavesTheSubtitlesToTheVideoWithAndWithoutTheApp()
    {
        // The person keeps Jellyfin's own "remember audio selections" on, and after a play on the AAC track Jellyfin's audio for the file
        // is that track; the subtitle Jellyfin remembered for them is shown. Babelfin's defaults leave the subtitles to the video while
        // the audio is understood.
        Assert.Equal(SubtitleWant.VideoDefault, _resolved.Profile.WhenAudioUnderstood);
        _user.RememberAudioSelections = true;
        _jellyfinAudio = 1;
        _jellyfinSubtitle = 3;

        var page = Assert.Single(_manager.GetStaticMediaSources(_item, true, _user));
        MediaSourceInfo forApp;
        using (PlaybackDevice.Open(App(), PlaybackLimits.None, _item.Id, null))
        {
            forApp = await PlaybackSource();
        }

        // Without the app: the TrueHD track, and Jellyfin's remembered subtitle stays.
        var free = _stats.DecisionFor(page)!.Decision!;
        Assert.Equal(2, free.AudioIndex);
        Assert.Null(free.DeviceFree);
        LeftToTheVideo(free);
        Assert.Equal(2, page.DefaultAudioStreamIndex);
        Assert.Equal(3, page.DefaultSubtitleStreamIndex);

        // For the app: the AAC track, carrying the TrueHD one; the subtitles are left to the video in both.
        var aware = _stats.DecisionFor(forApp)!.Decision!;
        Assert.Equal(1, aware.AudioIndex);
        LeftToTheVideo(aware);
        var carried = Assert.IsType<TrackDecision>(aware.DeviceFree);
        Assert.Equal(2, carried.AudioIndex);
        LeftToTheVideo(carried);
        Assert.Equal(1, forApp.DefaultAudioStreamIndex);
        Assert.Equal(3, forApp.DefaultSubtitleStreamIndex);

        static void LeftToTheVideo(TrackDecision decision)
        {
            Assert.Null(decision.SubtitleIndex);
            Assert.True(decision.Engine!.SubtitlesLeftToVideo);
            Assert.Equal(3, decision.Engine.SubtitleIndex);
        }
    }

    /// <summary>Calls Jellyfin's StreamBuilder as MediaInfoHelper.SetDeviceSpecificData does for this app: direct stream off, as Jellyfin
    /// turns it off for every request that does not force it. A null audio index means the request named none.</summary>
    private static StreamInfo Build(MediaSourceInfo source, DeviceProfile profile, int? audio = null)
    {
        var transcoder = CallProxy.Create<ITranscoderSupport>((method, _) => method.ReturnType == typeof(bool) ? true : null).Proxy;
        var builder = new StreamBuilder(transcoder, NullLogger.Instance);
        var info = builder.GetOptimalVideoStream(new MediaOptions
        {
            ItemId = Guid.NewGuid(),
            MediaSourceId = source.Id,
            MediaSources = new[] { source },
            Profile = profile,
            DeviceId = DeviceId,
            MaxBitrate = MaxBitrate,
            AllowVideoStreamCopy = true,
            AllowAudioStreamCopy = true,
            EnableDirectPlay = true,
            EnableDirectStream = false,
            AudioStreamIndex = audio,
        });
        return Assert.IsType<StreamInfo>(info);
    }

    /// <summary>Direct play of Matroska with h264 and AAC (no TrueHD), and HLS for everything else; SRT as a separate file.</summary>
    private static DeviceProfile App(params CodecProfile[] codecs) => new()
    {
        Name = "Test app",
        MaxStreamingBitrate = MaxBitrate,
        DirectPlayProfiles = new[]
        {
            new DirectPlayProfile { Container = "mkv", Type = DlnaProfileType.Video, VideoCodec = "h264", AudioCodec = "aac" },
        },
        TranscodingProfiles = new[]
        {
            new TranscodingProfile { Container = "ts", Type = DlnaProfileType.Video, VideoCodec = "h264", AudioCodec = "aac", Protocol = MediaStreamProtocol.hls, Context = EncodingContext.Streaming },
        },
        SubtitleProfiles = new[] { new SubtitleProfile { Format = "srt", Method = SubtitleDeliveryMethod.External } },
        CodecProfiles = codecs,
        ContainerProfiles = Array.Empty<ContainerProfile>(),
    };

    /// <summary>The file as Jellyfin's own defaults leave it: the default-flagged TrueHD track chosen, subtitles off; or with the tracks
    /// Jellyfin remembered for the person.</summary>
    private static MediaSourceInfo Source(int jellyfinAudio = 2, int jellyfinSubtitle = -1) => new()
    {
        Id = SourceId,
        Path = "/media/Device Test (2044)/Device Test (2044).mkv",
        Protocol = MediaProtocol.File,
        Container = "mkv",
        RunTimeTicks = TimeSpan.FromMinutes(2).Ticks,
        Bitrate = 8_000_000,
        SupportsDirectPlay = true,
        SupportsDirectStream = true,
        SupportsTranscoding = true,
        VideoType = VideoType.VideoFile,
        DefaultAudioStreamIndex = jellyfinAudio,
        DefaultSubtitleStreamIndex = jellyfinSubtitle,
        DefaultAudioIndexSource = AudioIndexSource.Default,
        MediaStreams = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264", Width = 1920, Height = 1080, BitRate = 6_000_000, IsDefault = true, Profile = "High", Level = 41, BitDepth = 8, PixelFormat = "yuv420p", AverageFrameRate = 23.976f, RealFrameRate = 23.976f, IsAVC = true },
            new() { Index = 1, Type = MediaStreamType.Audio, Codec = "aac", Language = "eng", Channels = 2, ChannelLayout = "stereo", BitRate = 256_000, SampleRate = 48000 },
            new() { Index = 2, Type = MediaStreamType.Audio, Codec = "truehd", Language = "eng", Channels = 8, ChannelLayout = "7.1", BitRate = 4_000_000, SampleRate = 48000, IsDefault = true },
            new() { Index = 3, Type = MediaStreamType.Subtitle, Codec = "subrip", Language = "eng", SupportsExternalStream = true },
        },
    };

    // Babelfin's defaults, as the resolver makes them, for a person whose language is English and whose audio order starts with it.
    // Without an audio order of their own Babelfin's defaults leave the audio to the video, where the app's limits change nothing.
    private static ResolvedProfileResult EnglishFirst()
    {
        var person = Ctx.Person();
        person.Everyday.AudioChain = Ctx.Chain(Ctx.Lang("en"));
        return Ctx.Resolve(person, null, Ctx.Movie(original: "ja"));
    }

    private async Task<MediaSourceInfo> PlaybackSource()
        => Assert.Single(await _manager.GetPlaybackMediaSources(_item, _user, true, true, CancellationToken.None));

    /// <summary>One PlaybackInfo request from jellyfin-web, with the app's profile in the body and the index, if any, in the body too.
    /// The action fetches the playback sources after an await, as Jellyfin's does; the source it played is returned.</summary>
    private async Task<(ActionExecutingContext Context, MediaSourceInfo Played)> Request(DeviceProfile profile, int? audio)
    {
        var claims = new List<Claim>
        {
            new(ClaimsHelper.UserIdClaim, _user.Id.ToString()), new(ClaimsHelper.ClientClaim, Client), new(ClaimsHelper.DeviceIdClaim, DeviceId),
        };
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
        var action = new ActionContext(http, new RouteData(), new ControllerActionDescriptor { ControllerName = "MediaInfo", ActionName = "GetPostedPlaybackInfo" }, new ModelStateDictionary());
        var args = new Dictionary<string, object?>
        {
            ["itemId"] = _item.Id,
            ["playbackInfoDto"] = new Body { AudioStreamIndex = audio, DeviceProfile = profile, MaxStreamingBitrate = MaxBitrate },
        };
        var context = new ActionExecutingContext(action, new List<IFilterMetadata>(), args, new object());
        var users = CallProxy.Create<IUserManager>((method, _) => method.Name == nameof(IUserManager.GetUserById) ? _user : null).Proxy;
        var library = CallProxy.Create<ILibraryManager>((method, _) => method.Name == nameof(ILibraryManager.GetItemById) ? _item : null).Proxy;
        var sessions = CallProxy.Create<ISessionManager>((method, _) => method.Name == "get_Sessions"
            ? new[] { new SessionInfo(null!, NullLogger.Instance) { Id = "session", DeviceId = DeviceId, Client = Client, UserId = _user.Id } }
            : null).Proxy;
        var compatibility = CallProxy.Create<ICompatibilityWriter>((method, written) =>
        {
            if (method.Name == nameof(ICompatibilityWriter.WriteAsync)) _writes.Enqueue(((int?)written[2], (int?)written[3]));
            return null;
        }).Proxy;
        var filter = new PlaybackInfoFilter(users, library, _manager, _stats, _registry, _recorder, sessions, _activity, compatibility, _log);

        MediaSourceInfo? played = null;
        await filter.OnActionExecutionAsync(context, async () =>
        {
            await Task.Yield();
            played = await PlaybackSource();
            return new ActionExecutedContext(action, new List<IFilterMetadata>(), new object());
        });
        return (context, Assert.IsType<MediaSourceInfo>(played));
    }

    /// <summary>Shaped like Jellyfin's PlaybackInfoDto, as far as Babelfin reads it.</summary>
    public sealed class Body
    {
        public Guid? UserId { get; set; }

        public int? AudioStreamIndex { get; set; }

        public int? SubtitleStreamIndex { get; set; }

        public string? MediaSourceId { get; set; }

        public DeviceProfile? DeviceProfile { get; set; }

        public int? MaxStreamingBitrate { get; set; }

        public bool? EnableDirectPlay { get; set; }
    }
}
