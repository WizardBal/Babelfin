using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Playback;
using Jellyfin.Plugin.Babelfin.Resolution;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dlna;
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
/// Edge-case tests for <see cref="TrackChangeRecorder"/>, <see cref="ManualOverride"/>, multi-source isolation,
/// duplicate titles, and anime specials vs movies (E4 #19–23, E5 #24–27).
/// </summary>
[Collection(ProcessGlobalsCollection.Name)]
public sealed class ManualMemoryAndScopeEdgeTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 19, 17, 0, 0, DateTimeKind.Utc);
    private readonly LocalStorageTestHost _host = new();

    public void Dispose() => _host.Dispose();

    // -------------------------------------------------------------------------
    // E4 — TrackChangeRecorder & ManualOverride Edge Cases (#19–23)
    // -------------------------------------------------------------------------

    // #19: Real user SubtitlesOff (when subtitles were served/available) IS remembered vs stale -1 when prior serve had no subtitles is NOT remembered.
    [Fact]
    public async Task RealUserSubtitlesOffWhenSubtitlesWereServedIsRememberedWhileStaleOffWithNoPriorSubsIsNot()
    {
        var config = CreateWebConfig();
        _host.CreatePlugin(config);

        var now = T0;
        var user = ApiSafetyHost.Person();
        var store = new FakePersonStore();
        var person = Ctx.Person(new[] { "en" }, new[] { "en" });
        person.Everyday.Memory = MemoryScope.TitleOnly;
        store.Save(person);

        var realOffMovie = new Movie { Id = Guid.NewGuid(), Name = "Real Off Movie" };
        var staleOffMovie = new Movie { Id = Guid.NewGuid(), Name = "Stale Off Movie" };

        var stats = new DecoratorStats(() => now);
        var registry = new PlayRegistry(() => now);
        var activity = new ListActivityLog();

        var resolver = CallProxy.Create<IProfileResolver>((m, args) =>
        {
            if (m.Name != "Resolve") return null;
            var item = args.OfType<BaseItem>().Single();
            var ctx = Ctx.Movie(original: "ja", name: item.Name ?? "Movie") with { ItemId = item.Id };
            return Ctx.Resolve(store.TryGet(user.Id)!, Plugin.Instance!.Configuration, ctx);
        }).Proxy;
        var recorder = new TrackChangeRecorder(resolver, store, activity, NullLogger<TrackChangeRecorder>.Instance);

        static MediaSourceInfo NoSubsSource(string id) => new()
        {
            Id = id,
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            },
        };

        static MediaSourceInfo WithExternalSubSource(string id) => new()
        {
            Id = id,
            DefaultAudioStreamIndex = 2,
            DefaultSubtitleStreamIndex = 0,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Movie.eng.srt" },
                new() { Index = 1, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            },
        };

        var sources = CallProxy.Create<IMediaSourceManager>((m, args) =>
        {
            if (m.Name != "GetStaticMediaSources") return null;
            var item = args.OfType<BaseItem>().Single();
            var src = WithExternalSubSource("src-" + item.Id.ToString("N"));
            var decision = new TrackDecision(2, 0, Array.Empty<string>());
            stats.Record(user.Id, item.Id, src.Id, new DecisionRecord(now, 2, 0, decision, DecisionOutcome.Applied), src);
            return new[] { src };
        }).Proxy;

        var session = new SessionInfo(null!, NullLogger.Instance)
        {
            Id = "sess-19",
            UserId = user.Id,
            DeviceId = "dev-19",
            Client = "Jellyfin Web",
            PlayState = new PlayerStateInfo(),
        };
        var sessions = CallProxy.Create<ISessionManager>((m, _) => m.Name == "get_Sessions" ? new[] { session } : null).Proxy;
        var users = CallProxy.Create<IUserManager>((m, _) => m.Name == "GetUserById" ? user : null).Proxy;
        var library = CallProxy.Create<ILibraryManager>((m, args) =>
        {
            if (m.Name != "GetItemById") return null;
            var id = (Guid)args[0]!;
            return id == realOffMovie.Id ? realOffMovie : id == staleOffMovie.Id ? staleOffMovie : null;
        }).Proxy;

        var filter = new PlaybackInfoFilter(
            users,
            library,
            sources,
            stats,
            registry,
            recorder,
            sessions,
            activity,
            CallProxy.Create<ICompatibilityWriter>().Proxy,
            NullLogger<PlaybackInfoFilter>.Instance);

        // Movie A (real user SubtitlesOff): served WITH external sub (2/0), then user explicitly asks (2, -1).
        var srcA = WithExternalSubSource("src-" + realOffMovie.Id.ToString("N"));
        stats.Record(user.Id, realOffMovie.Id, srcA.Id, new DecisionRecord(now, 2, 0, new TrackDecision(2, 0, Array.Empty<string>()), DecisionOutcome.Applied), srcA);
        stats.RecordResponse(user.Id, srcA, session.DeviceId, session.Client);

        // Movie B (stale off): served BEFORE download with NO subtitles (1/-1), then external sub arrives at index 0 (2/0).
        var srcB1 = NoSubsSource("src-" + staleOffMovie.Id.ToString("N"));
        stats.Record(user.Id, staleOffMovie.Id, srcB1.Id, new DecisionRecord(now, 1, -1, new TrackDecision(1, -1, Array.Empty<string>()), DecisionOutcome.Applied), srcB1);
        stats.RecordResponse(user.Id, srcB1, session.DeviceId, session.Client);

        now = T0.AddSeconds(10);
        var srcB2 = WithExternalSubSource("src-" + staleOffMovie.Id.ToString("N"));
        stats.Record(user.Id, staleOffMovie.Id, srcB2.Id, new DecisionRecord(now, 2, 0, new TrackDecision(2, 0, Array.Empty<string>()), DecisionOutcome.Applied), srcB2);
        stats.RecordResponse(user.Id, srcB2, session.DeviceId, session.Client);

        now = T0.AddSeconds(25);
        await RunPlaybackInfo(filter, user, session.Client, session.DeviceId, realOffMovie.Id, audio: 2, subtitle: -1);
        var staleCtx = await RunPlaybackInfo(filter, user, session.Client, session.DeviceId, staleOffMovie.Id, audio: 1, subtitle: -1);

        // Movie A got remembered as SubtitlesOff=true; Movie B was replaced to 2/0 and NOT remembered.
        Assert.Equal(2, staleCtx.ActionArguments["audioStreamIndex"]);
        Assert.Equal(0, staleCtx.ActionArguments["subtitleStreamIndex"]);
        var onlyOverride = Assert.Single(store.TryGet(user.Id)!.Overrides);
        Assert.Equal(Ids.N(realOffMovie.Id), onlyOverride.ItemId);
        Assert.True(onlyOverride.Manual!.SubtitlesOff);
    }

    // #20: Remembered SubtitlesOff vs newly added matching external subtitle — false off never blocks new subs; genuine user off remains honoured until cleared.
    [Fact]
    public void RememberedSubtitlesOffContractGenuineOffRemainsHonouredWhileFalseStaleOffNeverBlocksNewSub()
    {
        var config = CreateWebConfig();
        _host.CreatePlugin(config);

        var user = ApiSafetyHost.Person();
        var movie = new Movie { Id = Ids.Item, Name = "Dragon Ball Super: Broly" };
        var store = new FakePersonStore();
        var person = Ctx.Person(new[] { "en" }, new[] { "en" });
        person.Everyday.ForeignTitles = ForeignTitlesRule.OriginalWithSubtitles;
        person.Everyday.WhenAudioNotUnderstood = SubtitleWant.Full;
        person.Everyday.Memory = MemoryScope.TitleOnly;
        store.Save(person);

        var resolver = CallProxy.Create<IProfileResolver>((m, _) =>
        {
            if (m.Name != "Resolve") return null;
            var ctx = Ctx.Movie(original: "ja", name: movie.Name) with { ItemId = movie.Id };
            return Ctx.Resolve(store.TryGet(user.Id)!, Plugin.Instance!.Configuration, ctx);
        }).Proxy;

        var recorder = new TrackChangeRecorder(resolver, store, new ListActivityLog(), NullLogger<TrackChangeRecorder>.Instance);
        var decider = new EngineTrackDecider(resolver, NullLogger<EngineTrackDecider>.Instance);

        var streamsWithNewSub = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Broly.eng.srt" },
            new() { Index = 1, Type = MediaStreamType.Video, Codec = "h264" },
            new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
        };
        var withNewSub = new MediaSourceInfo
        {
            Id = "broly-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 2,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = streamsWithNewSub,
        };

        // Path 1: Stale shifted (audio=1 [Video], subtitle=-1) rejected by TrackChangeRecorder -> never blocks the newly added external sub.
        Assert.Null(recorder.Record(user, movie, withNewSub, audioIndex: 1, subtitleIndex: -1, previousAudio: 2, previousSubtitle: 0, client: "Jellyfin Web"));
        var afterStaleAttempt = decider.Decide(movie, withNewSub, user)!;
        Assert.Equal(2, afterStaleAttempt.AudioIndex);
        Assert.Equal(0, afterStaleAttempt.SubtitleIndex);

        // Path 2: Genuine user SubtitlesOff (audio=2 unchanged, subtitle=0 -> -1) IS recorded and remains honoured even when another external .eng.ass is added.
        var genuine = recorder.Record(user, movie, withNewSub, audioIndex: 2, subtitleIndex: -1, previousAudio: 2, previousSubtitle: 0, client: "Jellyfin Web");
        Assert.NotNull(genuine);
        Assert.True(genuine!.SubtitlesOff);

        streamsWithNewSub.Add(new MediaStream
        {
            Index = 3,
            Type = MediaStreamType.Subtitle,
            Language = "eng",
            Codec = "ass",
            IsExternal = true,
            Path = "/media/Movies/Broly.eng.ass",
        });

        var whileOffHonoured = decider.Decide(movie, withNewSub, user)!;
        Assert.Equal(-1, whileOffHonoured.SubtitleIndex);
        Assert.Contains(whileOffHonoured.Engine!.Trace, line => line.Code == "subs.manual.off");

        // Clearing the genuine manual override immediately restores selection of the new external subtitle.
        store.Update(user.Id, p =>
        {
            var copy = p!.Clone();
            copy.Overrides.Clear();
            return copy;
        });
        var afterClear = decider.Decide(movie, withNewSub, user)!;
        Assert.Equal(0, afterClear.SubtitleIndex);
    }

    // #21: Competing manual override scopes (Title > Season > Series) on same episode, plus fallback as each higher scope is removed.
    [Fact]
    public void CompetingManualOverrideScopesFollowTitleOverSeasonOverSeriesAndFallBackWhenRemoved()
    {
        var tracks = new[]
        {
            Fx.Audio(1, "jpn", codec: "aac", channels: 2),
            Fx.Audio(2, "fre", codec: "aac", channels: 2),
            Fx.Audio(3, "ger", codec: "aac", channels: 2),
            Fx.Audio(4, "spa", codec: "aac", channels: 2),
            Fx.Sub(5, "eng", codec: "subrip"),
        };

        var episodeCtx = Ctx.Episode(original: "ja");
        var person = Ctx.Person(new[] { "en" }, new[] { "en" });
        person.Everyday.ForeignTitles = ForeignTitlesRule.OriginalWithSubtitles;
        person.Overrides.Add(new ItemOverride
        {
            ItemId = Ids.N(Ids.Series),
            Scope = OverrideScope.Series,
            Manual = new ManualMemory { Audio = new RememberedTrack { Language = "fr", Kind = "normal" } },
        });
        person.Overrides.Add(new ItemOverride
        {
            ItemId = Ids.N(Ids.Season),
            Scope = OverrideScope.Season,
            Manual = new ManualMemory { Audio = new RememberedTrack { Language = "de", Kind = "normal" } },
        });
        person.Overrides.Add(new ItemOverride
        {
            ItemId = Ids.N(Ids.Item),
            Scope = OverrideScope.Title,
            Manual = new ManualMemory { Audio = new RememberedTrack { Language = "es", Kind = "normal" } },
        });

        int? DecideAudio()
        {
            var resolved = Ctx.Resolve(person, null, episodeCtx);
            return Fx.Selector.Decide(tracks, Fx.Item(original: "ja"), resolved.Profile, manual: resolved.Manual).AudioIndex;
        }

        // Title > Season > Series.
        Assert.Equal(4, DecideAudio());

        // Remove Title -> falls back to Season (German).
        person.Overrides.RemoveAll(o => o.Scope == OverrideScope.Title);
        Assert.Equal(3, DecideAudio());

        // Remove Season -> falls back to Series (French).
        person.Overrides.RemoveAll(o => o.Scope == OverrideScope.Season);
        Assert.Equal(2, DecideAudio());

        // Remove Series -> falls back to profile chain (Original Japanese).
        person.Overrides.RemoveAll(o => o.Scope == OverrideScope.Series);
        Assert.Equal(1, DecideAudio());
    }

    // #22: Recording manual audio change when SubtitlesOff already exists (and vice versa) preserves untouched stream and ManualChangeOrder epoch/sequence.
    [Fact]
    public void RecordingAudioChangePreservesExistingSubtitlesOffAndViceVersaWithOrderMetadata()
    {
        var config = CreateWebConfig();
        _host.CreatePlugin(config);

        var user = ApiSafetyHost.Person();
        var episode = new Episode { Id = Ids.Item, SeriesId = Ids.Series, SeasonId = Ids.Season, Name = "Ep 1", SeriesName = "Show" };
        var store = new FakePersonStore();
        var person = Ctx.Person(new[] { "en" }, new[] { "en" });
        person.Everyday.Memory = MemoryScope.RestOfShow;
        store.Save(person);

        var resolver = CallProxy.Create<IProfileResolver>((m, _) =>
            m.Name == "Resolve" ? Ctx.Resolve(store.TryGet(user.Id)!, Plugin.Instance!.Configuration, Ctx.Episode()) : null).Proxy;
        var recorder = new TrackChangeRecorder(resolver, store, new ListActivityLog(), NullLogger<TrackChangeRecorder>.Instance);
        var source = MultiAudioAndSubSource();

        // Step 1: Record SubtitlesOff=true with order1.
        var order1 = ManualChangeOrder.Next();
        var step1 = recorder.Record(user, episode, source, audioIndex: 2, subtitleIndex: -1, previousAudio: 2, previousSubtitle: 4, client: "Jellyfin Web", order: order1)!;
        Assert.True(step1.SubtitlesOff);
        Assert.Null(step1.Audio);
        Assert.Equal(order1.Epoch, step1.SubtitleOrderEpoch);
        Assert.Equal(order1.Sequence, step1.SubtitleOrder);

        // Step 2: Record manual audio change to French (index 5) while subtitle stays off -> preserves SubtitlesOff and order1.
        var order2 = ManualChangeOrder.Next();
        var step2 = recorder.Record(user, episode, source, audioIndex: 5, subtitleIndex: -1, previousAudio: 2, previousSubtitle: -1, client: "Jellyfin Web", order: order2)!;
        Assert.Equal("fr", step2.Audio!.Language);
        Assert.True(step2.SubtitlesOff);
        Assert.Null(step2.Subtitle);
        Assert.Equal(order2.Epoch, step2.AudioOrderEpoch);
        Assert.Equal(order2.Sequence, step2.AudioOrder);
        Assert.Equal(order1.Epoch, step2.SubtitleOrderEpoch);
        Assert.Equal(order1.Sequence, step2.SubtitleOrder);

        // Step 3: Record manual subtitle change to Spanish (index 3) while audio stays French -> preserves French audio and order2.
        var order3 = ManualChangeOrder.Next();
        var step3 = recorder.Record(user, episode, source, audioIndex: 5, subtitleIndex: 3, previousAudio: 5, previousSubtitle: -1, client: "Jellyfin Web", order: order3)!;
        Assert.Equal("fr", step3.Audio!.Language);
        Assert.False(step3.SubtitlesOff);
        Assert.Equal("es", step3.Subtitle!.Language);
        Assert.Equal(order2.Epoch, step3.AudioOrderEpoch);
        Assert.Equal(order2.Sequence, step3.AudioOrder);
        Assert.Equal(order3.Epoch, step3.SubtitleOrderEpoch);
        Assert.Equal(order3.Sequence, step3.SubtitleOrder);
    }

    // #23: Out-of-range or wrong-type subtitleIndex (or audioIndex) passed to TrackChangeRecorder is rejected cleanly without clobbering existing memory.
    [Fact]
    public void TrackChangeRecorderRejectsOutOfRangeOrWrongTypeSubtitleAndAudioIndicesWithoutClobberingMemory()
    {
        var config = CreateWebConfig();
        _host.CreatePlugin(config);

        var user = ApiSafetyHost.Person();
        var episode = new Episode { Id = Ids.Item, SeriesId = Ids.Series, SeasonId = Ids.Season, Name = "Ep 1", SeriesName = "Show" };
        var store = new FakePersonStore();
        var person = Ctx.Person(new[] { "en" }, new[] { "en" });
        person.Everyday.Memory = MemoryScope.RestOfShow;
        store.Save(person);

        var resolver = CallProxy.Create<IProfileResolver>((m, _) =>
            m.Name == "Resolve" ? Ctx.Resolve(store.TryGet(user.Id)!, Plugin.Instance!.Configuration, Ctx.Episode()) : null).Proxy;
        var recorder = new TrackChangeRecorder(resolver, store, new ListActivityLog(), NullLogger<TrackChangeRecorder>.Instance);
        var source = MultiAudioAndSubSource();

        // Seed valid manual memory: Japanese audio (2) + English subtitle (4).
        var initial = recorder.Record(user, episode, source, audioIndex: 2, subtitleIndex: 4, previousAudio: 1, previousSubtitle: 3, client: "Jellyfin Web")!;
        Assert.Equal("ja", initial.Audio!.Language);
        Assert.Equal("en", initial.Subtitle!.Language);
        Assert.False(initial.SubtitlesOff);

        // Case A: subtitleIndex=1 points to an Audio stream (wrong type), paired with valid changed audioIndex=5 -> must abort & preserve existing memory.
        Assert.Null(recorder.Record(user, episode, source, audioIndex: 5, subtitleIndex: 1, previousAudio: 2, previousSubtitle: 4, client: "Jellyfin Web"));

        // Case B: subtitleIndex=99 is out of range -> must abort & preserve existing memory.
        Assert.Null(recorder.Record(user, episode, source, audioIndex: 2, subtitleIndex: 99, previousAudio: 2, previousSubtitle: 4, client: "Jellyfin Web"));

        // Case C: audioIndex=0 points to a Video stream (wrong type), paired with subtitleIndex=-1 (Off) -> must abort & NOT set SubtitlesOff=true.
        Assert.Null(recorder.Record(user, episode, source, audioIndex: 0, subtitleIndex: -1, previousAudio: 2, previousSubtitle: 4, client: "Jellyfin Web"));

        var after = Assert.Single(store.TryGet(user.Id)!.Overrides).Manual!;
        Assert.Equal("ja", after.Audio!.Language);
        Assert.Equal("en", after.Subtitle!.Language);
        Assert.False(after.SubtitlesOff);
    }

    // -------------------------------------------------------------------------
    // E5 — Multi-Source, Duplicate Titles, Anime Specials vs Movies (#24–27)
    // -------------------------------------------------------------------------

    // #24: Duplicate title "Dragon Ball Super: Broly" as TV Special (Episode, Season 00, RestOfShow -> SeriesId) vs Movie (Title scope): memory & served picker never leak.
    [Fact]
    public void DuplicateTitleAsTvSpecialAndMovieNeverLeakMemoryOrServedPicker()
    {
        var config = CreateWebConfig();
        _host.CreatePlugin(config);

        var user = ApiSafetyHost.Person();
        var store = new FakePersonStore();
        var person = Ctx.Person(new[] { "en" }, new[] { "en" });
        person.Everyday.ForeignTitles = ForeignTitlesRule.OriginalWithSubtitles;
        person.Everyday.WhenAudioNotUnderstood = SubtitleWant.Full;
        person.Everyday.Memory = MemoryScope.RestOfShow;
        store.Save(person);

        var seriesId = Guid.NewGuid();
        var season00Id = Guid.NewGuid();
        var specialEpisode = new Episode
        {
            Id = Guid.NewGuid(),
            Name = "Dragon Ball Super: Broly",
            SeriesId = seriesId,
            SeasonId = season00Id,
            SeriesName = "Dragon Ball Super",
            SeasonName = "Specials",
        };
        var standaloneMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Dragon Ball Super: Broly",
        };

        var resolver = CallProxy.Create<IProfileResolver>((m, args) =>
        {
            if (m.Name != "Resolve") return null;
            var item = args.OfType<BaseItem>().Single();
            var ctx = item is Episode ep
                ? Ctx.Episode(original: "ja", name: ep.Name!, seriesName: ep.SeriesName!) with { ItemId = ep.Id, SeasonId = ep.SeasonId, SeriesId = ep.SeriesId }
                : Ctx.Movie(original: "ja", name: item.Name!) with { ItemId = item.Id };
            return Ctx.Resolve(store.TryGet(user.Id)!, Plugin.Instance!.Configuration, ctx);
        }).Proxy;

        var recorder = new TrackChangeRecorder(resolver, store, new ListActivityLog(), NullLogger<TrackChangeRecorder>.Instance);
        var decider = new EngineTrackDecider(resolver, NullLogger<EngineTrackDecider>.Instance);
        var stats = new DecoratorStats(() => T0);

        var specialSource = new MediaSourceInfo
        {
            Id = "same-source-id",
            DefaultAudioStreamIndex = 2,
            DefaultSubtitleStreamIndex = 0,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/TV/DBS/Season 00/Broly.eng.srt" },
                new() { Index = 1, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            },
        };
        var movieSource = new MediaSourceInfo
        {
            Id = "same-source-id",
            DefaultAudioStreamIndex = 2,
            DefaultSubtitleStreamIndex = 0,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Broly.eng.srt" },
                new() { Index = 1, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            },
        };

        // Serve & record SubtitlesOff on the TV Special (stores under SeriesId).
        stats.Record(user.Id, specialEpisode.Id, specialSource.Id, new DecisionRecord(T0, 2, 0, new TrackDecision(2, 0, Array.Empty<string>()), DecisionOutcome.Applied), specialSource);
        stats.RecordResponse(user.Id, specialSource, "dev-1", "Jellyfin Web");
        var recordedSpecial = recorder.Record(user, specialEpisode, specialSource, audioIndex: 2, subtitleIndex: -1, previousAudio: 2, previousSubtitle: 0, client: "Jellyfin Web");
        Assert.NotNull(recordedSpecial);
        Assert.Equal(Ids.N(seriesId), Assert.Single(store.TryGet(user.Id)!.Overrides).ItemId);

        // Movie has NO served picker leaked from TV Special, and decider still picks English subtitle (0) for Movie while TV Special stays Off (-1).
        Assert.NotNull(stats.GetServed(user.Id, specialEpisode.Id, "same-source-id", "dev-1", "Jellyfin Web"));
        Assert.Null(stats.GetServed(user.Id, standaloneMovie.Id, "same-source-id", "dev-1", "Jellyfin Web"));
        Assert.Equal(-1, decider.Decide(specialEpisode, specialSource, user)!.SubtitleIndex);
        Assert.Equal(0, decider.Decide(standaloneMovie, movieSource, user)!.SubtitleIndex);
    }

    // #25: Multi-version item (1080p source WITH external .eng.srt, 4K source WITHOUT subs, same ItemId, different sourceId) -> served map & cache isolated per sourceId.
    [Fact]
    public void MultiVersionItemIsolatesServedMapAndClassificationCachePerSourceId()
    {
        var user = ApiSafetyHost.Person();
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Dragon Ball Super: Broly" };
        var resolved = Ctx.Resolve(Ctx.Person(), null, Ctx.Movie(original: "ja")) with { Profile = Fx.OriginalAudio("en") };
        var resolver = CallProxy.Create<IProfileResolver>((m, _) => m.Name == "Resolve" ? resolved : null).Proxy;
        var decider = new EngineTrackDecider(resolver, NullLogger<EngineTrackDecider>.Instance);
        var stats = new DecoratorStats(() => T0);

        var source1080 = new MediaSourceInfo
        {
            Id = "broly-1080p",
            Path = "/media/Movies/Broly - 1080p.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Broly - 1080p.eng.srt" },
            },
        };

        var source4k = new MediaSourceInfo
        {
            Id = "broly-4k",
            Path = "/media/Movies/Broly - 4K.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "hevc" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "truehd", Channels = 8 },
            },
        };

        var decision1080 = decider.Decide(movie, source1080, user)!;
        var decision4k = decider.Decide(movie, source4k, user)!;

        Assert.Equal(2, decision1080.SubtitleIndex);
        Assert.Equal(-1, decision4k.SubtitleIndex);
        Assert.NotSame(decision1080.Engine!.Tracks, decision4k.Engine!.Tracks);

        source1080.DefaultAudioStreamIndex = decision1080.AudioIndex;
        source1080.DefaultSubtitleStreamIndex = decision1080.SubtitleIndex;
        source4k.DefaultAudioStreamIndex = decision4k.AudioIndex;
        source4k.DefaultSubtitleStreamIndex = decision4k.SubtitleIndex;

        stats.Record(user.Id, movie.Id, source1080.Id, new DecisionRecord(T0, 1, -1, decision1080, DecisionOutcome.Applied), source1080);
        stats.Record(user.Id, movie.Id, source4k.Id, new DecisionRecord(T0, 1, -1, decision4k, DecisionOutcome.Applied), source4k);
        stats.RecordResponse(user.Id, new[] { source1080, source4k }, "dev-mv", "Jellyfin Web");

        var served1080 = stats.GetServed(user.Id, movie.Id, "broly-1080p", "dev-mv", "Jellyfin Web")!;
        var served4k = stats.GetServed(user.Id, movie.Id, "broly-4k", "dev-mv", "Jellyfin Web")!;
        Assert.Equal(((int?)1, (int?)2), (served1080.JellyfinAudioIndex, served1080.JellyfinSubtitleIndex));
        Assert.Equal(((int?)1, (int?)-1), (served4k.JellyfinAudioIndex, served4k.JellyfinSubtitleIndex));
    }

    // #26: Multi-source PlaybackInfo with omitted MediaSourceId (sources.Count > 1): filter passes through unchanged while keeping device scope for known device and dropping it without deviceId.
    [Fact]
    public async Task MultiSourcePlaybackInfoWithOmittedMediaSourceIdPassesThroughWithDeviceScopeRules()
    {
        var config = CreateWebConfig();
        config.PreferPlayableTracks = true;
        _host.CreatePlugin(config);

        var user = ApiSafetyHost.Person();
        var movie = new Movie { Id = Ids.Item, Name = "Multi-Version Movie" };
        var stats = new DecoratorStats(() => T0);
        var registry = new PlayRegistry(() => T0);
        var activity = new ListActivityLog();
        var store = new FakePersonStore();
        store.Save(Ctx.Person());

        var resolver = CallProxy.Create<IProfileResolver>((m, _) =>
            m.Name == "Resolve" ? Ctx.Resolve(store.TryGet(user.Id)!, Plugin.Instance!.Configuration, Ctx.Movie()) : null).Proxy;
        var recorder = new TrackChangeRecorder(resolver, store, activity, NullLogger<TrackChangeRecorder>.Instance);

        var sources = CallProxy.Create<IMediaSourceManager>((m, _) =>
        {
            if (m.Name != "GetStaticMediaSources") return null;
            return new[]
            {
                new MediaSourceInfo { Id = "ver-1080p", DefaultAudioStreamIndex = 2, DefaultSubtitleStreamIndex = 4 },
                new MediaSourceInfo { Id = "ver-4k", DefaultAudioStreamIndex = 2, DefaultSubtitleStreamIndex = 4 },
            };
        }).Proxy;
        var users = CallProxy.Create<IUserManager>((m, _) => m.Name == "GetUserById" ? user : null).Proxy;
        var library = CallProxy.Create<ILibraryManager>((m, _) => m.Name == "GetItemById" ? movie : null).Proxy;
        var sessions = CallProxy.Create<ISessionManager>((m, _) => m.Name == "get_Sessions" ? Array.Empty<SessionInfo>() : null).Proxy;

        var filter = new PlaybackInfoFilter(
            users,
            library,
            sources,
            stats,
            registry,
            recorder,
            sessions,
            activity,
            CallProxy.Create<ICompatibilityWriter>().Proxy,
            NullLogger<PlaybackInfoFilter>.Instance);

        var profile = new DeviceProfile { Name = "MultiVersionClient" };

        // Known deviceId -> passes request through unchanged, keeps device scope open for the action.
        DeviceProfile? profileWithDevice = null;
        var withDeviceCtx = await RunPlaybackInfo(
            filter,
            user,
            "Jellyfin Web",
            "known-device",
            movie.Id,
            audio: 1,
            subtitle: -1,
            dto: new SimplePlaybackInfoDto { AudioStreamIndex = 1, SubtitleStreamIndex = -1, DeviceProfile = profile },
            insideAction: () =>
            {
                if (PlaybackDevice.TryGet(movie.Id, "ver-1080p", out var seen, out _))
                {
                    profileWithDevice = seen;
                }
            });

        Assert.Equal(1, withDeviceCtx.ActionArguments["audioStreamIndex"]);
        Assert.Equal(-1, withDeviceCtx.ActionArguments["subtitleStreamIndex"]);
        Assert.False(withDeviceCtx.ActionArguments.ContainsKey("mediaSourceId"));
        Assert.Same(profile, profileWithDevice);

        // Missing deviceId (and no session) -> passes request through unchanged AND drops device scope before action runs.
        var sawDeviceWithoutId = true;
        var withoutDeviceCtx = await RunPlaybackInfo(
            filter,
            user,
            "Jellyfin Web",
            deviceId: null,
            movie.Id,
            audio: 1,
            subtitle: -1,
            dto: new SimplePlaybackInfoDto { AudioStreamIndex = 1, SubtitleStreamIndex = -1, DeviceProfile = profile },
            insideAction: () => sawDeviceWithoutId = PlaybackDevice.TryGet(movie.Id, "ver-1080p", out var seen, out _) && seen is not null);

        Assert.Equal(1, withoutDeviceCtx.ActionArguments["audioStreamIndex"]);
        Assert.Equal(-1, withoutDeviceCtx.ActionArguments["subtitleStreamIndex"]);
        Assert.False(sawDeviceWithoutId);
    }

    // #27: Anime Special in Season 00 inherits Series.OriginalLanguage / Anime library usual language, and MemoryScope.Season isolates Season 00 from Season 01.
    [Fact]
    public void AnimeSpecialInSeasonZeroInheritsSeriesOriginalLanguageAndSeasonScopeIsolatesFromSeasonOne()
    {
        var config = CreateWebConfig();
        config.Starter.Enabled = true;
        _host.CreatePlugin(config);

        var user = ApiSafetyHost.Person();
        var animeLibrary = new CollectionFolder { Id = Ids.Anime, Name = "Anime" };
        var seriesWithLang = new Series { Id = Guid.NewGuid(), Name = "Dragon Ball Super", OriginalLanguage = "ja", ParentId = animeLibrary.Id };
        var seriesWithoutLang = new Series { Id = Guid.NewGuid(), Name = "Mystery OVA", OriginalLanguage = null, ParentId = animeLibrary.Id };
        var season00Id = Guid.NewGuid();
        var season01Id = Guid.NewGuid();

        var special = new Episode
        {
            Id = Guid.NewGuid(),
            Name = "Dragon Ball Super: Broly",
            SeriesId = seriesWithLang.Id,
            SeasonId = season00Id,
            SeriesName = seriesWithLang.Name,
            SeasonName = "Specials",
            ParentId = animeLibrary.Id,
        };
        var season01Episode = new Episode
        {
            Id = Guid.NewGuid(),
            Name = "Episode 1",
            SeriesId = seriesWithLang.Id,
            SeasonId = season01Id,
            SeriesName = seriesWithLang.Name,
            SeasonName = "Season 1",
            ParentId = animeLibrary.Id,
        };
        var ovaSpecial = new Episode
        {
            Id = Guid.NewGuid(),
            Name = "OVA Special",
            SeriesId = seriesWithoutLang.Id,
            SeasonId = Guid.NewGuid(),
            SeriesName = seriesWithoutLang.Name,
            SeasonName = "Specials",
            ParentId = animeLibrary.Id,
        };

        var library = CallProxy.Create<ILibraryManager>((m, args) => m.Name switch
        {
            "GetItemById" => ((Guid)args[0]!) switch
            {
                var id when id == seriesWithLang.Id => seriesWithLang,
                var id when id == seriesWithoutLang.Id => seriesWithoutLang,
                var id when id == animeLibrary.Id => animeLibrary,
                _ => null,
            },
            "GetCollectionFolders" => new List<Folder> { animeLibrary },
            _ => null,
        }).Proxy;

        var collections = CallProxy.Create<ICollectionManager>((m, _) =>
            m.Name == "GetCollectionsContainingItem" ? Array.Empty<BoxSet>() : null).Proxy;

        var facts = new FakeLibraryFacts();
        facts.Set(Ctx.Facts(Ids.Anime, "Anime", detected: true, usual: "ja"));

        var store = new FakePersonStore();
        var person = Ctx.Person(new[] { "en" }, new[] { "en" });
        person.Everyday.Memory = MemoryScope.Season;
        store.Save(person);

        using var builder = new ItemContextBuilder(library, collections, facts, store: store);
        var specialCtx = builder.Build(special, user);
        var s01Ctx = builder.Build(season01Episode, user);
        var ovaCtx = builder.Build(ovaSpecial, user);

        // Season 00 special inherits Series.OriginalLanguage = "ja", and OVA without Series.OriginalLanguage inherits Anime library usual language "ja".
        Assert.Equal("ja", specialCtx.OriginalLanguage);
        Assert.Null(ovaCtx.OriginalLanguage);
        Assert.Equal("ja", ovaCtx.Library?.UsualOriginalLanguage);

        var ovaResolved = Ctx.Resolve(person, Plugin.Instance!.Configuration, ovaCtx);
        Assert.True(ovaResolved.LibraryIsOriginalAudio);
        Assert.Equal("ja", ovaResolved.LibraryUsualOriginalLanguage);

        // Recording a manual change on Season 00 under MemoryScope.Season targets Season 00 and never leaks to Season 01.
        var resolver = CallProxy.Create<IProfileResolver>((m, args) =>
        {
            if (m.Name != "Resolve") return null;
            var item = args.OfType<BaseItem>().Single();
            var ctx = builder.Build(item, user);
            return Ctx.Resolve(store.TryGet(user.Id)!, Plugin.Instance!.Configuration, ctx);
        }).Proxy;
        var recorder = new TrackChangeRecorder(resolver, store, new ListActivityLog(), NullLogger<TrackChangeRecorder>.Instance);
        var source = MultiAudioAndSubSource();

        var saved = recorder.Record(user, special, source, audioIndex: 5, subtitleIndex: 4, previousAudio: 2, previousSubtitle: 4, client: "Jellyfin Web");
        Assert.NotNull(saved);

        var storedOverride = Assert.Single(store.TryGet(user.Id)!.Overrides);
        Assert.Equal(OverrideScope.Season, storedOverride.Scope);
        Assert.Equal(Ids.N(season00Id), storedOverride.ItemId);

        var specialResolved = Ctx.Resolve(store.TryGet(user.Id)!, Plugin.Instance!.Configuration, specialCtx);
        var season01Resolved = Ctx.Resolve(store.TryGet(user.Id)!, Plugin.Instance!.Configuration, s01Ctx);
        Assert.Equal("fr", specialResolved.Manual?.Audio?.Language);
        Assert.Null(season01Resolved.Manual);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static PluginConfiguration CreateWebConfig()
    {
        var config = new PluginConfiguration
        {
            ConfigVersion = PluginConfiguration.CurrentVersion,
            CorrectAfterStart = CorrectAfterStartMode.Off,
        };
        var web = config.FindAppMode("Jellyfin Web");
        if (web is not null)
        {
            web.Mode = AppModeKind.ReplaceOnAutoplay;
            web.RememberPrePlayChoices = true;
        }
        else
        {
            config.AppModes.Add(new AppMode
            {
                Client = "Jellyfin Web",
                Mode = AppModeKind.ReplaceOnAutoplay,
                RememberPrePlayChoices = true,
            });
        }

        return config;
    }

    private static MediaSourceInfo MultiAudioAndSubSource() => new()
    {
        Id = "multi-source",
        Path = "/media/Shows/Show/S01E01.mkv",
        DefaultAudioStreamIndex = 2,
        DefaultSubtitleStreamIndex = 4,
        MediaStreams = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
            new() { Index = 1, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2 },
            new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "spa", Codec = "subrip", Title = "Spanish" },
            new() { Index = 4, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", Title = "Full dialogue" },
            new() { Index = 5, Type = MediaStreamType.Audio, Language = "fre", Codec = "aac", Channels = 2 },
        },
    };

    private static async Task<ActionExecutingContext> RunPlaybackInfo(
        PlaybackInfoFilter filter,
        User user,
        string client,
        string? deviceId,
        Guid itemId,
        int? audio = null,
        int? subtitle = null,
        object? dto = null,
        Action? insideAction = null)
    {
        var claims = new List<Claim>
        {
            new(ClaimsHelper.UserIdClaim, user.Id.ToString()),
            new(ClaimsHelper.ClientClaim, client),
        };
        if (!string.IsNullOrEmpty(deviceId))
        {
            claims.Add(new Claim(ClaimsHelper.DeviceIdClaim, deviceId));
        }

        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "edge")) };
        var action = new ActionContext(
            http,
            new RouteData(),
            new ControllerActionDescriptor { ControllerName = "MediaInfo", ActionName = "GetPostedPlaybackInfo" },
            new ModelStateDictionary());
        var args = new Dictionary<string, object?> { ["itemId"] = itemId };
        if (audio.HasValue) args["audioStreamIndex"] = audio.Value;
        if (subtitle.HasValue) args["subtitleStreamIndex"] = subtitle.Value;
        if (dto is not null) args["playbackInfoDto"] = dto;

        var ctx = new ActionExecutingContext(action, new List<IFilterMetadata>(), args, new object());
        await filter.OnActionExecutionAsync(ctx, () =>
        {
            insideAction?.Invoke();
            return Task.FromResult(new ActionExecutedContext(action, new List<IFilterMetadata>(), new object()));
        });
        return ctx;
    }

    private sealed class SimplePlaybackInfoDto
    {
        public int? AudioStreamIndex { get; set; }
        public int? SubtitleStreamIndex { get; set; }
        public string? MediaSourceId { get; set; }
        public DeviceProfile? DeviceProfile { get; set; }
    }
}
