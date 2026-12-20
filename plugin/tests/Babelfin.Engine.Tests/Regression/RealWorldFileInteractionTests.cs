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
/// Real-world user file, library, multi-tab, cross-client, upgrade, and Defect 1/2 regression tests (T1–T12).
/// </summary>
[Collection(ProcessGlobalsCollection.Name)]
public sealed class RealWorldFileInteractionTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 20, 18, 0, 0, DateTimeKind.Utc);
    private readonly LocalStorageTestHost _host = new();

    public void Dispose() => _host.Dispose();

    // T1: Remembered Japanese audio override at index 2 on [0:V, 1:eng, 2:jpn] when external .eng.srt inserts at index 0
    // ([0:Sub eng, 1:V, 2:eng, 3:jpn]): EngineTrackDecider matches shifted Japanese audio at 3 AND picks new English sub at 0;
    // stale PlaybackInfoFilter request (2, -1) — where 2 is now valid English audio — is replaced to (3, 0), preserves
    // Japanese manual override, and does not record SubtitlesOff.
    [Fact]
    public async Task T1_RememberedAudioOverrideSurvivesIndexShiftCollidingWithValidAudioAndPicksUpNewExternalSub()
    {
        var h = CreateHarness(
            personSetup: p =>
            {
                p.Everyday.Memory = MemoryScope.TitleOnly;
                p.Everyday.ForeignTitles = ForeignTitlesRule.DubInMyLanguage;
                p.Everyday.WhenAudioNotUnderstood = SubtitleWant.Full;
                p.Everyday.WhenAudioUnderstood = SubtitleWant.Off;
            });
        var movie = h.MovieItem;

        static MediaSourceInfo BeforeSub() => new()
        {
            Id = "movie-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            },
        };

        static MediaSourceInfo AfterSubAtZero() => new()
        {
            Id = "movie-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 2,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Broly.eng.srt" },
                new() { Index = 1, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2 },
                new() { Index = 3, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            },
        };

        // User manually chose Japanese audio (index 2) on L1 before any external subtitle existed.
        var remembered = h.Recorder.Record(h.User, movie, BeforeSub(), audioIndex: 2, subtitleIndex: null, previousAudio: 1, previousSubtitle: null, client: "Jellyfin Web");
        Assert.NotNull(remembered);
        Assert.Equal("ja", remembered!.Audio!.Language);
        Assert.False(remembered.SubtitlesOff);

        // L1 item page served (2, -1) via real EngineTrackDecider.
        h.Now = T0;
        h.SourceFactory = _ => new[] { BeforeSub() };
        var l1Decision = h.ServeWithDecider(movie, BeforeSub());
        Assert.Equal(2, l1Decision.AudioIndex);
        Assert.Equal(-1, l1Decision.SubtitleIndex);

        // External .eng.srt arrives at index 0 -> shifts audio: eng=2, jpn=3!
        h.SourceFactory = _ => new[] { AfterSubAtZero() };
        var l2Decision = h.Decider.Decide(movie, AfterSubAtZero(), h.User)!;
        Assert.Equal(3, l2Decision.AudioIndex);
        Assert.Equal(0, l2Decision.SubtitleIndex);
        Assert.True(l2Decision.Engine!.Has("audio.manual", 3));

        // Rapid pre-fetch of L2 right before Play, then stale L1 request (2, -1) where 2 is now valid English audio.
        h.Now = T0.AddSeconds(20);
        h.ServeWithDecider(movie, AfterSubAtZero());
        h.Now = T0.AddSeconds(20).AddMilliseconds(50);

        var dto = new FakePlaybackInfoDto { AudioStreamIndex = 2, SubtitleStreamIndex = -1, MediaSourceId = "movie-src" };
        var ctx = await h.Request(movie, audio: 2, subtitle: -1, mediaSourceId: "movie-src", dto: dto);

        Assert.Equal(3, ctx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(0, ctx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
        Assert.Equal(3, dto.AudioStreamIndex);
        Assert.Equal(0, dto.SubtitleStreamIndex);

        var stored = Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!;
        Assert.Equal("ja", stored.Audio!.Language);
        Assert.False(stored.SubtitlesOff);
        Assert.Null(stored.Subtitle);

        var play = h.Registry.Get(h.Session.Id)!;
        Assert.Equal(3, play.ExpectedAudio);
        Assert.Equal(0, play.ExpectedSubtitle);
        Assert.False(play.ManualChanged);
    }

    // T2: Sequential multi-subtitle drops L1 -> L2 -> L3 (Bazarr drops .eng.srt then .eng.forced.srt / .spa.srt
    // while item page stayed open from L1, with rapid <5s pre-fetches of L2 and L3): PickerServe walks RecentServes
    // back to L1, stale (1, -1) is replaced to L3's choice, zero overrides written.
    [Fact]
    public async Task T2_SequentialMultiSubtitleDropsL1ToL2ToL3WithRapidPrefetchesReplacesStaleRequestWithoutFalseOff()
    {
        var h = CreateHarness();
        var movie = h.MovieItem;

        static MediaSourceInfo L1() => new()
        {
            Id = "movie-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            },
        };

        static MediaSourceInfo L2() => new()
        {
            Id = "movie-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Broly.eng.srt" },
            },
        };

        static MediaSourceInfo L3() => new()
        {
            Id = "movie-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Broly.eng.srt" },
                new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, IsForced = true, Path = "/media/Movies/Broly.eng.forced.srt" },
                new() { Index = 4, Type = MediaStreamType.Subtitle, Language = "spa", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Broly.spa.srt" },
            },
        };

        // Page opened at L1 (1, -1).
        h.Now = T0;
        h.ServeWithDecider(movie, L1());

        // Rapid <5s pre-fetches across L2 and L3 right before stale Play.
        h.Now = T0.AddSeconds(18);
        h.ServeWithDecider(movie, L2());
        h.Now = T0.AddSeconds(19);
        h.ServeWithDecider(movie, L3());
        h.Now = T0.AddSeconds(20);
        h.ServeWithDecider(movie, L3());

        var raw = h.Stats.GetServed(h.User.Id, movie.Id, "movie-src", h.Session.DeviceId, h.Session.Client);
        var picker = PlaybackInfoFilter.PickerServe(raw, T0.AddSeconds(20).AddMilliseconds(50), T0.AddMinutes(-30));
        Assert.NotNull(picker);
        Assert.Equal(PlayStreams.FingerprintOf(L1()), picker!.LayoutFingerprint);
        Assert.Equal(((int?)1, (int?)-1), (picker.JellyfinAudioIndex, picker.JellyfinSubtitleIndex));

        h.SourceFactory = _ => new[] { L3() };
        h.Now = T0.AddSeconds(20).AddMilliseconds(50);
        var ctx = await h.Request(movie, audio: 1, subtitle: -1, mediaSourceId: "movie-src");

        Assert.Equal(1, ctx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(2, ctx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);

        var play = h.Registry.Get(h.Session.Id)!;
        Assert.Equal((1, 2), (play.ExpectedAudio, play.ExpectedSubtitle));
        Assert.False(play.ManualChanged);
    }

    // T3: In-place external subtitle file rename on disk (Movie.srt -> Movie.eng.srt, and Movie.eng.srt ->
    // Movie.eng.forced.srt / Movie.eng.sdh.srt at the exact same index and track count): PlayStreams.FingerprintOf
    // changes, ClassifiedTrackCache invalidates, selection flips, and stale pre-rename (1, -1) is replaced without false Off.
    [Fact]
    public async Task T3_InPlaceExternalSubtitleRenameChangesFingerprintInvalidatesCacheAndPreventsFalseSubtitlesOff()
    {
        // Part A: Unlabelled Movie.srt -> Movie.eng.srt (same index 2, Language=null, count=3) on Japanese movie.
        var hForeign = CreateHarness();
        var movieA = hForeign.MovieItem;

        static MediaSourceInfo UnlabelledSrt() => new()
        {
            Id = "rename-a",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Language = null, Codec = "subrip", IsExternal = true, Path = "/media/Movies/Broly.srt" },
            },
        };

        static MediaSourceInfo LabelledEngSrt() => new()
        {
            Id = "rename-a",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Language = null, Codec = "subrip", IsExternal = true, Path = "/media/Movies/Broly.eng.srt" },
            },
        };

        Assert.NotEqual(PlayStreams.FingerprintOf(UnlabelledSrt()), PlayStreams.FingerprintOf(LabelledEngSrt()));

        hForeign.Now = T0;
        var beforeA = hForeign.ServeWithDecider(movieA, UnlabelledSrt());
        Assert.Null(beforeA.SubtitleIndex);
        Assert.True(beforeA.SubtitleLeftUnlabelled);

        hForeign.SourceFactory = _ => new[] { LabelledEngSrt() };
        hForeign.Now = T0.AddSeconds(20);
        var afterA = hForeign.ServeWithDecider(movieA, LabelledEngSrt());
        Assert.Equal(2, afterA.SubtitleIndex);
        Assert.False(afterA.SubtitleLeftUnlabelled);
        Assert.NotSame(beforeA.Engine!.Tracks, afterA.Engine!.Tracks);

        hForeign.Now = T0.AddSeconds(20).AddMilliseconds(50);
        var ctxA = await hForeign.Request(movieA, audio: 1, subtitle: -1, mediaSourceId: "rename-a");
        Assert.Equal(1, ctxA.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(2, ctxA.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
        Assert.Empty(hForeign.Store.TryGet(hForeign.User.Id)!.Overrides);

        // Part B: Movie.eng.srt -> Movie.eng.forced.srt / Movie.eng.sdh.srt (same index 2, Language="eng", count=3) on English movie.
        var hEnglish = CreateHarness(
            movieOriginal: "en",
            personSetup: p =>
            {
                p.Everyday.WhenAudioUnderstood = SubtitleWant.PartialOnly;
                p.Everyday.WhenAudioNotUnderstood = SubtitleWant.Full;
            });
        var movieB = hEnglish.MovieItem;

        static MediaSourceInfo EngFullSrt() => new()
        {
            Id = "rename-b",
            Path = "/media/Movies/Film.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, IsForced = false, Path = "/media/Movies/Film.eng.srt" },
            },
        };

        static MediaSourceInfo EngForcedSrt() => new()
        {
            Id = "rename-b",
            Path = "/media/Movies/Film.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, IsForced = true, Path = "/media/Movies/Film.eng.forced.srt" },
            },
        };

        static MediaSourceInfo EngSdhSrt() => new()
        {
            Id = "rename-b",
            Path = "/media/Movies/Film.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, IsHearingImpaired = true, Path = "/media/Movies/Film.eng.sdh.srt" },
            },
        };

        var fpFull = PlayStreams.FingerprintOf(EngFullSrt());
        var fpForced = PlayStreams.FingerprintOf(EngForcedSrt());
        var fpSdh = PlayStreams.FingerprintOf(EngSdhSrt());
        Assert.NotEqual(fpFull, fpForced);
        Assert.NotEqual(fpFull, fpSdh);
        Assert.NotEqual(fpForced, fpSdh);

        hEnglish.Now = T0;
        var beforeB = hEnglish.ServeWithDecider(movieB, EngFullSrt());
        Assert.Equal(-1, beforeB.SubtitleIndex);

        hEnglish.SourceFactory = _ => new[] { EngForcedSrt() };
        hEnglish.Now = T0.AddSeconds(20);
        var afterB = hEnglish.ServeWithDecider(movieB, EngForcedSrt());
        Assert.Equal(2, afterB.SubtitleIndex);
        Assert.NotSame(beforeB.Engine!.Tracks, afterB.Engine!.Tracks);

        hEnglish.Now = T0.AddSeconds(20).AddMilliseconds(50);
        var ctxB = await hEnglish.Request(movieB, audio: 1, subtitle: -1, mediaSourceId: "rename-b");
        Assert.Equal(1, ctxB.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(2, ctxB.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
        Assert.Empty(hEnglish.Store.TryGet(hEnglish.User.Id)!.Overrides);
    }

    // T4 (Defect 1A regression): After external .eng.srt appended at index 2 (no audio shift: 1/-1 -> 1/2),
    // user does a full F5 reload (L2 served > PickerUseTime ago) and intentionally turns Subtitles Off (1, -1):
    // trusted and remembered as SubtitlesOff = true (NOT blocked for 30 min).
    [Fact]
    public async Task T4_Defect1A_PostReloadIntentionalSubtitlesOffAfterAppendedExternalSubIsTrustedAndRemembered()
    {
        var h = CreateHarness();
        var movie = h.MovieItem;

        static MediaSourceInfo L1() => new()
        {
            Id = "movie-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            },
        };

        static MediaSourceInfo L2Appended() => new()
        {
            Id = "movie-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Broly.eng.srt" },
            },
        };

        // L1 served at T0.
        h.Now = T0;
        h.ServeWithDecider(movie, L1());

        // External .eng.srt appended at index 2 (no audio shift); user does a full F5 reload at T+10s.
        h.SourceFactory = _ => new[] { L2Appended() };
        h.Now = T0.AddSeconds(10);
        h.ServeWithDecider(movie, L2Appended());

        // > PickerUseTime later (T+25s), jellyfin-web pre-fetches L2, then user intentionally selects Off (-1).
        h.Now = T0.AddSeconds(25);
        h.ServeWithDecider(movie, L2Appended());
        h.Now = T0.AddSeconds(25).AddMilliseconds(50);

        var ctx = await h.Request(movie, audio: 1, subtitle: -1, mediaSourceId: "movie-src");

        Assert.Equal(1, ctx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(-1, ctx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);

        var stored = Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!;
        Assert.True(stored.SubtitlesOff);
        Assert.Null(stored.Audio);
        Assert.Null(stored.Subtitle);
        Assert.True(h.Registry.Get(h.Session.Id)!.ManualChanged);
    }

    // T5 (Defect 1B regression): After external .eng.srt appended at index 4 (L1 served embedded 2/3, L2 picks 2/4),
    // user does a full F5 reload (L2 served > PickerUseTime ago), dislikes sub 4, and intentionally picks embedded
    // sub 3 (2, 3): trusted and remembered (NOT overwritten back to 2/4).
    [Fact]
    public async Task T5_Defect1B_PostReloadIntentionalPickOfEarlierEmbeddedSubtitleIsTrustedAndRemembered()
    {
        var h = CreateHarness(
            personSetup: p =>
            {
                p.Everyday.Memory = MemoryScope.TitleOnly;
                p.Everyday.Embedded = EmbeddedPreference.PreferExternal;
            });
        var movie = h.MovieItem;

        static MediaSourceInfo L1Embedded() => new()
        {
            Id = "movie-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 2,
            DefaultSubtitleStreamIndex = 3,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "ass", Title = "Embedded Blu-ray" },
            },
        };

        static MediaSourceInfo L2WithExternal() => new()
        {
            Id = "movie-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 2,
            DefaultSubtitleStreamIndex = 3,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "ass", Title = "Embedded Blu-ray" },
                new() { Index = 4, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Title = "External Download", Path = "/media/Movies/Broly.eng.srt" },
            },
        };

        // L1 served embedded 2/3.
        h.Now = T0;
        var d1 = h.ServeWithDecider(movie, L1Embedded());
        Assert.Equal((2, 3), (d1.AudioIndex, d1.SubtitleIndex));

        // External .eng.srt appended at index 4; user F5-reloads at T+10s and sees 2/4.
        h.SourceFactory = _ => new[] { L2WithExternal() };
        h.Now = T0.AddSeconds(10);
        var d2 = h.ServeWithDecider(movie, L2WithExternal());
        Assert.Equal((2, 4), (d2.AudioIndex, d2.SubtitleIndex));

        // > PickerUseTime later (T+25s), pre-fetch L2 (2/4), then user intentionally selects embedded sub 3 (2, 3).
        h.Now = T0.AddSeconds(25);
        h.ServeWithDecider(movie, L2WithExternal());
        h.Now = T0.AddSeconds(25).AddMilliseconds(50);

        var ctx = await h.Request(movie, audio: 2, subtitle: 3, mediaSourceId: "movie-src");

        Assert.Equal(2, ctx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(3, ctx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);

        var stored = Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!;
        Assert.False(stored.SubtitlesOff);
        Assert.NotNull(stored.Subtitle);
        Assert.Equal("en", stored.Subtitle!.Language);
        Assert.Equal("Embedded Blu-ray", stored.Subtitle.Title);
        Assert.Equal("ass", stored.Subtitle.Codec);
        Assert.Null(stored.Audio);
    }

    // T6 (Defect 2 regression): Fast <5s pick of a brand-new L2 subtitle right after F5 reload (T0: L1 2/3 ->
    // T+15s: F5 reload L2 2/3 with new .spa.srt at index 4 -> T+18s: user picks (2, 4)) is NOT flagged stale and
    // NOT overwritten back to 2/3; also verify L2's own defaults sent <5s after F5 are NOT falsely recorded as Manual against L1.
    [Fact]
    public async Task T6_Defect2_FastPickOfNewL2SubtitleAfterReloadIsNotFlaggedStaleAndL2DefaultsAreNotFalseManual()
    {
        // Part A: Fast <5s pick of brand-new Spanish sub 4 right after F5 reload.
        var hPick = CreateHarness();
        var movieA = hPick.MovieItem;

        static MediaSourceInfo L1() => new()
        {
            Id = "movie-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 2,
            DefaultSubtitleStreamIndex = 3,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip" },
            },
        };

        static MediaSourceInfo L2WithSpanish() => new()
        {
            Id = "movie-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 2,
            DefaultSubtitleStreamIndex = 3,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip" },
                new() { Index = 4, Type = MediaStreamType.Subtitle, Language = "spa", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Broly.spa.srt" },
            },
        };

        hPick.Now = T0;
        hPick.ServeWithDecider(movieA, L1());

        hPick.SourceFactory = _ => new[] { L2WithSpanish() };
        hPick.Now = T0.AddSeconds(15);
        var l2d = hPick.ServeWithDecider(movieA, L2WithSpanish());
        Assert.Equal((2, 3), (l2d.AudioIndex, l2d.SubtitleIndex));

        // 3s after F5 reload (< PickerUseTime = 5s): user picks the new Spanish subtitle at index 4.
        hPick.Now = T0.AddSeconds(18);
        var pickCtx = await hPick.Request(movieA, audio: 2, subtitle: 4, mediaSourceId: "movie-src");

        Assert.Equal(2, pickCtx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(4, pickCtx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
        Assert.DoesNotContain(hPick.Logs, l => l.Message.Contains("stale stream indices", StringComparison.Ordinal));

        // Part B: Companion hazard — L2's own defaults (1, 2) sent <5s after F5 reload must NOT be recorded as Manual against L1 (1, -1).
        var hDefaults = CreateHarness();
        var movieB = hDefaults.MovieItem;

        static MediaSourceInfo NoSubs() => new()
        {
            Id = "movie-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            },
        };

        static MediaSourceInfo WithEngSub() => new()
        {
            Id = "movie-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Broly.eng.srt" },
            },
        };

        hDefaults.Now = T0;
        hDefaults.ServeWithDecider(movieB, NoSubs());

        hDefaults.SourceFactory = _ => new[] { WithEngSub() };
        hDefaults.Now = T0.AddSeconds(15);
        hDefaults.ServeWithDecider(movieB, WithEngSub());

        // 3s after F5 reload (< PickerUseTime): client sends L2's own defaults (1, 2).
        hDefaults.Now = T0.AddSeconds(18);
        var defaultCtx = await hDefaults.Request(movieB, audio: 1, subtitle: 2, mediaSourceId: "movie-src");

        Assert.Equal(1, defaultCtx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(2, defaultCtx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
        Assert.Empty(hDefaults.Store.TryGet(hDefaults.User.Id)!.Overrides);
        Assert.False(hDefaults.Registry.Get(hDefaults.Session.Id)!.ManualChanged);
    }

    // T7: Sonarr/Radarr 720p -> 1080p media file upgrade under the same ItemId / MediaSourceId
    // ([0:V, 1:jpn aac 2ch] -> [0:V, 1:eng ac3 6ch, 2:jpn flac 6ch, 3:eng Signs, 4:eng Full]):
    // old audio=1 now collides with English dub; stale (1, -1) is replaced cleanly with (2, 4) and no false override.
    [Fact]
    public async Task T7_SonarrRadarr720pTo1080pUpgradeUnderSameMediaSourceIdReplacesCollidingAudioWithoutFalseOverride()
    {
        var h = CreateHarness();
        var movie = h.MovieItem;

        static MediaSourceInfo Rip720p() => new()
        {
            Id = "radarr-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            },
        };

        static MediaSourceInfo Upgrade1080p() => new()
        {
            Id = "radarr-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = 3,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "hevc" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "eng", Codec = "ac3", Channels = 6, IsDefault = true },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "flac", Channels = 6 },
                new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "ass", Title = "Signs & Songs", IsDefault = true },
                new() { Index = 4, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "ass", Title = "Full Dialogue" },
            },
        };

        h.Now = T0;
        var before = h.ServeWithDecider(movie, Rip720p());
        Assert.Equal((1, -1), (before.AudioIndex, before.SubtitleIndex));

        h.SourceFactory = _ => new[] { Upgrade1080p() };
        h.Now = T0.AddSeconds(20);
        var after = h.ServeWithDecider(movie, Upgrade1080p());
        Assert.Equal((2, 4), (after.AudioIndex, after.SubtitleIndex));
        Assert.NotSame(before.Engine!.Tracks, after.Engine!.Tracks);

        // Stale pre-upgrade (1, -1) where index 1 is now English AC3 6ch dub!
        h.Now = T0.AddSeconds(20).AddMilliseconds(50);
        var dto = new FakePlaybackInfoDto { AudioStreamIndex = 1, SubtitleStreamIndex = -1, MediaSourceId = "radarr-src" };
        var ctx = await h.Request(movie, audio: 1, subtitle: -1, mediaSourceId: "radarr-src", dto: dto);

        Assert.Equal(2, ctx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(4, ctx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
        Assert.Equal(2, dto.AudioStreamIndex);
        Assert.Equal(4, dto.SubtitleStreamIndex);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);
        Assert.False(h.Registry.Get(h.Session.Id)!.ManualChanged);
    }

    // T8: In-place remux replacing embedded ASS with PGS under the same sourceId & track count (DeviceProfile requiring
    // burn-in for PGS): cache invalidates, burn-in clears audio playability tie-break (WithoutAudio()), audio reverts to highest quality.
    [Fact]
    public void T8_InPlaceRemuxReplacingEmbeddedAssWithPgsUnderSameSourceIdInvalidatesCacheAndClearsAudioPlayabilityTieBreak()
    {
        var config = new PluginConfiguration
        {
            ConfigVersion = PluginConfiguration.CurrentVersion,
            PreferPlayableTracks = true,
        };
        _host.CreatePlugin(config);

        var user = ApiSafetyHost.Person();
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Dragon Ball Super: Broly" };
        var resolved = Ctx.Resolve(Ctx.Person(), config, Ctx.Movie(original: "ja")) with
        {
            Profile = Fx.OriginalAudio("en") with { Format = FormatPreference.Neutral },
        };
        var resolver = CallProxy.Create<IProfileResolver>((m, _) => m.Name == nameof(IProfileResolver.Resolve) ? resolved : null).Proxy;
        var decider = new EngineTrackDecider(resolver, NullLogger<EngineTrackDecider>.Instance);

        var profile = new DeviceProfile
        {
            Name = "WebBrowser",
            MaxStreamingBitrate = 120_000_000,
            DirectPlayProfiles = new[]
            {
                new DirectPlayProfile
                {
                    Type = DlnaProfileType.Video,
                    Container = "mkv",
                    VideoCodec = "h264",
                    AudioCodec = "aac",
                },
            },
            SubtitleProfiles = new[]
            {
                new SubtitleProfile { Format = "ass", Method = SubtitleDeliveryMethod.External },
            },
        };

        static MediaSourceInfo RemuxSource(string subCodec) => new()
        {
            Id = "same-remux-source",
            Container = "mkv",
            Path = "/media/Movies/Broly.mkv",
            Bitrate = 8_000_000,
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "truehd", Channels = 8 },
                new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "eng", Codec = subCodec, IsExternal = false, SupportsExternalStream = subCodec == "ass" },
            },
        };

        var beforeAss = RemuxSource("ass");
        var afterPgs = RemuxSource("pgssub");
        Assert.Equal(beforeAss.MediaStreams.Count, afterPgs.MediaStreams.Count);
        Assert.NotEqual(PlayStreams.FingerprintOf(beforeAss), PlayStreams.FingerprintOf(afterPgs));

        TrackDecision assDecision;
        using (PlaybackDevice.Open(profile, PlaybackLimits.None, movie.Id, beforeAss.Id))
        {
            assDecision = decider.Decide(movie, beforeAss, user)!;
        }

        Assert.Equal(1, assDecision.AudioIndex);
        Assert.Equal(3, assDecision.SubtitleIndex);
        Assert.True(assDecision.DeviceChanged);
        Assert.Equal(2, assDecision.BaseAudioIndex);

        var pgsProbe = DeviceCapabilityProbe.Probe(profile, afterPgs, PlaybackLimits.None)!;
        Assert.Contains(3, pgsProbe.BurnInSubtitles);

        TrackDecision pgsDecision;
        using (PlaybackDevice.Open(profile, PlaybackLimits.None, movie.Id, afterPgs.Id))
        {
            pgsDecision = decider.Decide(movie, afterPgs, user)!;
        }

        Assert.NotSame(assDecision.Engine!.Tracks, pgsDecision.Engine!.Tracks);
        Assert.Equal(2, pgsDecision.AudioIndex);
        Assert.Equal(3, pgsDecision.SubtitleIndex);
        Assert.False(pgsDecision.DeviceChanged);
        Assert.Null(pgsDecision.DeviceFree);
    }

    // T9: Autoplay Ep 1 -> Ep 2 after library scan adds .eng.srt at index 0 to Ep 2 (2/0):
    // autoplay carrying Ep 1's (1, -1) is replaced to (2, 0), PlayStreams reflects Ep 2's post-scan layout,
    // and zero SubtitlesOff written to Series scope.
    [Fact]
    public async Task T9_AutoplayEpisode1ToEpisode2AfterLibraryScanAddsExternalSubReplacesWithoutSeriesSubtitlesOff()
    {
        var h = CreateHarness(
            personSetup: p => p.Everyday.Memory = MemoryScope.RestOfShow);
        var ep1 = h.Episode1;
        var ep2 = h.Episode2;

        static MediaSourceInfo Ep1Source() => new()
        {
            Id = "ep1-src",
            Path = "/media/Anime/Show/S01E01.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            },
        };

        static MediaSourceInfo Ep2AfterScan() => new()
        {
            Id = "ep2-src",
            Path = "/media/Anime/Show/S01E02.mkv",
            DefaultAudioStreamIndex = 2,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Anime/Show/S01E02.eng.srt" },
                new() { Index = 1, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            },
        };

        h.SourceFactory = item => item.Id == ep1.Id ? new[] { Ep1Source() } : new[] { Ep2AfterScan() };

        // Ep 1 starts playing with (1, -1).
        h.Now = T0;
        await h.Request(ep1, audio: 1, subtitle: -1, mediaSourceId: "ep1-src");
        h.Report(ep1, audio: 1, subtitle: -1, mediaSourceId: "ep1-src");

        // Case A: Autoplay asks for Ep 2 while Ep 1 is still active (jellyfin-web pattern) carrying Ep 1's (1, -1).
        h.Now = T0.AddSeconds(20);
        var activeSwitchCtx = await h.Request(ep2, audio: 1, subtitle: -1, mediaSourceId: "ep2-src");
        Assert.Equal(2, activeSwitchCtx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(0, activeSwitchCtx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);

        var pending = h.Registry.GetPending(h.Session.DeviceId, h.Session.Client, ep2.Id)!;
        Assert.NotNull(pending.Streams);
        Assert.Equal(PlayStreams.FingerprintOf(Ep2AfterScan()), pending.Streams!.Fingerprint);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);

        // Case B: Ep 1 stops, then within AutoplayWindowSeconds autoplay requests Ep 2 carrying (1, -1).
        h.Now = T0.AddSeconds(25);
        h.Stop(ep1);
        h.Now = T0.AddSeconds(30);
        var postStopCtx = await h.Request(ep2, audio: 1, subtitle: -1, mediaSourceId: "ep2-src");
        Assert.Equal(2, postStopCtx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(0, postStopCtx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);

        var ep2Play = h.Registry.Get(h.Session.Id)!;
        Assert.Equal(ep2.Id, ep2Play.ItemId);
        Assert.Equal((2, 0), (ep2Play.ExpectedAudio, ep2Play.ExpectedSubtitle));
        Assert.Equal(PlayStreams.FingerprintOf(Ep2AfterScan()), ep2Play.Streams!.Fingerprint);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);
    }

    // T10: Multi-version movie (1080p vs 4K) where 1080p gets .eng.srt at 0 (2/0) and 4K stays 1/-1:
    // both pre-play switch 4K -> 1080p ((1, -1) with MediaSourceId="ver-1080p") and mid-play version switch
    // (sourceChanged=true) pick (2, 0), reset r.Streams to 1080p, and don't poison 4K or Title.
    [Fact]
    public async Task T10_MultiVersionSwitch4kTo1080pAfterExternalSubAddedBothPrePlayAndMidPlayResetsStreamsWithoutPoisoning()
    {
        var h = CreateHarness();
        var movie = h.MovieItem;

        static MediaSourceInfo Source4k() => new()
        {
            Id = "ver-4k",
            Path = "/media/Movies/Broly - 4K.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "hevc" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "truehd", Channels = 8 },
            },
        };

        static MediaSourceInfo Source1080Before() => new()
        {
            Id = "ver-1080p",
            Path = "/media/Movies/Broly - 1080p.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            },
        };

        static MediaSourceInfo Source1080After() => new()
        {
            Id = "ver-1080p",
            Path = "/media/Movies/Broly - 1080p.mkv",
            DefaultAudioStreamIndex = 2,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Broly - 1080p.eng.srt" },
                new() { Index = 1, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            },
        };

        // Initially both versions served with no subs (1/-1).
        h.Now = T0;
        h.ServeWithDecider(movie, Source4k());
        h.ServeWithDecider(movie, Source1080Before());

        // Now 1080p gets external .eng.srt at index 0 (2/0) while 4K remains 1/-1.
        h.SourceFactory = _ => new[] { Source4k(), Source1080After() };

        // Part A: Pre-play switch from 4K to 1080p carrying stale (1, -1) with MediaSourceId="ver-1080p".
        h.Now = T0.AddSeconds(15);
        var prePlayCtx = await h.Request(movie, audio: 1, subtitle: -1, mediaSourceId: "ver-1080p");
        Assert.Equal(2, prePlayCtx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(0, prePlayCtx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);

        var preparedPlay = h.Registry.Get(h.Session.Id)!;
        Assert.Equal("ver-1080p", preparedPlay.MediaSourceId);
        Assert.Equal(PlayStreams.FingerprintOf(Source1080After()), preparedPlay.Streams!.Fingerprint);

        // Part B: Mid-play version switch from 4K to 1080p (sourceChanged=true).
        h.Now = T0.AddSeconds(25);
        await h.Request(movie, audio: 1, subtitle: -1, mediaSourceId: "ver-4k");
        h.Report(movie, audio: 1, subtitle: -1, mediaSourceId: "ver-4k");
        Assert.Equal("ver-4k", h.Registry.Get(h.Session.Id)!.MediaSourceId);
        Assert.Equal(PlayStreams.FingerprintOf(Source4k()), h.Registry.Get(h.Session.Id)!.Streams!.Fingerprint);

        h.Now = T0.AddSeconds(40);
        var midPlaySwitchCtx = await h.Request(movie, audio: 1, subtitle: -1, mediaSourceId: "ver-1080p");
        Assert.Equal(2, midPlaySwitchCtx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(0, midPlaySwitchCtx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);

        var switchedPlay = h.Registry.Get(h.Session.Id)!;
        Assert.Equal("ver-1080p", switchedPlay.MediaSourceId);
        Assert.Equal((2, 0), (switchedPlay.ExpectedAudio, switchedPlay.ExpectedSubtitle));
        Assert.Equal(PlayStreams.FingerprintOf(Source1080After()), switchedPlay.Streams!.Fingerprint);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);
    }

    // T11: Multi-tab / cross-client + L1 -> L2 -> L1 -> L2 download/delete/re-download bounce:
    // Web L1 serve is isolated from Android TV L2 play in shared DecoratorStats/PlayRegistry/PersonStore;
    // Web's remembered L2 choice propagates immediately to Android TV; bouncing L1 -> L2 -> L1 -> L2 updates
    // fingerprints and cache cleanly.
    [Fact]
    public async Task T11_CrossClientIsolationWebToAndroidTvAndDownloadDeleteRedownloadBounceWorkCleanly()
    {
        var h = CreateHarness(
            personSetup: p => p.Everyday.Memory = MemoryScope.TitleOnly);
        var movie = h.MovieItem;

        var tvSession = h.AddClientSession("Android TV", AppModeKind.ReplaceUnlessManual, rememberPrePlay: false);

        static MediaSourceInfo L1NoSub() => new()
        {
            Id = "bounce-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "fre", Codec = "aac", Channels = 2 },
            },
        };

        static MediaSourceInfo L2WithSub() => new()
        {
            Id = "bounce-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 2,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Broly.eng.srt" },
                new() { Index = 1, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 3, Type = MediaStreamType.Audio, Language = "fre", Codec = "aac", Channels = 2 },
            },
        };

        // 1. Web opens item at L1 (1/-1); Android TV has no served entry from Web.
        h.Now = T0;
        var dL1 = h.ServeWithDecider(movie, L1NoSub(), h.Session);
        Assert.Equal((1, -1), (dL1.AudioIndex, dL1.SubtitleIndex));
        Assert.Null(h.Stats.GetServed(h.User.Id, movie.Id, "bounce-src", tvSession.DeviceId, tvSession.Client));

        // 2. External .eng.srt downloaded -> L2 (2/0). Android TV plays with stale (1, -1) -> replaced to (2, 0).
        h.SourceFactory = _ => new[] { L2WithSub() };
        h.Now = T0.AddSeconds(10);
        var tvCtx1 = await h.Request(movie, audio: 1, subtitle: -1, mediaSourceId: "bounce-src", sessionOverride: tvSession);
        Assert.Equal(2, tvCtx1.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(0, tvCtx1.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);

        // 3. Returning to Web's unrefreshed L1 tab still recognizes L1 as stale and replaces (1, -1) -> (2, 0).
        h.Now = T0.AddSeconds(15);
        var webStaleCtx = await h.Request(movie, audio: 1, subtitle: -1, mediaSourceId: "bounce-src", sessionOverride: h.Session);
        Assert.Equal(2, webStaleCtx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(0, webStaleCtx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);

        // 4. Bounce L1 -> L2 -> L1 -> L2: delete sub (back to L1), then re-download (back to L2).
        h.Now = T0.AddSeconds(20);
        var dBackToL1 = h.ServeWithDecider(movie, L1NoSub(), h.Session);
        Assert.Equal((1, -1), (dBackToL1.AudioIndex, dBackToL1.SubtitleIndex));
        Assert.Equal(PlayStreams.FingerprintOf(L1NoSub()), h.Stats.GetServed(h.User.Id, movie.Id, "bounce-src", h.Session.DeviceId, h.Session.Client)!.LayoutFingerprint);

        h.Now = T0.AddSeconds(25);
        var dBackToL2 = h.ServeWithDecider(movie, L2WithSub(), h.Session);
        Assert.Equal((2, 0), (dBackToL2.AudioIndex, dBackToL2.SubtitleIndex));
        Assert.NotSame(dBackToL1.Engine!.Tracks, dBackToL2.Engine!.Tracks);
        Assert.Equal(PlayStreams.FingerprintOf(L2WithSub()), h.Stats.GetServed(h.User.Id, movie.Id, "bounce-src", h.Session.DeviceId, h.Session.Client)!.LayoutFingerprint);

        // 5. Web refreshes L2 and genuinely selects French audio (index 3) pre-play -> remembered and immediately applied on Android TV.
        h.Now = T0.AddSeconds(40);
        var webManualCtx = await h.Request(movie, audio: 3, subtitle: 0, mediaSourceId: "bounce-src", sessionOverride: h.Session);
        Assert.Equal(3, webManualCtx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal("fr", Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!.Audio!.Language);

        h.Now = T0.AddSeconds(45);
        var tvCtx2 = await h.Request(movie, audio: 2, subtitle: 0, mediaSourceId: "bounce-src", sessionOverride: tvSession);
        Assert.Equal(3, tvCtx2.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(0, tvCtx2.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
    }

    // T12: Mid-play external subtitle download + OSD switch to the newly added index (without stopping):
    // pinned PlayStreams neither crashes nor records bogus memory.
    [Fact]
    public async Task T12_MidPlayExternalSubtitleDownloadAndOsdSwitchToNewIndexNeitherCrashesNorRecordsBogusMemory()
    {
        var h = CreateHarness();
        var movie = h.MovieItem;

        static MediaSourceInfo BeforeDownload() => new()
        {
            Id = "movie-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            },
        };

        static MediaSourceInfo AfterMidPlayDownload() => new()
        {
            Id = "movie-src",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Movies/Broly.eng.srt" },
            },
        };

        // Start playback on L1 (no subtitles); PlayStreams is pinned to L1.
        h.SourceFactory = _ => new[] { BeforeDownload() };
        h.Now = T0;
        await h.Request(movie, audio: 1, subtitle: -1, mediaSourceId: "movie-src");
        h.Report(movie, audio: 1, subtitle: -1, mediaSourceId: "movie-src");

        var pinnedFingerprint = PlayStreams.FingerprintOf(BeforeDownload());
        Assert.Equal(pinnedFingerprint, h.Registry.Get(h.Session.Id)!.Streams!.Fingerprint);

        // External .eng.srt is downloaded mid-play; user switches to new subtitle index 2 in OSD without stopping.
        h.SourceFactory = _ => new[] { AfterMidPlayDownload() };
        h.Now = T0.AddSeconds(60);
        var repeatCtx = await h.Request(movie, audio: 1, subtitle: 2, mediaSourceId: "movie-src");
        Assert.Equal(1, repeatCtx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(2, repeatCtx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
        Assert.Equal(pinnedFingerprint, h.Registry.Get(h.Session.Id)!.Streams!.Fingerprint);

        // Progress reports hold index 2 across SettlePeriod (10s) -> pinned L1 PlayStreams has no index 2, so nothing crashes or records bogus memory.
        h.Report(movie, audio: 1, subtitle: 2, mediaSourceId: "movie-src");
        h.Now = T0.AddSeconds(72);
        h.Report(movie, audio: 1, subtitle: 2, mediaSourceId: "movie-src");

        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);
    }

    // -------------------------------------------------------------------------
    // Harness & Helpers
    // -------------------------------------------------------------------------

    private RealWorldHarness CreateHarness(
        string movieOriginal = "ja",
        Action<PersonSettings>? personSetup = null)
    {
        var config = new PluginConfiguration
        {
            ConfigVersion = PluginConfiguration.CurrentVersion,
            CorrectAfterStart = CorrectAfterStartMode.Off,
            UnknownAppMode = AppModeKind.Trust,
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

        _host.CreatePlugin(config);
        return new RealWorldHarness(Plugin.Instance!.Configuration, movieOriginal, personSetup);
    }

    private sealed class FakePlaybackInfoDto
    {
        public Guid? UserId { get; set; }
        public int? AudioStreamIndex { get; set; }
        public int? SubtitleStreamIndex { get; set; }
        public string? MediaSourceId { get; set; }
        public DeviceProfile? DeviceProfile { get; set; }
    }

    private sealed class RealWorldHarness
    {
        private readonly PlaybackInfoFilter _filter;
        private readonly PlaybackMonitor _monitor;
        private readonly List<SessionInfo> _sessions = new();
        internal DateTime Now = T0;
        internal Func<BaseItem, IReadOnlyList<MediaSourceInfo>> SourceFactory = _ => Array.Empty<MediaSourceInfo>();
        internal readonly PluginConfiguration Config;
        internal readonly User User = new("Viewer", "Default", "Default") { Id = Ids.Person };
        internal readonly Movie MovieItem = new() { Id = Ids.Item, Name = "Dragon Ball Super: Broly" };
        internal readonly Episode Episode1 = new() { Id = Guid.NewGuid(), SeriesId = Ids.Series, SeasonId = Ids.Season, Name = "Episode 1", SeriesName = "Oracle Show", SeasonName = "Season 1" };
        internal readonly Episode Episode2 = new() { Id = Guid.NewGuid(), SeriesId = Ids.Series, SeasonId = Ids.Season, Name = "Episode 2", SeriesName = "Oracle Show", SeasonName = "Season 1" };
        internal readonly FakePersonStore Store = new();
        internal readonly PlayRegistry Registry;
        internal readonly DecoratorStats Stats;
        internal readonly SessionInfo Session;
        internal readonly EngineTrackDecider Decider;
        internal readonly TrackChangeRecorder Recorder;
        internal readonly ListActivityLog Activity = new();
        internal readonly List<(LogLevel Level, string Message)> Logs = new();

        internal RealWorldHarness(PluginConfiguration config, string movieOriginal, Action<PersonSettings>? personSetup)
        {
            Config = config;
            Registry = new PlayRegistry(() => Now);
            Stats = new DecoratorStats(() => Now);

            var person = Ctx.Person(new[] { "en" }, new[] { "en" });
            person.Everyday.ForeignTitles = ForeignTitlesRule.OriginalWithSubtitles;
            person.Everyday.WhenAudioNotUnderstood = SubtitleWant.Full;
            person.Everyday.WhenAudioUnderstood = SubtitleWant.PartialOnly;
            person.Everyday.Memory = MemoryScope.TitleOnly;
            personSetup?.Invoke(person);
            Store.Save(person);

            var resolver = CallProxy.Create<IProfileResolver>((m, args) =>
            {
                if (m.Name != nameof(IProfileResolver.Resolve)) return null;
                var item = args.OfType<BaseItem>().FirstOrDefault();
                var ctx = item is Episode ep
                    ? Ctx.Episode(original: "ja", name: ep.Name ?? "Episode", seriesName: ep.SeriesName ?? "Show") with { ItemId = ep.Id, SeasonId = ep.SeasonId, SeriesId = ep.SeriesId }
                    : Ctx.Movie(original: movieOriginal, name: item?.Name ?? "Movie") with { ItemId = item?.Id ?? Ids.Item };
                return Ctx.Resolve(Store.TryGet(User.Id)!, Config, ctx);
            }).Proxy;

            Decider = new EngineTrackDecider(resolver, NullLogger<EngineTrackDecider>.Instance);
            Recorder = new TrackChangeRecorder(resolver, Store, Activity, NullLogger<TrackChangeRecorder>.Instance);

            var sources = CallProxy.Create<IMediaSourceManager>((m, args) =>
            {
                if (m.Name != nameof(IMediaSourceManager.GetStaticMediaSources)) return null;
                var item = args.OfType<BaseItem>().Single();
                var list = SourceFactory(item);
                foreach (var src in list)
                {
                    var jellyfinAudio = src.DefaultAudioStreamIndex;
                    var jellyfinSub = src.DefaultSubtitleStreamIndex;
                    var decision = Decider.Decide(item, src, User);
                    if (decision is not null)
                    {
                        if (decision.AudioIndex.HasValue) src.DefaultAudioStreamIndex = decision.AudioIndex;
                        if (decision.SubtitleIndex.HasValue) src.DefaultSubtitleStreamIndex = decision.SubtitleIndex;
                        Stats.Record(User.Id, item.Id, src.Id, new DecisionRecord(Now, jellyfinAudio, jellyfinSub, decision, DecisionOutcome.Applied), src);
                    }
                }

                return list;
            }).Proxy;

            var users = CallProxy.Create<IUserManager>((m, _) => m.Name == nameof(IUserManager.GetUserById) ? User : null).Proxy;
            var library = CallProxy.Create<ILibraryManager>((m, args) =>
            {
                if (m.Name != nameof(ILibraryManager.GetItemById)) return null;
                var id = (Guid)args[0]!;
                if (id == MovieItem.Id) return MovieItem;
                if (id == Episode1.Id) return Episode1;
                if (id == Episode2.Id) return Episode2;
                return null;
            }).Proxy;

            Session = new SessionInfo(null!, NullLogger.Instance)
            {
                Id = "rw-session-web",
                UserId = User.Id,
                DeviceId = "rw-device-web",
                Client = "Jellyfin Web",
                PlayState = new PlayerStateInfo(),
            };
            _sessions.Add(Session);

            var sessions = CallProxy.Create<ISessionManager>((m, _) =>
                m.Name == "get_Sessions" ? _sessions.ToArray() : null).Proxy;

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

        internal SessionInfo AddClientSession(string client, AppModeKind mode, bool rememberPrePlay)
        {
            var existing = Config.FindAppMode(client);
            if (existing is not null)
            {
                existing.Mode = mode;
                existing.RememberPrePlayChoices = rememberPrePlay;
            }
            else
            {
                Config.AppModes.Add(new AppMode
                {
                    Client = client,
                    Mode = mode,
                    RememberPrePlayChoices = rememberPrePlay,
                });
            }

            var session = new SessionInfo(null!, NullLogger.Instance)
            {
                Id = "rw-session-" + client,
                UserId = User.Id,
                DeviceId = "rw-device-" + client,
                Client = client,
                PlayState = new PlayerStateInfo(),
            };
            _sessions.Add(session);
            return session;
        }

        internal TrackDecision ServeWithDecider(BaseItem item, MediaSourceInfo source, SessionInfo? sessionOverride = null)
        {
            var session = sessionOverride ?? Session;
            var jellyfinAudio = source.DefaultAudioStreamIndex;
            var jellyfinSub = source.DefaultSubtitleStreamIndex;
            var decision = Decider.Decide(item, source, User)!;
            if (decision.AudioIndex.HasValue) source.DefaultAudioStreamIndex = decision.AudioIndex;
            if (decision.SubtitleIndex.HasValue) source.DefaultSubtitleStreamIndex = decision.SubtitleIndex;
            Stats.Record(User.Id, item.Id, source.Id, new DecisionRecord(Now, jellyfinAudio, jellyfinSub, decision, DecisionOutcome.Applied), source);
            Stats.RecordResponse(User.Id, source, session.DeviceId, session.Client);
            return decision;
        }

        internal async Task<ActionExecutingContext> Request(
            BaseItem item,
            int? audio = null,
            int? subtitle = null,
            string? mediaSourceId = null,
            object? dto = null,
            SessionInfo? sessionOverride = null)
        {
            var session = sessionOverride ?? Session;
            var claims = new List<Claim>
            {
                new(ClaimsHelper.UserIdClaim, User.Id.ToString()),
                new(ClaimsHelper.ClientClaim, session.Client),
                new(ClaimsHelper.DeviceIdClaim, session.DeviceId),
            };
            var http = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "rw")),
            };
            var action = new ActionContext(
                http,
                new RouteData(),
                new ControllerActionDescriptor
                {
                    ControllerName = PlaybackInfoFilter.MediaInfoControllerName,
                    ActionName = PlaybackInfoFilter.PostedPlaybackInfoActionName,
                },
                new ModelStateDictionary());
            var args = new Dictionary<string, object?> { [PlaybackInfoFilter.ItemIdArgument] = item.Id };
            if (audio.HasValue) args[PlaybackInfoFilter.AudioStreamIndexArgument] = audio.Value;
            if (subtitle.HasValue) args[PlaybackInfoFilter.SubtitleStreamIndexArgument] = subtitle.Value;
            if (mediaSourceId is not null) args[PlaybackInfoFilter.MediaSourceIdArgument] = mediaSourceId;
            if (dto is not null) args[PlaybackInfoFilter.PlaybackInfoDtoArgument] = dto;

            var context = new ActionExecutingContext(action, new List<IFilterMetadata>(), args, new object());
            await _filter.OnActionExecutionAsync(
                context,
                () => Task.FromResult(new ActionExecutedContext(action, new List<IFilterMetadata>(), new object())));
            return context;
        }

        internal void Report(BaseItem item, int? audio, int? subtitle, string mediaSourceId, SessionInfo? sessionOverride = null)
        {
            var session = sessionOverride ?? Session;
            session.PlayState.MediaSourceId = mediaSourceId;
            session.PlayState.AudioStreamIndex = audio;
            session.PlayState.SubtitleStreamIndex = subtitle;
            InvokeMonitor("HandleReport", new PlaybackProgressEventArgs { Session = session, Item = item, MediaSourceId = mediaSourceId });
        }

        internal void Stop(BaseItem item, SessionInfo? sessionOverride = null)
        {
            var session = sessionOverride ?? Session;
            InvokeMonitor("OnPlaybackStopped", null, new PlaybackStopEventArgs { Session = session, Item = item });
        }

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
