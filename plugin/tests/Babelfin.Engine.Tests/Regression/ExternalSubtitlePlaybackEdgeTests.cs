using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Playback;
using Jellyfin.Plugin.Babelfin.Resolution;
using Jellyfin.Plugin.Babelfin.Settings;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Fx = Babelfin.Engine.Tests.Selection.Fx;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// Edge-case tests for newly added/removed external subtitles, stream-index shifts, and PlaybackInfoFilter
/// manual-choice detection and client quirks (E1 #1–6, E2 #7–13).
/// </summary>
[Collection(ProcessGlobalsCollection.Name)]
public sealed class ExternalSubtitlePlaybackEdgeTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 19, 16, 30, 0, DateTimeKind.Utc);
    private readonly LocalStorageTestHost _host = new();

    public void Dispose() => _host.Dispose();

    // -------------------------------------------------------------------------
    // E1 — Newly Added/Removed External Subtitles & Stream-Index Shifts (#1–6)
    // -------------------------------------------------------------------------

    // #1: Exact Broly failure — external .srt inserted at index 0 shifts video 0->1 and audio 1->2.
    [Fact]
    public async Task BrolyExternalSrtInsertedAtIndexZeroShiftsStreamsAndStaleRequestIsReplacedNotRememberedOff()
    {
        var h = CreateHarness();
        var item = h.MovieItem;

        // Before download: [0: Video, 1: Audio (jpn)], no subtitles -> item page populated with 1/-1.
        h.Now = T0;
        h.Serve(item, BrolyBeforeDownload(), decisionAudio: 1, decisionSub: -1);

        // External .eng.srt downloaded at index 0 -> shifts video to 1 and audio to 2; Babelfin picks 2/0.
        h.SourceFactory = _ => BrolyAfterDownloadAtZero();
        h.DecisionFactory = _ => new TrackDecision(2, 0, Array.Empty<string>());
        h.Now = T0.AddSeconds(10);
        h.Serve(item, BrolyAfterDownloadAtZero(), decisionAudio: 2, decisionSub: 0);

        // User clicks Continue/Resume > PickerUseTime later; jellyfin-web pre-fetches 2/0, then sends stale DOM (1, -1) where 1 is now Video.
        h.Now = T0.AddSeconds(20);
        h.Serve(item, BrolyAfterDownloadAtZero(), decisionAudio: 2, decisionSub: 0);
        h.Now = T0.AddSeconds(20).AddMilliseconds(50);

        var dto = new FakePlaybackInfoDto { AudioStreamIndex = 1, SubtitleStreamIndex = -1, MediaSourceId = h.SourceId };
        var ctx = await h.Request(item, audio: 1, subtitle: -1, dto: dto);

        Assert.Equal(2, ctx.ActionArguments["audioStreamIndex"]);
        Assert.Equal(0, ctx.ActionArguments["subtitleStreamIndex"]);
        Assert.Equal(2, dto.AudioStreamIndex);
        Assert.Equal(0, dto.SubtitleStreamIndex);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);

        var play = h.Registry.Get(h.Session.Id)!;
        Assert.Equal(2, play.ExpectedAudio);
        Assert.Equal(0, play.ExpectedSubtitle);
        Assert.False(play.ManualChanged);
        Assert.DoesNotContain(h.Logs, l => l.Message.Contains("a manual choice", StringComparison.Ordinal));
        Assert.Contains(h.Logs, l => l.Level == LogLevel.Information && l.Message.Contains("stale stream indices", StringComparison.Ordinal));
    }

    // #2: External .srt appended at end (no audio shift) after prior serve had no subtitles -> stale (1, -1) must not poison SubtitlesOff.
    [Fact]
    public async Task ExternalSrtAppendedWithoutAudioShiftStaleContinueWatchingDoesNotPoisonSubtitlesOff()
    {
        var h = CreateHarness();
        var item = h.MovieItem;

        // Prior serve had no subtitle tracks at all: [0: Video, 1: Audio (jpn)] -> served 1/-1.
        h.Now = T0;
        h.Serve(item, BrolyBeforeDownload(), decisionAudio: 1, decisionSub: -1);

        // External .eng.srt appended at index 2 (audio remains at 1!): [0: Video, 1: Audio (jpn), 2: Sub (eng, ext)].
        h.SourceFactory = _ => BrolyAfterDownloadAppended();
        h.DecisionFactory = _ => new TrackDecision(1, 2, Array.Empty<string>());

        // Rapid pre-fetches right before Continue Watching (< PickerUseTime), then stale (1, -1) where audio=1 is still valid Audio.
        h.Now = T0.AddSeconds(24);
        h.Serve(item, BrolyAfterDownloadAppended(), decisionAudio: 1, decisionSub: 2);
        h.Now = T0.AddSeconds(25);
        h.Serve(item, BrolyAfterDownloadAppended(), decisionAudio: 1, decisionSub: 2);
        h.Now = T0.AddSeconds(25).AddMilliseconds(50);

        var ctx = await h.Request(item, audio: 1, subtitle: -1);

        Assert.Equal(1, ctx.ActionArguments["audioStreamIndex"]);
        Assert.Equal(2, ctx.ActionArguments["subtitleStreamIndex"]);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);

        var play = h.Registry.Get(h.Session.Id)!;
        Assert.Equal(1, play.ExpectedAudio);
        Assert.Equal(2, play.ExpectedSubtitle);
        Assert.False(play.ManualChanged);
    }

    // #3: External .ass downloaded while item page stayed open > PickerUseTime with NO page refresh -> clicking Play with -1 picks up new sub.
    [Fact]
    public async Task ExternalAssDownloadedWhileItemPageStayedOpenPastPickerUseTimePicksUpNewSub()
    {
        var h = CreateHarness();
        var item = h.MovieItem;

        // Item page opened at T0 with no subtitles.
        h.Now = T0;
        h.Serve(item, BrolyBeforeDownload(), decisionAudio: 1, decisionSub: -1);

        // External .ass arrives while page stayed open for 30s (> PickerUseTime = 5s); no intermediate page refresh happened.
        MediaSourceInfo AfterAss() => new()
        {
            Id = h.SourceId,
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = 2,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "ass", IsExternal = true, Path = "/media/Movies/Broly.eng.ass" },
            },
        };

        h.SourceFactory = _ => AfterAss();
        h.DecisionFactory = _ => new TrackDecision(1, 2, Array.Empty<string>());

        // User clicks Play directly with stale page dropdown values (1, -1).
        h.Now = T0.AddSeconds(30);
        var ctx = await h.Request(item, audio: 1, subtitle: -1);

        Assert.Equal(1, ctx.ActionArguments["audioStreamIndex"]);
        Assert.Equal(2, ctx.ActionArguments["subtitleStreamIndex"]);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);

        var play = h.Registry.Get(h.Session.Id)!;
        Assert.Equal(1, play.ExpectedAudio);
        Assert.Equal(2, play.ExpectedSubtitle);
        Assert.False(play.ManualChanged);
    }

    // #4: External subtitle REMOVED after prior playback (indices shift back down 2->1, old sub index gone) -> no crash, no bogus descriptor.
    [Fact]
    public async Task ExternalSubtitleRemovedShiftingIndicesDownDoesNotCrashOrRecordBogusDescriptor()
    {
        var h = CreateHarness();
        var item = h.MovieItem;

        // Before removal: [0: Sub (eng, ext), 1: Video, 2: Audio (jpn), 3: Sub (spa, emb)].
        MediaSourceInfo BeforeRemoval() => new()
        {
            Id = h.SourceId,
            DefaultAudioStreamIndex = 2,
            DefaultSubtitleStreamIndex = 0,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Broly.eng.srt" },
                new() { Index = 1, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "spa", Codec = "subrip" },
            },
        };

        // After removal: indices shift back down -> [0: Video, 1: Audio (jpn), 2: Sub (spa, emb)].
        MediaSourceInfo AfterRemoval() => new()
        {
            Id = h.SourceId,
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Language = "spa", Codec = "subrip" },
            },
        };

        h.Now = T0;
        h.Serve(item, BeforeRemoval(), decisionAudio: 2, decisionSub: 0);

        h.SourceFactory = _ => AfterRemoval();
        h.DecisionFactory = _ => new TrackDecision(1, -1, Array.Empty<string>());
        h.Now = T0.AddSeconds(15);

        // Stale client sends audio=2 (now Spanish subtitle!) and subtitle=3 (now out of range!).
        var ctx = await h.Request(item, audio: 2, subtitle: 3);

        Assert.Equal(1, ctx.ActionArguments["audioStreamIndex"]);
        Assert.Equal(-1, ctx.ActionArguments["subtitleStreamIndex"]);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);

        // Even if only subtitle is stale/out-of-range while audio=1 is valid, it must not crash or record bogus memory.
        h.Now = T0.AddSeconds(20);
        var ctx2 = await h.Request(item, audio: 1, subtitle: 3);
        Assert.Equal(1, ctx2.ActionArguments["audioStreamIndex"]);
        Assert.Equal(-1, ctx2.ActionArguments["subtitleStreamIndex"]);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);
    }

    // #5: External subtitle added mid-play, session stops, then immediately resumes same item -> fresh PlayStreams and picks up new external sub.
    [Fact]
    public async Task ExternalSubtitleAddedMidPlayThenStoppedAndResumedUsesFreshPlayStreamsAndNewSub()
    {
        var h = CreateHarness();
        var item = h.MovieItem;

        // Play 1 starts before download (no subtitles).
        h.SourceFactory = _ => BrolyBeforeDownload();
        h.DecisionFactory = _ => new TrackDecision(1, -1, Array.Empty<string>());
        h.Now = T0;
        h.Serve(item, BrolyBeforeDownload(), decisionAudio: 1, decisionSub: -1);
        h.Now = T0.AddSeconds(6);
        await h.Request(item, audio: 1, subtitle: -1);
        h.Report(item, audio: 1, subtitle: -1);

        var firstStreams = h.Registry.Get(h.Session.Id)!.Streams!;
        Assert.Equal(PlayStreams.FingerprintOf(BrolyBeforeDownload()), firstStreams.Fingerprint);

        // Mid-play, external .eng.srt is downloaded at index 0.
        h.SourceFactory = _ => BrolyAfterDownloadAtZero();
        h.DecisionFactory = _ => new TrackDecision(2, 0, Array.Empty<string>());

        // Session stops and immediately resumes the same item 2 seconds later.
        h.Now = T0.AddSeconds(30);
        h.Stop(item);
        Assert.Null(h.Registry.Get(h.Session.Id)!.Streams);

        h.Now = T0.AddSeconds(32);
        var resumeCtx = await h.Request(item, audio: 1, subtitle: -1);

        Assert.Equal(2, resumeCtx.ActionArguments["audioStreamIndex"]);
        Assert.Equal(0, resumeCtx.ActionArguments["subtitleStreamIndex"]);

        var resumedPlay = h.Registry.Get(h.Session.Id)!;
        Assert.NotNull(resumedPlay.Streams);
        Assert.NotEqual(firstStreams.Fingerprint, resumedPlay.Streams!.Fingerprint);
        Assert.Equal(PlayStreams.FingerprintOf(BrolyAfterDownloadAtZero()), resumedPlay.Streams.Fingerprint);
        Assert.Equal(2, resumedPlay.ExpectedAudio);
        Assert.Equal(0, resumedPlay.ExpectedSubtitle);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);
    }

    // #6: External sub in Subs/ or Subtitles/<stem>/ vs multi-dot sidecars end-to-end through StreamMapper -> EngineTrackDecider -> TrackChoiceApplier.SettleSubtitleScores.
    [Fact]
    public void ExternalSubtitlesInSubfoldersAndMultiDotSidecarsResolveEndToEndThroughMapperDeciderAndScores()
    {
        var user = ApiSafetyHost.Person();
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Dragon Ball Super: Broly" };
        var resolved = Ctx.Resolve(Ctx.Person(), null, Ctx.Movie(original: "ja")) with
        {
            Profile = Fx.OriginalAudio("en") with { Sdh = Jellyfin.Plugin.Babelfin.Engine.Selection.Preference.Avoid },
        };
        var resolver = CallProxy.Create<IProfileResolver>((m, _) => m.Name == "Resolve" ? resolved : null).Proxy;
        var decider = new EngineTrackDecider(resolver, NullLogger<EngineTrackDecider>.Instance);
        var stats = new DecoratorStats(() => T0);
        var applier = new TrackChoiceApplier(decider, stats, NullLogger.Instance);

        // Case A: Subfolder subtitles with null Language metadata (hints come purely from Subs/ and Subtitles/<stem>/ paths) and tied Jellyfin scores.
        var subfolderSource = new MediaSourceInfo
        {
            Id = "subfolders",
            Path = "/media/Movies/Dragon Ball Super Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = 2,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Language = null, Codec = "subrip", IsExternal = true, Score = 10, Path = "/media/Movies/Subtitles/Dragon Ball Super Broly/1_eng_forced.srt" },
                new() { Index = 3, Type = MediaStreamType.Subtitle, Language = null, Codec = "subrip", IsExternal = true, Score = 10, Path = "/media/Movies/Subs/2_English.srt" },
            },
        };

        var mappedSubfolder = StreamMapper.Map(subfolderSource.MediaStreams, subfolderSource.Path);
        Assert.Equal(".eng.forced.srt", mappedSubfolder.Single(t => t.Index == 2).FileName);
        Assert.Equal(".English.srt", mappedSubfolder.Single(t => t.Index == 3).FileName);

        applier.Apply(movie, subfolderSource, user);
        Assert.Equal(1, subfolderSource.DefaultAudioStreamIndex);
        Assert.Equal(3, subfolderSource.DefaultSubtitleStreamIndex);
        Assert.Equal(10, subfolderSource.MediaStreams[2].Score);
        Assert.Equal(11, subfolderSource.MediaStreams[3].Score);

        // Case B: Multi-dot sidecars (.en.forced.srt, .2.eng.hi.ass, .eng.default.srt) with tied Jellyfin scores -> full non-SDH wins.
        var multiDotSource = new MediaSourceInfo
        {
            Id = "multidot",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = 2,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Language = null, Codec = "subrip", IsExternal = true, Score = 50, Path = "/media/Movies/Broly.en.forced.srt" },
                new() { Index = 3, Type = MediaStreamType.Subtitle, Language = null, Codec = "ass", IsExternal = true, Score = 50, Path = "/media/Movies/Broly.2.eng.hi.ass" },
                new() { Index = 4, Type = MediaStreamType.Subtitle, Language = null, Codec = "subrip", IsExternal = true, Score = 50, Path = "/media/Movies/Broly.eng.default.srt" },
            },
        };

        applier.Apply(movie, multiDotSource, user);
        Assert.Equal(4, multiDotSource.DefaultSubtitleStreamIndex);
        Assert.Equal(50, multiDotSource.MediaStreams[2].Score);
        Assert.Equal(50, multiDotSource.MediaStreams[3].Score);
        Assert.Equal(51, multiDotSource.MediaStreams[4].Score);
    }

    // -------------------------------------------------------------------------
    // E2 — PlaybackInfoFilter Manual-Choice Detection & Client Quirks (#7–13)
    // -------------------------------------------------------------------------

    // #7: Same-item Resume/Continue within autoplay window is never autoplay; distinguishes stale pre-refresh (oldAudio, -1) from real pre-play toggle.
    [Fact]
    public async Task SameItemResumeWithinAutoplayWindowIsNeverAutoplayAndDistinguishesStaleFromRealToggle()
    {
        var h = CreateHarness();
        var item = h.MovieItem;

        // Play item before download, then stop.
        h.SourceFactory = _ => BrolyBeforeDownload();
        h.DecisionFactory = _ => new TrackDecision(1, -1, Array.Empty<string>());
        h.Now = T0;
        h.Serve(item, BrolyBeforeDownload(), decisionAudio: 1, decisionSub: -1);
        h.Now = T0.AddSeconds(6);
        await h.Request(item, audio: 1, subtitle: -1);
        h.Report(item, audio: 1, subtitle: -1);
        h.Now = T0.AddSeconds(15);
        h.Stop(item);

        // Within AutoplayWindowSeconds (default 30s), external sub arrives and is served as 2/0; Resume sends stale (1, -1).
        h.SourceFactory = _ => BrolyAfterDownloadAtZero();
        h.DecisionFactory = _ => new TrackDecision(2, 0, Array.Empty<string>());
        h.Now = T0.AddSeconds(18);
        h.Serve(item, BrolyAfterDownloadAtZero(), decisionAudio: 2, decisionSub: 0);

        h.Now = T0.AddSeconds(25); // 10s after stop (inside autoplay window, same item!).
        var staleResume = await h.Request(item, audio: 1, subtitle: -1);
        Assert.Equal(2, staleResume.ActionArguments["audioStreamIndex"]);
        Assert.Equal(0, staleResume.ActionArguments["subtitleStreamIndex"]);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);

        // Now start and stop on the NEW layout (2/0), then within autoplay window user genuinely toggles subtitles off on the refreshed picker (2, -1).
        h.Report(item, audio: 2, subtitle: 0);
        h.Now = T0.AddSeconds(40);
        h.Stop(item);

        h.Now = T0.AddSeconds(46); // 6s after stop, same item (NOT autoplay), served picker 2/0 at T0+18s matches current layout.
        var realToggle = await h.Request(item, audio: 2, subtitle: -1);
        Assert.Equal(2, realToggle.ActionArguments["audioStreamIndex"]);
        Assert.Equal(-1, realToggle.ActionArguments["subtitleStreamIndex"]);

        var saved = Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!;
        Assert.True(saved.SubtitlesOff);
        Assert.Null(saved.Audio);
    }

    // #8: Invalid/wrong-type AudioStreamIndex paired with SubtitleStreamIndex=-1 (or invalid subtitle index paired with valid audio) invalidates manual suspicion.
    [Fact]
    public async Task InvalidOrWrongTypeStreamPairedWithOtherStreamInvalidatesPrePlayManualSuspicion()
    {
        var h = CreateHarness();
        var item = h.EpisodeItem;
        h.SourceFactory = _ => StandardMultiTrackSource();
        h.DecisionFactory = _ => new TrackDecision(2, 4, Array.Empty<string>());

        // Serve current layout (2/4) > PickerUseTime ago so a normal differing request would be treated as Manual.
        h.Now = T0;
        h.Serve(item, StandardMultiTrackSource(), decisionAudio: 2, decisionSub: 4);

        // Case A: AudioStreamIndex=0 (Video!) paired with SubtitleStreamIndex=-1 (Off).
        h.Now = T0.AddSeconds(20);
        var badAudio = await h.Request(item, audio: 0, subtitle: -1);
        Assert.Equal(2, badAudio.ActionArguments["audioStreamIndex"]);
        Assert.Equal(4, badAudio.ActionArguments["subtitleStreamIndex"]);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);

        // Case B: Valid AudioStreamIndex=2 paired with SubtitleStreamIndex=1 (Audio, wrong type!).
        h.Now = T0.AddSeconds(25);
        var badSub = await h.Request(item, audio: 2, subtitle: 1);
        Assert.Equal(2, badSub.ActionArguments["audioStreamIndex"]);
        Assert.Equal(4, badSub.ActionArguments["subtitleStreamIndex"]);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);

        Assert.DoesNotContain(h.Logs, l => l.Message.Contains("a manual choice", StringComparison.Ordinal));
    }

    // #9: Single-stream explicit PlaybackInfo (only SubtitleStreamIndex=-1 with null audio, and only AudioStreamIndex=5 with null subtitle).
    [Fact]
    public async Task SingleStreamExplicitPlaybackInfoComparesReplacesAndRecordsOnlyNamedStream()
    {
        // Part 1: SubtitleStreamIndex=-1 only (null audio) on Jellyfin Web -> records ONLY SubtitlesOff=true, keeps audio=2.
        var hSub = CreateHarness();
        hSub.SourceFactory = _ => StandardMultiTrackSource();
        hSub.DecisionFactory = _ => new TrackDecision(2, 4, Array.Empty<string>());
        hSub.Now = T0;
        hSub.Serve(hSub.EpisodeItem, StandardMultiTrackSource(), decisionAudio: 2, decisionSub: 4);

        hSub.Now = T0.AddSeconds(20);
        var subOnly = await hSub.Request(hSub.EpisodeItem, audio: null, subtitle: -1);
        Assert.False(subOnly.ActionArguments.ContainsKey("audioStreamIndex"));
        Assert.Equal(-1, subOnly.ActionArguments["subtitleStreamIndex"]);
        var subMemory = Assert.Single(hSub.Store.TryGet(hSub.User.Id)!.Overrides).Manual!;
        Assert.True(subMemory.SubtitlesOff);
        Assert.Null(subMemory.Audio);
        Assert.Equal(2, hSub.Registry.Get(hSub.Session.Id)!.ExpectedAudio);
        Assert.Equal(-1, hSub.Registry.Get(hSub.Session.Id)!.ExpectedSubtitle);

        // Part 2: AudioStreamIndex=5 only (null subtitle) on Jellyfin Web -> records ONLY French audio, leaves subtitle untouched.
        var hAudio = CreateHarness();
        hAudio.SourceFactory = _ => StandardMultiTrackSource();
        hAudio.DecisionFactory = _ => new TrackDecision(2, 4, Array.Empty<string>());
        hAudio.Now = T0;
        hAudio.Serve(hAudio.EpisodeItem, StandardMultiTrackSource(), decisionAudio: 2, decisionSub: 4);

        hAudio.Now = T0.AddSeconds(20);
        var audioOnly = await hAudio.Request(hAudio.EpisodeItem, audio: 5, subtitle: null);
        Assert.Equal(5, audioOnly.ActionArguments["audioStreamIndex"]);
        Assert.False(audioOnly.ActionArguments.ContainsKey("subtitleStreamIndex"));
        var audioMemory = Assert.Single(hAudio.Store.TryGet(hAudio.User.Id)!.Overrides).Manual!;
        Assert.Equal("fr", audioMemory.Audio!.Language);
        Assert.False(audioMemory.SubtitlesOff);
        Assert.Null(audioMemory.Subtitle);
        Assert.Equal(5, hAudio.Registry.Get(hAudio.Session.Id)!.ExpectedAudio);
        Assert.Equal(4, hAudio.Registry.Get(hAudio.Session.Id)!.ExpectedSubtitle);

        // Part 3: Matching single-stream request in ReplaceUnlessManual does not replace; differing single-stream request replaces.
        var hReplace = CreateHarness(client: "Android TV", mode: AppModeKind.ReplaceUnlessManual, rememberPrePlay: false);
        hReplace.SourceFactory = _ => StandardMultiTrackSource();
        hReplace.DecisionFactory = _ => new TrackDecision(2, 4, Array.Empty<string>());
        hReplace.Now = T0;

        var matching = await hReplace.Request(hReplace.EpisodeItem, audio: 2, subtitle: null);
        Assert.Equal(2, matching.ActionArguments["audioStreamIndex"]);
        Assert.False(matching.ActionArguments.ContainsKey("subtitleStreamIndex"));

        var differing = await hReplace.Request(hReplace.EpisodeItem, audio: 1, subtitle: null);
        Assert.Equal(2, differing.ActionArguments["audioStreamIndex"]);
        Assert.Empty(hReplace.Store.TryGet(hReplace.User.Id)!.Overrides);
    }

    // #10: Missing/whitespace deviceId -> GetServed is null, PlayRegistry skips registration, holder.Keep=false, ReplaceUnlessManual still rewrites, Trust passes through.
    [Fact]
    public async Task MissingOrWhitespaceDeviceIdSkipsRegistryAndDeviceScopeWhileStillReplacingOrTrusting()
    {
        var h = CreateHarness(client: "Android TV", mode: AppModeKind.ReplaceUnlessManual, rememberPrePlay: false);
        h.Config.PreferPlayableTracks = true;
        h.SessionVisible = false;
        h.SourceFactory = _ => StandardMultiTrackSource();
        h.DecisionFactory = _ => new TrackDecision(2, 4, Array.Empty<string>());

        // Record a serve for a real device, then verify whitespace deviceId never reads it.
        h.Serve(h.EpisodeItem, StandardMultiTrackSource(), decisionAudio: 2, decisionSub: 4);
        Assert.Null(h.Stats.GetServed(h.User.Id, h.EpisodeItem.Id, h.SourceId, "   ", h.Session.Client));
        Assert.Null(h.Stats.GetServed(h.User.Id, h.EpisodeItem.Id, h.SourceId, null, h.Session.Client));

        bool? sawDeviceInReplaceAction = null;
        var dtoReplace = new FakePlaybackInfoDto
        {
            AudioStreamIndex = 1,
            SubtitleStreamIndex = 3,
            DeviceProfile = new DeviceProfile { Name = "AndroidTV" },
        };
        var replaceCtx = await h.Request(
            h.EpisodeItem,
            audio: 1,
            subtitle: 3,
            deviceIdOverride: "   ",
            dto: dtoReplace,
            insideAction: () => sawDeviceInReplaceAction = PlaybackDevice.TryGet(h.EpisodeItem.Id, h.SourceId, out var p, out _) && p is not null);

        Assert.Equal(2, replaceCtx.ActionArguments["audioStreamIndex"]);
        Assert.Equal(4, replaceCtx.ActionArguments["subtitleStreamIndex"]);
        Assert.False(sawDeviceInReplaceAction);
        Assert.Null(h.Registry.GetPending("   ", h.Session.Client, h.EpisodeItem.Id));
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);

        // Trust mode with missing deviceId passes through unchanged, skips registry, drops device scope, no pre-play memory.
        h.Config.FindAppMode("Android TV")!.Mode = AppModeKind.Trust;
        bool? sawDeviceInTrustAction = null;
        var dtoTrust = new FakePlaybackInfoDto
        {
            AudioStreamIndex = 1,
            SubtitleStreamIndex = 3,
            DeviceProfile = new DeviceProfile { Name = "AndroidTV" },
        };
        var trustCtx = await h.Request(
            h.EpisodeItem,
            audio: 1,
            subtitle: 3,
            deviceIdOverride: string.Empty,
            dto: dtoTrust,
            insideAction: () => sawDeviceInTrustAction = PlaybackDevice.TryGet(h.EpisodeItem.Id, h.SourceId, out var p, out _) && p is not null);

        Assert.Equal(1, trustCtx.ActionArguments["audioStreamIndex"]);
        Assert.Equal(3, trustCtx.ActionArguments["subtitleStreamIndex"]);
        Assert.False(sawDeviceInTrustAction);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);
    }

    // #11: Identical stale post-download (1, -1) across Jellyfin Web (ReplaceOnAutoplay), Android TV (ReplaceUnlessManual), and unknown client (UnknownAppMode=Trust).
    [Fact]
    public async Task IdenticalStalePostDownloadRequestAcrossJellyfinWebAndroidTvAndUnknownTrustClient()
    {
        // 1. Jellyfin Web (ReplaceOnAutoplay, pre-play memory ON) -> replaced to 2/0, no false SubtitlesOff.
        var web = CreateHarness(client: "Jellyfin Web", mode: AppModeKind.ReplaceOnAutoplay, rememberPrePlay: true);
        web.Now = T0;
        web.Serve(web.MovieItem, BrolyBeforeDownload(), decisionAudio: 1, decisionSub: -1);
        web.SourceFactory = _ => BrolyAfterDownloadAtZero();
        web.DecisionFactory = _ => new TrackDecision(2, 0, Array.Empty<string>());
        web.Now = T0.AddSeconds(10);
        web.Serve(web.MovieItem, BrolyAfterDownloadAtZero(), decisionAudio: 2, decisionSub: 0);
        web.Now = T0.AddSeconds(20);
        var webCtx = await web.Request(web.MovieItem, audio: 1, subtitle: -1);
        Assert.Equal(2, webCtx.ActionArguments["audioStreamIndex"]);
        Assert.Equal(0, webCtx.ActionArguments["subtitleStreamIndex"]);
        Assert.Empty(web.Store.TryGet(web.User.Id)!.Overrides);

        // 2. Android TV (ReplaceUnlessManual, pre-play memory OFF) -> replaced to 2/0, no false SubtitlesOff.
        var tv = CreateHarness(client: "Android TV", mode: AppModeKind.ReplaceUnlessManual, rememberPrePlay: false);
        tv.Now = T0;
        tv.Serve(tv.MovieItem, BrolyBeforeDownload(), decisionAudio: 1, decisionSub: -1);
        tv.SourceFactory = _ => BrolyAfterDownloadAtZero();
        tv.DecisionFactory = _ => new TrackDecision(2, 0, Array.Empty<string>());
        tv.Now = T0.AddSeconds(10);
        tv.Serve(tv.MovieItem, BrolyAfterDownloadAtZero(), decisionAudio: 2, decisionSub: 0);
        tv.Now = T0.AddSeconds(20);
        var tvCtx = await tv.Request(tv.MovieItem, audio: 1, subtitle: -1);
        Assert.Equal(2, tvCtx.ActionArguments["audioStreamIndex"]);
        Assert.Equal(0, tvCtx.ActionArguments["subtitleStreamIndex"]);
        Assert.Empty(tv.Store.TryGet(tv.User.Id)!.Overrides);

        // 3. Unknown client (UnknownAppMode=Trust) -> trusted/kept untouched (1, -1), NOT remembered as SubtitlesOff.
        var unknown = CreateHarness(client: "CustomPlayer", mode: null, rememberPrePlay: false, unknownAppMode: AppModeKind.Trust);
        unknown.Now = T0;
        unknown.Serve(unknown.MovieItem, BrolyBeforeDownload(), decisionAudio: 1, decisionSub: -1);
        unknown.SourceFactory = _ => BrolyAfterDownloadAtZero();
        unknown.DecisionFactory = _ => new TrackDecision(2, 0, Array.Empty<string>());
        unknown.Now = T0.AddSeconds(10);
        unknown.Serve(unknown.MovieItem, BrolyAfterDownloadAtZero(), decisionAudio: 2, decisionSub: 0);
        unknown.Now = T0.AddSeconds(20);
        var unknownCtx = await unknown.Request(unknown.MovieItem, audio: 1, subtitle: -1);
        Assert.Equal(1, unknownCtx.ActionArguments["audioStreamIndex"]);
        Assert.Equal(-1, unknownCtx.ActionArguments["subtitleStreamIndex"]);
        Assert.Empty(unknown.Store.TryGet(unknown.User.Id)!.Overrides);
        Assert.DoesNotContain(unknown.Logs, l => l.Message.Contains("a manual choice", StringComparison.Ordinal));
    }

    // #12: Query-string vs PlaybackInfoDto precedence + negative subtitle index normalization (-1, -2, int.MinValue all equivalent to Off).
    [Fact]
    public async Task QueryStringOverridesDtoPrecedenceAndAllNegativeSubtitleIndicesNormalizeToOff()
    {
        // Negative subtitle normalization in Differs and DiffersFromOwn.
        Assert.False(PlaybackInfoFilter.Differs(2, -1, 2, -1));
        Assert.False(PlaybackInfoFilter.Differs(2, -2, 2, -1));
        Assert.False(PlaybackInfoFilter.Differs(2, int.MinValue, 2, -1));
        Assert.False(PlaybackInfoFilter.Differs(2, -1, 2, int.MinValue));
        Assert.True(PlaybackInfoFilter.Differs(2, -2, 2, 4));
        Assert.True(PlaybackInfoFilter.Differs(2, int.MinValue, 2, 4));

        var h = CreateHarness();
        h.SourceFactory = _ => StandardMultiTrackSource();
        h.DecisionFactory = _ => new TrackDecision(2, -1, Array.Empty<string>());
        h.Now = T0;
        h.Serve(h.EpisodeItem, StandardMultiTrackSource(), decisionAudio: 2, decisionSub: -1);
        h.Now = T0.AddSeconds(20);

        // Sending -2 and int.MinValue when Babelfin chose -1 (Off) must be treated as equal to Off (no replacement, no manual memory).
        foreach (var neg in new[] { -1, -2, int.MinValue })
        {
            var negDto = new FakePlaybackInfoDto { AudioStreamIndex = 2, SubtitleStreamIndex = neg };
            var negCtx = await h.Request(h.EpisodeItem, audio: null, subtitle: null, dto: negDto);
            Assert.False(negCtx.ActionArguments.ContainsKey("subtitleStreamIndex"));
            Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);
        }

        // Query-string takes precedence over DTO when both are supplied: query says audio=5 (French), DTO says audio=2 (Japanese).
        var precedenceDto = new FakePlaybackInfoDto { AudioStreamIndex = 2, SubtitleStreamIndex = -1, MediaSourceId = "wrong-source" };
        var precCtx = await h.Request(h.EpisodeItem, audio: 5, subtitle: -1, mediaSourceId: h.SourceId, dto: precedenceDto);
        Assert.Equal(5, precCtx.ActionArguments["audioStreamIndex"]);
        var remembered = Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!;
        Assert.Equal("fr", remembered.Audio!.Language);
    }

    // #13: Direct Play failure -> transcode retry (EnableDirectPlay=false / lower MaxStreamingBitrate) before play starts echoes app's track without pre-play memory or ManualTrusted.
    [Fact]
    public async Task DirectPlayFailureTranscodeRetryEchoesAppsTrackWithoutPrePlayMemoryOrManualTrusted()
    {
        var h = CreateHarness();
        h.Config.PreferPlayableTracks = true;
        var item = h.EpisodeItem;

        // Device-free choice is 2 (TrueHD 8ch); with Direct Play allowed, app's choice is 1 (AAC 2ch).
        var deviceFree = new TrackDecision(2, 4, Array.Empty<string>());
        var appChoice = new TrackDecision(1, 4, Array.Empty<string>(), DeviceFree: deviceFree);

        h.SourceFactory = _ =>
        {
            var src = StandardMultiTrackSource();
            var directPlayAllowed = PlaybackDevice.TryGet(item.Id, h.SourceId, out var profile, out var limits)
                && profile is not null
                && !limits.DirectPlayDisabled
                && (limits.MaxStreamingBitrate is null || limits.MaxStreamingBitrate >= 20_000_000);
            src.DefaultAudioStreamIndex = directPlayAllowed ? 1 : 2;
            src.DefaultSubtitleStreamIndex = 4;
            return src;
        };
        h.DecisionFactory = src => src.DefaultAudioStreamIndex == 1 ? appChoice : deviceFree;

        // Item page served device-free choice (2/4) earlier.
        h.Now = T0;
        h.Serve(item, StandardMultiTrackSource(), decisionAudio: 2, decisionSub: 4);

        // First PlaybackInfo (Direct Play allowed): Babelfin rewrites 2 -> 1 (app's playable track) and prepares the play.
        h.Now = T0.AddSeconds(20);
        var firstDto = new FakePlaybackInfoDto
        {
            AudioStreamIndex = 2,
            SubtitleStreamIndex = 4,
            EnableDirectPlay = true,
            MaxStreamingBitrate = 40_000_000,
            DeviceProfile = new DeviceProfile { Name = "WebBrowser" },
        };
        var firstCtx = await h.Request(item, audio: 2, subtitle: 4, dto: firstDto);
        Assert.Equal(1, firstCtx.ActionArguments["audioStreamIndex"]);
        Assert.False(h.Registry.Get(h.Session.Id)!.Playing);
        Assert.True(h.Registry.Get(h.Session.Id)!.ExpectedAudioForApp);

        // Direct Play fails before play starts; client retries with EnableDirectPlay=false & lower bitrate, echoing audio=1.
        h.Now = T0.AddSeconds(21);
        var retryDto = new FakePlaybackInfoDto
        {
            AudioStreamIndex = 1,
            SubtitleStreamIndex = 4,
            EnableDirectPlay = false,
            MaxStreamingBitrate = 5_000_000,
            DeviceProfile = new DeviceProfile { Name = "WebBrowser" },
        };
        var retryCtx = await h.Request(item, audio: 1, subtitle: 4, dto: retryDto);

        Assert.Equal(1, retryCtx.ActionArguments["audioStreamIndex"]);
        Assert.Equal(1, retryDto.AudioStreamIndex);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);
        Assert.DoesNotContain(h.Activity.Entries, e => e.Kind == ActivityKinds.ManualTrusted);
        Assert.False(h.Registry.Get(h.Session.Id)!.ManualChanged);
    }

    // -------------------------------------------------------------------------
    // Test fixtures & helpers
    // -------------------------------------------------------------------------

    private static MediaSourceInfo BrolyBeforeDownload() => new()
    {
        Id = "broly-source",
        Path = "/media/Movies/Dragon Ball Super Broly.mkv",
        DefaultAudioStreamIndex = 1,
        DefaultSubtitleStreamIndex = -1,
        MediaStreams = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
            new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
        },
    };

    private static MediaSourceInfo BrolyAfterDownloadAtZero() => new()
    {
        Id = "broly-source",
        Path = "/media/Movies/Dragon Ball Super Broly.mkv",
        DefaultAudioStreamIndex = 2,
        DefaultSubtitleStreamIndex = 0,
        MediaStreams = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Dragon Ball Super Broly.eng.srt" },
            new() { Index = 1, Type = MediaStreamType.Video, Codec = "h264" },
            new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
        },
    };

    private static MediaSourceInfo BrolyAfterDownloadAppended() => new()
    {
        Id = "broly-source",
        Path = "/media/Movies/Dragon Ball Super Broly.mkv",
        DefaultAudioStreamIndex = 1,
        DefaultSubtitleStreamIndex = 2,
        MediaStreams = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
            new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            new() { Index = 2, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Dragon Ball Super Broly.eng.srt" },
        },
    };

    private static MediaSourceInfo StandardMultiTrackSource() => new()
    {
        Id = "broly-source",
        Path = "/media/Shows/Show/S01E01.mkv",
        DefaultAudioStreamIndex = 2,
        DefaultSubtitleStreamIndex = 4,
        MediaStreams = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
            new() { Index = 1, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2 },
            new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "truehd", Channels = 8 },
            new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", Title = "Signs & Songs" },
            new() { Index = 4, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", Title = "Full dialogue" },
            new() { Index = 5, Type = MediaStreamType.Audio, Language = "fre", Codec = "aac", Channels = 2 },
        },
    };

    private EdgeHarness CreateHarness(
        string client = "Jellyfin Web",
        AppModeKind? mode = AppModeKind.ReplaceOnAutoplay,
        bool rememberPrePlay = true,
        AppModeKind unknownAppMode = AppModeKind.Trust)
    {
        var config = new PluginConfiguration
        {
            ConfigVersion = PluginConfiguration.CurrentVersion,
            CorrectAfterStart = CorrectAfterStartMode.Off,
            UnknownAppMode = unknownAppMode,
        };
        if (mode.HasValue)
        {
            var existing = config.FindAppMode(client);
            if (existing is not null)
            {
                existing.Mode = mode.Value;
                existing.RememberPrePlayChoices = rememberPrePlay;
            }
            else
            {
                config.AppModes.Add(new AppMode
                {
                    Client = client,
                    Mode = mode.Value,
                    RememberPrePlayChoices = rememberPrePlay,
                });
            }
        }

        _host.CreatePlugin(config);
        return new EdgeHarness(Plugin.Instance!.Configuration, client);
    }

    private sealed class FakePlaybackInfoDto
    {
        public Guid? UserId { get; set; }
        public int? AudioStreamIndex { get; set; }
        public int? SubtitleStreamIndex { get; set; }
        public string? MediaSourceId { get; set; }
        public DeviceProfile? DeviceProfile { get; set; }
        public int? MaxStreamingBitrate { get; set; }
        public bool? EnableDirectPlay { get; set; }
        public bool? EnableDirectStream { get; set; }
        public bool? AllowVideoStreamCopy { get; set; }
        public bool? AllowAudioStreamCopy { get; set; }
    }

    private sealed class EdgeHarness
    {
        private readonly PlaybackInfoFilter _filter;
        private readonly PlaybackMonitor _monitor;
        internal DateTime Now = T0;
        internal bool SessionVisible = true;
        internal string SourceId = "broly-source";
        internal Func<BaseItem, MediaSourceInfo> SourceFactory = _ => BrolyBeforeDownload();
        internal Func<MediaSourceInfo, TrackDecision> DecisionFactory = s => new TrackDecision(s.DefaultAudioStreamIndex, s.DefaultSubtitleStreamIndex, Array.Empty<string>());
        internal readonly PluginConfiguration Config;
        internal readonly User User = new("Viewer", "Default", "Default") { Id = Ids.Person };
        internal readonly Movie MovieItem = new() { Id = Ids.Item, Name = "Dragon Ball Super: Broly" };
        internal readonly Episode EpisodeItem = new() { Id = Guid.NewGuid(), SeriesId = Ids.Series, SeasonId = Ids.Season, Name = "Episode 1", SeriesName = "Oracle Show" };
        internal readonly FakePersonStore Store = new();
        internal readonly PlayRegistry Registry;
        internal readonly DecoratorStats Stats;
        internal readonly SessionInfo Session;
        internal readonly TrackChangeRecorder Recorder;
        internal readonly ListActivityLog Activity = new();
        internal readonly List<(LogLevel Level, string Message)> Logs = new();

        internal EdgeHarness(PluginConfiguration config, string client)
        {
            Config = config;
            Registry = new PlayRegistry(() => Now);
            Stats = new DecoratorStats(() => Now);

            var person = Ctx.Person(new[] { "en" }, new[] { "en" });
            person.Everyday.Memory = MemoryScope.RestOfShow;
            Store.Save(person);

            var resolver = CallProxy.Create<IProfileResolver>((m, args) =>
            {
                if (m.Name != "Resolve") return null;
                var item = args.OfType<BaseItem>().FirstOrDefault();
                var ctx = item is Episode ep
                    ? Ctx.Episode(name: ep.Name ?? "Episode", seriesName: ep.SeriesName ?? "Show") with { ItemId = ep.Id, SeasonId = ep.SeasonId, SeriesId = ep.SeriesId }
                    : Ctx.Movie(name: item?.Name ?? "Movie") with { ItemId = item?.Id ?? Ids.Item };
                return Ctx.Resolve(Store.TryGet(User.Id)!, Config, ctx);
            }).Proxy;

            Recorder = new TrackChangeRecorder(resolver, Store, Activity, NullLogger<TrackChangeRecorder>.Instance);

            var sources = CallProxy.Create<IMediaSourceManager>((m, args) =>
            {
                if (m.Name != "GetStaticMediaSources") return null;
                var item = args.OfType<BaseItem>().Single();
                var source = SourceFactory(item);
                source.Id = SourceId;
                var decision = DecisionFactory(source);
                source.DefaultAudioStreamIndex = decision.AudioIndex ?? source.DefaultAudioStreamIndex;
                source.DefaultSubtitleStreamIndex = decision.SubtitleIndex ?? source.DefaultSubtitleStreamIndex;
                Stats.Record(User.Id, item.Id, source.Id, new DecisionRecord(Now, 1, -1, decision, DecisionOutcome.Applied), source);
                return new[] { source };
            }).Proxy;

            var users = CallProxy.Create<IUserManager>((m, _) => m.Name == "GetUserById" ? User : null).Proxy;
            var library = CallProxy.Create<ILibraryManager>((m, args) =>
            {
                if (m.Name != "GetItemById") return null;
                var id = (Guid)args[0]!;
                if (id == MovieItem.Id) return MovieItem;
                if (id == EpisodeItem.Id) return EpisodeItem;
                return null;
            }).Proxy;

            Session = new SessionInfo(null!, NullLogger.Instance)
            {
                Id = "edge-session-" + client,
                UserId = User.Id,
                DeviceId = "edge-device-" + client,
                Client = client,
                PlayState = new PlayerStateInfo { MediaSourceId = SourceId },
            };

            var sessions = CallProxy.Create<ISessionManager>((m, _) =>
                m.Name == "get_Sessions" ? (SessionVisible ? new[] { Session } : Array.Empty<SessionInfo>()) : null).Proxy;

            var logger = new CaptureLogger<PlaybackInfoFilter>(Logs);
            _filter = new PlaybackInfoFilter(
                users,
                library,
                sources,
                Stats,
                Registry,
                Recorder,
                sessions,
                Activity,
                CallProxy.Create<ICompatibilityWriter>().Proxy,
                logger);
            _monitor = new PlaybackMonitor(
                sessions,
                Registry,
                Recorder,
                sources,
                users,
                library,
                Activity,
                NullLogger<PlaybackMonitor>.Instance,
                Stats);
        }

        internal void Serve(BaseItem item, MediaSourceInfo source, int? decisionAudio, int? decisionSub)
        {
            source.Id = SourceId;
            source.DefaultAudioStreamIndex = decisionAudio;
            source.DefaultSubtitleStreamIndex = decisionSub;
            var decision = new TrackDecision(decisionAudio, decisionSub, Array.Empty<string>());
            Stats.Record(User.Id, item.Id, source.Id, new DecisionRecord(Now, decisionAudio, decisionSub, decision, DecisionOutcome.Applied), source);
            Stats.RecordResponse(User.Id, source, Session.DeviceId, Session.Client);
        }

        internal async Task<ActionExecutingContext> Request(
            BaseItem item,
            int? audio = null,
            int? subtitle = null,
            string? mediaSourceId = null,
            string? deviceIdOverride = null,
            object? dto = null,
            Action? insideAction = null)
        {
            var claims = new List<Claim>
            {
                new(ClaimsHelper.UserIdClaim, User.Id.ToString()),
                new(ClaimsHelper.ClientClaim, Session.Client),
            };
            var deviceId = deviceIdOverride ?? Session.DeviceId;
            if (!string.IsNullOrEmpty(deviceId))
            {
                claims.Add(new Claim(ClaimsHelper.DeviceIdClaim, deviceId));
            }

            var http = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "edge")),
            };
            var action = new ActionContext(
                http,
                new RouteData(),
                new ControllerActionDescriptor { ControllerName = "MediaInfo", ActionName = "GetPostedPlaybackInfo" },
                new ModelStateDictionary());
            var args = new Dictionary<string, object?> { ["itemId"] = item.Id };
            if (audio.HasValue) args["audioStreamIndex"] = audio.Value;
            if (subtitle.HasValue) args["subtitleStreamIndex"] = subtitle.Value;
            if (mediaSourceId is not null) args["mediaSourceId"] = mediaSourceId;
            if (dto is not null) args["playbackInfoDto"] = dto;

            var context = new ActionExecutingContext(action, new List<IFilterMetadata>(), args, new object());
            await _filter.OnActionExecutionAsync(context, () =>
            {
                insideAction?.Invoke();
                return Task.FromResult(new ActionExecutedContext(action, new List<IFilterMetadata>(), new object()));
            });
            return context;
        }

        internal void Report(BaseItem item, int? audio, int? subtitle)
        {
            Session.PlayState.AudioStreamIndex = audio;
            Session.PlayState.SubtitleStreamIndex = subtitle;
            InvokeMonitor("HandleReport", new PlaybackProgressEventArgs { Session = Session, Item = item, MediaSourceId = SourceId });
        }

        internal void Stop(BaseItem item)
            => InvokeMonitor("OnPlaybackStopped", null, new PlaybackStopEventArgs { Session = Session, Item = item });

        private void InvokeMonitor(string method, params object?[] arguments)
            => typeof(PlaybackMonitor).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_monitor, arguments);
    }

    private sealed class CaptureLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Message)> _entries;
        internal CaptureLogger(List<(LogLevel Level, string Message)> entries) => _entries = entries;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _entries.Add((logLevel, formatter(state, exception)));
    }
}
