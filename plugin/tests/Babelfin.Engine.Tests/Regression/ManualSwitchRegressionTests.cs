using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Selection;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Playback;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Fx = Babelfin.Engine.Tests.Selection.Fx;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// Regression tests protecting legitimate manual track switches (pre-play dropdown changes,
/// explicit pre-play and in-player subtitles OFF, settle-period persistence vs revert, and memory scopes) (R3).
/// </summary>
[Collection(ProcessGlobalsCollection.Name)]
public sealed class ManualSwitchRegressionTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 15, 19, 0, 0, DateTimeKind.Utc);
    private readonly LocalStorageTestHost _host = new();

    public void Dispose() => _host.Dispose();

    private static MediaSourceInfo StandardSource(int defaultAudio = 2, int defaultSub = 4) => new()
    {
        Id = "manual-reg-source",
        Path = "/media/Anime/Skyward Lantern Voyage/S01E01.mkv",
        DefaultAudioStreamIndex = defaultAudio,
        DefaultSubtitleStreamIndex = defaultSub,
        MediaStreams = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
            new() { Index = 1, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2, IsDefault = true },
            new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "srt", Title = "Signs & Songs", IsForced = true },
            new() { Index = 4, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "srt", Title = "Full Dialogue" },
            new() { Index = 5, Type = MediaStreamType.Audio, Language = "fre", Codec = "aac", Channels = 2 },
        },
    };

    private sealed class ManualFixture
    {
        internal DateTime Now = T0;
        internal readonly PluginConfiguration Config;
        internal readonly User User = new("Viewer", "Default", "Default") { Id = Ids.Person };
        internal readonly Episode Ep1 = new() { Id = Ids.Item, SeriesId = Ids.Series, SeasonId = Ids.Season, Name = "Episode 1", SeriesName = "Skyward Lantern Voyage", SeasonName = "Season 1" };
        internal readonly Episode Ep2 = new() { Id = Guid.NewGuid(), SeriesId = Ids.Series, SeasonId = Ids.Season, Name = "Episode 2", SeriesName = "Skyward Lantern Voyage", SeasonName = "Season 1" };
        internal readonly Episode Season2Ep1 = new() { Id = Guid.NewGuid(), SeriesId = Ids.Series, SeasonId = Guid.NewGuid(), Name = "S02E01", SeriesName = "Skyward Lantern Voyage", SeasonName = "Season 2" };
        internal readonly FakePersonStore Store = new();
        internal readonly PlayRegistry Registry;
        internal readonly DecoratorStats Stats;
        internal readonly ListActivityLog Activity = new();
        internal readonly List<GeneralCommand> Commands = new();
        internal readonly SessionInfo Session;
        internal readonly TrackChangeRecorder Recorder;
        internal readonly PlaybackInfoFilter Filter;
        internal readonly PlaybackMonitor Monitor;

        internal ManualFixture(LocalStorageTestHost host, MemoryScope memoryScope = MemoryScope.RestOfShow)
        {
            Config = new PluginConfiguration
            {
                ConfigVersion = PluginConfiguration.CurrentVersion,
                CorrectAfterStart = CorrectAfterStartMode.Auto,
            };
            host.CreatePlugin(Config);

            var person = Ctx.Person(new[] { "en" }, new[] { "en" });
            person.Everyday.Memory = memoryScope;
            person.Everyday.AudioChain = Ctx.Chain(Ctx.Lang("ja"), Ctx.Step(AudioStepKind.FileDefault));
            person.Everyday.WhenAudioNotUnderstood = SubtitleWant.Full;
            person.Everyday.WhenAudioUnderstood = SubtitleWant.PartialOnly;
            Store.Save(person);

            Registry = new PlayRegistry(() => Now);
            Stats = new DecoratorStats(() => Now);

            var resolver = CallProxy.Create<IProfileResolver>((method, args) =>
            {
                if (method.Name != nameof(IProfileResolver.Resolve))
                {
                    return null;
                }

                var item = args.OfType<BaseItem>().FirstOrDefault() as Episode ?? Ep1;
                var context = new ItemContext(
                    item.Id,
                    item.Name,
                    ContentKind.Episode,
                    item.SeasonId,
                    item.SeriesId,
                    item.SeriesName,
                    Array.Empty<Guid>(),
                    Array.Empty<string>(),
                    new[] { Ids.Anime },
                    "Anime",
                    new[] { "Anime" },
                    Array.Empty<string>(),
                    Array.Empty<string>(),
                    Array.Empty<string>(),
                    "ja",
                    "Jellyfin Web",
                    null);
                return Ctx.Resolve(Store.TryGet(User.Id)!, Config, context);
            }).Proxy;

            Recorder = new TrackChangeRecorder(resolver, Store, Activity, NullLogger<TrackChangeRecorder>.Instance);

            var sources = CallProxy.Create<IMediaSourceManager>((method, args) =>
            {
                if (method.Name != nameof(IMediaSourceManager.GetStaticMediaSources))
                {
                    return null;
                }

                var item = args.OfType<BaseItem>().Single();
                var src = StandardSource(2, 4);
                Stats.Record(User.Id, item.Id, src.Id, new DecisionRecord(Now, 1, 3, new TrackDecision(2, 4, Array.Empty<string>()), DecisionOutcome.Applied), src);
                return new[] { src };
            }).Proxy;

            var users = CallProxy.Create<IUserManager>((m, _) => m.Name == nameof(IUserManager.GetUserById) ? User : null).Proxy;
            var library = CallProxy.Create<ILibraryManager>((m, a) =>
            {
                if (m.Name != nameof(ILibraryManager.GetItemById) || a[0] is not Guid id)
                {
                    return null;
                }

                if (id == Ep1.Id) return Ep1;
                if (id == Ep2.Id) return Ep2;
                if (id == Season2Ep1.Id) return Season2Ep1;
                return null;
            }).Proxy;

            Session = new SessionInfo(null!, NullLogger.Instance)
            {
                Id = "web-session-1",
                UserId = User.Id,
                DeviceId = "web-device-1",
                Client = "Jellyfin Web",
                Capabilities = new ClientCapabilities
                {
                    SupportedCommands = new[] { GeneralCommandType.SetAudioStreamIndex, GeneralCommandType.SetSubtitleStreamIndex },
                },
                PlayState = new PlayerStateInfo { MediaSourceId = "manual-reg-source" },
            };

            var sessions = CallProxy.Create<ISessionManager>((m, a) =>
            {
                if (m.Name == "get_Sessions") return new[] { Session };
                if (m.Name == nameof(ISessionManager.SendGeneralCommand)) Commands.Add(a.OfType<GeneralCommand>().Single());
                return null;
            }).Proxy;

            Filter = new PlaybackInfoFilter(
                users,
                library,
                sources,
                Stats,
                Registry,
                Recorder,
                sessions,
                Activity,
                CallProxy.Create<ICompatibilityWriter>().Proxy,
                NullLogger<PlaybackInfoFilter>.Instance);
            Monitor = new PlaybackMonitor(sessions, Registry, Recorder, sources, users, library, Activity, NullLogger<PlaybackMonitor>.Instance, Stats);
        }

        internal void ServePicker(Episode item, int audio = 2, int subtitle = 4)
        {
            var src = StandardSource(audio, subtitle);
            Stats.Record(User.Id, item.Id, src.Id, new DecisionRecord(Now, 1, 3, new TrackDecision(audio, subtitle, Array.Empty<string>()), DecisionOutcome.Applied), src);
            Stats.RecordResponse(User.Id, src, Session.DeviceId, Session.Client);
        }

        internal async Task<ActionExecutingContext> PostPlaybackInfo(Episode item, int? audio = null, int? subtitle = null)
        {
            var http = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimsHelper.UserIdClaim, User.Id.ToString()),
                    new Claim(ClaimsHelper.ClientClaim, Session.Client),
                    new Claim(ClaimsHelper.DeviceIdClaim, Session.DeviceId),
                }, "test")),
            };
            var action = new ActionContext(
                http,
                new RouteData(),
                new ControllerActionDescriptor { ControllerName = PlaybackInfoFilter.MediaInfoControllerName, ActionName = PlaybackInfoFilter.PostedPlaybackInfoActionName },
                new ModelStateDictionary());
            var args = new Dictionary<string, object?> { [PlaybackInfoFilter.ItemIdArgument] = item.Id };
            if (audio.HasValue) args[PlaybackInfoFilter.AudioStreamIndexArgument] = audio.Value;
            if (subtitle.HasValue) args[PlaybackInfoFilter.SubtitleStreamIndexArgument] = subtitle.Value;

            var context = new ActionExecutingContext(action, new List<IFilterMetadata>(), args, new object());
            await Filter.OnActionExecutionAsync(context, () => Task.FromResult(new ActionExecutedContext(action, new List<IFilterMetadata>(), new object())));
            return context;
        }

        internal void ReportProgress(Episode item, int? audio, int? subtitle)
        {
            Session.PlayState.AudioStreamIndex = audio;
            Session.PlayState.SubtitleStreamIndex = subtitle;
            typeof(PlaybackMonitor)
                .GetMethod("HandleReport", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Monitor, new object?[] { new PlaybackProgressEventArgs { Session = Session, Item = item, MediaSourceId = "manual-reg-source" } });
        }
    }

    [Fact]
    public async Task LegitimateWebPrePlayDropdownAudioAndSubtitleChangeIsTrustedAndRememberedImmediately()
    {
        var fx = new ManualFixture(_host);

        // Item page served with 2/4 at T0; Jellyfin Web pre-PlaybackInfo refetch at T0+30s; user changed dropdowns to 1/3.
        fx.ServePicker(fx.Ep1, audio: 2, subtitle: 4);
        fx.Now = T0.AddSeconds(30);
        fx.ServePicker(fx.Ep1, audio: 2, subtitle: 4);
        fx.Now = T0.AddSeconds(31);

        var ctx = await fx.PostPlaybackInfo(fx.Ep1, audio: 1, subtitle: 3);

        // Trusted, NOT replaced, and immediately remembered in Series scope.
        Assert.Equal(1, ctx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(3, ctx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);

        var play = fx.Registry.Get(fx.Session.Id)!;
        Assert.True(play.Trusted);
        Assert.True(play.ManualChanged);
        Assert.Equal((1, 3), (play.ExpectedAudio, play.ExpectedSubtitle));

        var stored = Assert.Single(fx.Store.TryGet(fx.User.Id)!.Overrides);
        Assert.Equal(OverrideScope.Series, stored.Scope);
        Assert.Equal(Ids.N(Ids.Series), stored.ItemId);
        Assert.NotNull(stored.Manual);
        Assert.Equal("en", stored.Manual!.Audio!.Language);
        Assert.False(stored.Manual.SubtitlesOff);
        Assert.Equal("en", stored.Manual.Subtitle!.Language);
        Assert.Equal("partial", stored.Manual.Subtitle.Kind);
        Assert.Contains(fx.Activity.Entries, e => e.Kind == ActivityKinds.OverrideCreated && e.ItemId == fx.Ep1.Id);
    }

    [Fact]
    public async Task LegitimateWebPrePlayExplicitSubtitlesOffWhenSubtitlesWereServedIsTrustedAndRemembered()
    {
        var fx = new ManualFixture(_host);

        // Item page served with 2/4 (subtitles genuinely available and selected at #4), same stream layout on pre-fetch.
        fx.ServePicker(fx.Ep1, audio: 2, subtitle: 4);
        fx.Now = T0.AddSeconds(25);
        fx.ServePicker(fx.Ep1, audio: 2, subtitle: 4);
        fx.Now = T0.AddSeconds(26);

        // User intentionally selects "Off" (-1) in the pre-play subtitle dropdown while keeping Japanese audio (#2).
        var ctx = await fx.PostPlaybackInfo(fx.Ep1, audio: 2, subtitle: -1);

        Assert.Equal(2, ctx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(-1, ctx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);

        var play = fx.Registry.Get(fx.Session.Id)!;
        Assert.True(play.Trusted);
        Assert.True(play.ManualChanged);
        Assert.Equal(-1, play.ExpectedSubtitle);

        var stored = Assert.Single(fx.Store.TryGet(fx.User.Id)!.Overrides);
        Assert.NotNull(stored.Manual);
        Assert.Null(stored.Manual!.Audio);
        Assert.True(stored.Manual.SubtitlesOff);
        Assert.Null(stored.Manual.Subtitle);

        // Verify the remembered SubtitlesOff suppresses subtitles on the next episode.
        var nextTracks = StreamMapper.Map(StandardSource().MediaStreams, "/media/Anime/Skyward Lantern Voyage/S01E02.mkv");
        var nextDecision = Fx.Decide(nextTracks, Fx.OriginalAudio("en"), Fx.Item(original: "ja"), manual: stored.Manual.ToEngine());
        Assert.Equal(2, nextDecision.AudioIndex);
        Assert.Null(nextDecision.SubtitleIndex);
        Assert.True(nextDecision.Has("subs.manual.off"));
    }

    [Fact]
    public async Task InPlaySwitchHeldForSettlePeriodPersistsWhileEarlierRevertLeavesNoMemory()
    {
        var fx = new ManualFixture(_host);

        await fx.PostPlaybackInfo(fx.Ep1);
        fx.ReportProgress(fx.Ep1, audio: 2, subtitle: 4);

        // Switch audio 2 -> 5 (French) after manual window, hold 9.5 s (< 10 s SettlePeriod), then revert to 2.
        fx.Now = T0.AddSeconds(60);
        fx.ReportProgress(fx.Ep1, audio: 5, subtitle: 4);
        fx.Now = T0.AddSeconds(69.5);
        fx.ReportProgress(fx.Ep1, audio: 5, subtitle: 4);
        Assert.Empty(fx.Store.TryGet(fx.User.Id)!.Overrides);

        fx.Now = T0.AddSeconds(69.8);
        fx.ReportProgress(fx.Ep1, audio: 2, subtitle: 4);
        fx.Now = T0.AddSeconds(85);
        fx.ReportProgress(fx.Ep1, audio: 2, subtitle: 4);
        Assert.Empty(fx.Store.TryGet(fx.User.Id)!.Overrides);

        // Now switch audio 2 -> 5 and keep it selected across the full 10 s SettlePeriod.
        fx.Now = T0.AddSeconds(90);
        fx.ReportProgress(fx.Ep1, audio: 5, subtitle: 4);
        Assert.Empty(fx.Store.TryGet(fx.User.Id)!.Overrides);

        fx.Now = T0.AddSeconds(100);
        fx.ReportProgress(fx.Ep1, audio: 5, subtitle: 4);

        var memory = Assert.Single(fx.Store.TryGet(fx.User.Id)!.Overrides).Manual!;
        Assert.Equal("fr", memory.Audio!.Language);
        Assert.False(memory.SubtitlesOff);

        // Next episode resolves French audio (#5) from the settled memory.
        var nextTracks = StreamMapper.Map(StandardSource().MediaStreams, "/media/Anime/Skyward Lantern Voyage/S01E02.mkv");
        var nextDecision = Fx.Decide(nextTracks, Fx.OriginalAudio("en"), Fx.Item(original: "ja"), manual: memory.ToEngine());
        Assert.Equal(5, nextDecision.AudioIndex);
        Assert.True(nextDecision.Has("audio.manual", 5));
    }

    [Fact]
    public async Task LegitimateInPlayExplicitSubtitlesOffAfterAudioSettledSuppressesSubtitlesOnNextEpisode()
    {
        var fx = new ManualFixture(_host);

        await fx.PostPlaybackInfo(fx.Ep1);
        fx.ReportProgress(fx.Ep1, audio: 2, subtitle: 4);

        // Well after startup window and with no recent audio switch, turn subtitles off and hold >= 10 s.
        fx.Now = T0.AddSeconds(60);
        fx.ReportProgress(fx.Ep1, audio: 2, subtitle: -1);
        Assert.Empty(fx.Store.TryGet(fx.User.Id)!.Overrides);

        fx.Now = T0.AddSeconds(70);
        fx.ReportProgress(fx.Ep1, audio: 2, subtitle: -1);

        Assert.Empty(fx.Commands);
        var memory = Assert.Single(fx.Store.TryGet(fx.User.Id)!.Overrides).Manual!;
        Assert.True(memory.SubtitlesOff);
        Assert.Null(memory.Subtitle);
        Assert.Null(memory.Audio);

        var nextTracks = StreamMapper.Map(StandardSource().MediaStreams, "/media/Anime/Skyward Lantern Voyage/S01E02.mkv");
        var nextDecision = Fx.Decide(nextTracks, Fx.OriginalAudio("en"), Fx.Item(original: "ja"), manual: memory.ToEngine());
        Assert.Equal(2, nextDecision.AudioIndex);
        Assert.Null(nextDecision.SubtitleIndex);
        Assert.True(nextDecision.Has("subs.manual.off"));
    }

    [Fact]
    public void ManualSwitchMemoryScopesTargetExactOverrideIdAndSiblingApplicability()
    {
        var expectations = new (MemoryScope Scope, OverrideScope? StoredScope, bool AppliesEp1, bool AppliesEp2, bool AppliesSeason2)[]
        {
            (MemoryScope.TitleOnly, OverrideScope.Title, true, false, false),
            (MemoryScope.Season, OverrideScope.Season, true, true, false),
            (MemoryScope.RestOfShow, OverrideScope.Series, true, true, true),
            (MemoryScope.DontRemember, null, false, false, false),
        };

        foreach (var (scope, storedScope, appliesEp1, appliesEp2, appliesSeason2) in expectations)
        {
            using var isolated = new LocalStorageTestHost();
            var fx = new ManualFixture(isolated, scope);

            var recorded = fx.Recorder.Record(fx.User, fx.Ep1, StandardSource(), audioIndex: 5, subtitleIndex: 4, previousAudio: 2, previousSubtitle: 4, client: "Jellyfin Web");

            if (storedScope is null)
            {
                Assert.Null(recorded);
                Assert.Empty(fx.Store.TryGet(fx.User.Id)!.Overrides);
            }
            else
            {
                Assert.NotNull(recorded);
                var stored = Assert.Single(fx.Store.TryGet(fx.User.Id)!.Overrides);
                Assert.Equal(storedScope.Value, stored.Scope);
                var expectedId = storedScope.Value switch
                {
                    OverrideScope.Title => fx.Ep1.Id,
                    OverrideScope.Season => fx.Ep1.SeasonId,
                    _ => fx.Ep1.SeriesId,
                };
                Assert.Equal(Ids.N(expectedId), stored.ItemId);
            }

            var person = fx.Store.TryGet(fx.User.Id)!;
            var tracks = StreamMapper.Map(StandardSource().MediaStreams, null);

            int? AudioFor(Episode ep)
            {
                var ctx = new ItemContext(ep.Id, ep.Name, ContentKind.Episode, ep.SeasonId, ep.SeriesId, ep.SeriesName,
                    Array.Empty<Guid>(), Array.Empty<string>(), new[] { Ids.Anime }, "Anime", new[] { "Anime" },
                    Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), "ja", "Jellyfin Web", null);
                var resolved = Ctx.Resolve(person, fx.Config, ctx);
                return Fx.Decide(tracks, resolved.Profile, Fx.Item(original: "ja"), manual: resolved.Manual).AudioIndex;
            }

            Assert.Equal(appliesEp1 ? 5 : 2, AudioFor(fx.Ep1));
            Assert.Equal(appliesEp2 ? 5 : 2, AudioFor(fx.Ep2));
            Assert.Equal(appliesSeason2 ? 5 : 2, AudioFor(fx.Season2Ep1));
        }
    }
}
