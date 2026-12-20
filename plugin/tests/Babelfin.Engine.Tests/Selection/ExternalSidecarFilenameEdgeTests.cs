using System;
using System.Collections.Generic;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Resolution;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Babelfin.Engine.Tests.Selection.Fx;

namespace Babelfin.Engine.Tests.Selection;

/// <summary>
/// Parallel-safe edge-case tests for external sidecar filenames, Unicode NFC/NFD stems, corrupted/empty metadata,
/// and external forced/SDH sidecar selection across understood vs foreign audio (T13–T16).
/// </summary>
public sealed class ExternalSidecarFilenameEdgeTests
{
    // T13: Unicode NFD vs NFC stem & subfolder mismatch (macOS NFD Pokémon / Japanese dakuten ブロリー vs NFC video stem):
    // StreamMapper extracts external subtitle language/tag suffix cleanly after FormC normalization.
    [Fact]
    public void T13_UnicodeNfdVsNfcStemAndSubfolderMismatchExtractsExternalSubtitleSuffixCleanly()
    {
        // Latin accented NFD ("Poke\u0301mon") vs NFC ("Pok\u00e9mon") sidecar in same directory.
        const string nfcLatinVideo = "/media/Movies/Pok\u00e9mon (2019)/Pok\u00e9mon (2019).mkv";
        const string nfdLatinSub = "/media/Movies/Poke\u0301mon (2019)/Poke\u0301mon (2019).en-US.forced.srt";
        var latinMapped = StreamMapper.Map(
            new MediaStream { Index = 2, Type = MediaStreamType.Subtitle, Language = null, Codec = "subrip", IsExternal = true, Path = nfdLatinSub },
            nfcLatinVideo);
        Assert.Equal(".en-US.forced.srt", latinMapped.FileName);

        var latinClassified = Classifier.Classify(latinMapped);
        Assert.Equal("en-US", latinClassified.Language?.Code);
        Assert.Equal(SubtitleKind.Partial, latinClassified.SubtitleKind);

        // Japanese dakuten NFD ("フ\u3099ロリー") vs NFC ("ブロリー") in both filename stem AND Subtitles/<stem>/ subfolder.
        const string nfcJapaneseVideo = "/media/Anime/ブロリー/ブロリー.mkv";
        const string nfdJapaneseSidecar = "/media/Anime/フ\u3099ロリー/フ\u3099ロリー.ja.hi.ass";
        var jpSidecarMapped = StreamMapper.Map(
            new MediaStream { Index = 3, Type = MediaStreamType.Subtitle, Language = null, Codec = "ass", IsExternal = true, Path = nfdJapaneseSidecar },
            nfcJapaneseVideo);
        Assert.Equal(".ja.hi.ass", jpSidecarMapped.FileName);

        var jpSidecarClassified = Classifier.Classify(jpSidecarMapped);
        Assert.Equal("ja", jpSidecarClassified.Language?.Code);
        Assert.Equal(SubtitleKind.Sdh, jpSidecarClassified.SubtitleKind);

        const string nfdJapaneseSubfolder = "/media/Anime/フ\u3099ロリー/Subtitles/フ\u3099ロリー/2_English_forced.srt";
        var jpSubfolderMapped = StreamMapper.Map(
            new MediaStream { Index = 4, Type = MediaStreamType.Subtitle, Language = null, Codec = "subrip", IsExternal = true, Path = nfdJapaneseSubfolder },
            nfcJapaneseVideo);
        Assert.Equal(".English.forced.srt", jpSubfolderMapped.FileName);

        var jpSubfolderClassified = Classifier.Classify(jpSubfolderMapped);
        Assert.Equal("en", jpSubfolderClassified.Language?.Code);
        Assert.Equal(SubtitleKind.Partial, jpSubfolderClassified.SubtitleKind);
    }

    // T14: Bracketed/weird/uppercase/CJK sidecar filenames:
    // [SubGroup] Movie (2018) [1080p].en-US.hi.ass, 劇場版 ブロリー (2018).zh-Hant.forced.ass, .ENG.SRT, .ENG.FORCED.VTT, .eng.idx/.sub -> Image.
    [Fact]
    public void T14_BracketedCjkUppercaseVttAndVobSubExternalSidecarsClassifyAccurately()
    {
        // Bracketed anime release stem with region + HI flag.
        const string bracketedVideo = "/media/Anime/[SubGroup] Movie (2018) [1080p].mkv";
        const string bracketedSub = "/media/Anime/[SubGroup] Movie (2018) [1080p].en-US.hi.ass";
        var bracketed = Classifier.Classify(StreamMapper.Map(
            new MediaStream { Index = 2, Type = MediaStreamType.Subtitle, Language = null, Codec = "ass", IsExternal = true, Path = bracketedSub },
            bracketedVideo));
        Assert.Equal(".en-US.hi.ass", bracketed.Track.FileName);
        Assert.Equal("en-US", bracketed.Language?.Code);
        Assert.Equal(SubtitleKind.Sdh, bracketed.SubtitleKind);
        Assert.Equal(SubtitleFormat.Text, bracketed.Track.Format);

        // CJK stem with Traditional Chinese + forced.
        const string cjkVideo = "/media/Anime/劇場版 ブロリー (2018).mkv";
        const string cjkSub = "/media/Anime/劇場版 ブロリー (2018).zh-Hant.forced.ass";
        var cjk = Classifier.Classify(StreamMapper.Map(
            new MediaStream { Index = 3, Type = MediaStreamType.Subtitle, Language = null, Codec = "ass", IsExternal = true, Path = cjkSub },
            cjkVideo));
        Assert.Equal(".zh-Hant.forced.ass", cjk.Track.FileName);
        Assert.Equal("zh-Hant", cjk.Language?.Code);
        Assert.Equal(SubtitleKind.Partial, cjk.SubtitleKind);

        // Uppercase .ENG.SRT and .ENG.FORCED.VTT.
        const string plainVideo = "/media/Movies/Film.mkv";
        var upperSrt = Classifier.Classify(StreamMapper.Map(
            new MediaStream { Index = 4, Type = MediaStreamType.Subtitle, Language = null, Codec = "subrip", IsExternal = true, Path = "/media/Movies/Film.ENG.SRT" },
            plainVideo));
        Assert.Equal("en", upperSrt.Language?.Code);
        Assert.Equal(SubtitleKind.Full, upperSrt.SubtitleKind);
        Assert.Equal(SubtitleFormat.Text, upperSrt.Track.Format);

        var upperVtt = Classifier.Classify(StreamMapper.Map(
            new MediaStream { Index = 5, Type = MediaStreamType.Subtitle, Language = null, Codec = "webvtt", IsExternal = true, Path = "/media/Movies/Film.ENG.FORCED.VTT" },
            plainVideo));
        Assert.Equal("en", upperVtt.Language?.Code);
        Assert.Equal(SubtitleKind.Partial, upperVtt.SubtitleKind);
        Assert.Equal(SubtitleFormat.Text, upperVtt.Track.Format);

        // External .idx / .sub VobSub image sidecars resolve as Image format and are rejected under TextOnly.
        var idxTrack = StreamMapper.Map(
            new MediaStream { Index = 6, Type = MediaStreamType.Subtitle, Language = null, Codec = "vobsub", IsExternal = true, Path = "/media/Movies/Film.eng.idx" },
            plainVideo);
        var subTrack = StreamMapper.Map(
            new MediaStream { Index = 7, Type = MediaStreamType.Subtitle, Language = null, Codec = "dvdsub", IsExternal = true, Path = "/media/Movies/Film.eng.sub" },
            plainVideo);
        var idxClassified = Classifier.Classify(idxTrack);
        var subClassified = Classifier.Classify(subTrack);
        Assert.Equal("en", idxClassified.Language?.Code);
        Assert.Equal(SubtitleFormat.Image, idxTrack.Format);
        Assert.Equal("en", subClassified.Language?.Code);
        Assert.Equal(SubtitleFormat.Image, subTrack.Format);

        var textOnlyDecision = Decide(
            new[] { Audio(1, "jpn"), idxTrack, subTrack },
            OriginalAudio("en") with { Format = FormatPreference.TextOnly },
            Item(original: "ja"));
        Assert.Null(textOnlyDecision.SubtitleIndex);
        Assert.True(textOnlyDecision.Has("subs.skipped.image", 6));
        Assert.True(textOnlyDecision.Has("subs.skipped.image", 7));
    }

    // T15: Corrupted/empty-metadata external sidecar (Path="", Codec=null, Language=null, invalid lone surrogate
    // characters) safely classifies without throwing.
    [Fact]
    public void T15_CorruptedEmptyMetadataAndLoneSurrogateSidecarsClassifySafelyWithoutThrowing()
    {
        const string videoPath = "/media/Movies/Corrupt.mkv";

        var emptyStream = new MediaStream
        {
            Index = 2,
            Type = MediaStreamType.Subtitle,
            Language = null,
            Title = null,
            Codec = null,
            IsExternal = true,
            Path = string.Empty,
        };
        var emptyMapped = StreamMapper.Map(emptyStream, videoPath);
        Assert.Null(emptyMapped.FileName);
        var emptyClassified = Classifier.Classify(emptyMapped);
        Assert.Null(emptyClassified.Language);
        Assert.Equal(SubtitleKind.Full, emptyClassified.SubtitleKind);

        // Lone high surrogate in video stem and subtitle path must not throw in NormalizeFormC or TrackClassifier.
        var loneSurrogateVideo = "/media/Movies/Bad\uD800Stem/Bad\uD800Stem.mkv";
        var loneSurrogateSub = "/media/Movies/Bad\uD800Stem/Bad\uD800Stem.eng.srt";
        var surrogateStemMapped = StreamMapper.Map(
            new MediaStream { Index = 3, Type = MediaStreamType.Subtitle, Language = null, Codec = "subrip", IsExternal = true, Path = loneSurrogateSub },
            loneSurrogateVideo);
        Assert.Equal(".eng.srt", surrogateStemMapped.FileName);
        var surrogateStemClassified = Classifier.Classify(surrogateStemMapped);
        Assert.Equal("en", surrogateStemClassified.Language?.Code);

        // Lone surrogate inside the external suffix & title itself must also never throw during classification.
        var loneSurrogateSuffixSub = "/media/Movies/Corrupt.\uD800.srt";
        var surrogateSuffixMapped = StreamMapper.Map(
            new MediaStream { Index = 4, Type = MediaStreamType.Subtitle, Language = null, Title = "Bad\uD800Title", Codec = null, IsExternal = true, Path = loneSurrogateSuffixSub },
            videoPath);
        var surrogateSuffixClassified = Classifier.Classify(surrogateSuffixMapped);
        Assert.Null(surrogateSuffixClassified.Language);
    }

    // T16: External .eng.forced.srt vs .eng.sdh.srt added to a movie with understood English audio (PartialOnly picks
    // .eng.forced.srt, skips .eng.sdh.srt) vs foreign Japanese audio (Full picks .eng.sdh.srt, skips .eng.forced.srt)
    // end-to-end through StreamMapper -> EngineTrackDecider.
    [Fact]
    public void T16_ExternalForcedVsSdhSidecarsSelectCorrectlyOnUnderstoodVsForeignAudioEndToEnd()
    {
        var user = ApiSafetyHost.Person();
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Sidecar Contrast" };

        static MediaSourceInfo MakeSource(string id, string audioLang) => new()
        {
            Id = id,
            Path = "/media/Movies/Sidecar Contrast.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = audioLang, Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Subtitle, Language = null, Codec = "subrip", IsExternal = true, Path = "/media/Movies/Sidecar Contrast.eng.forced.srt" },
                new() { Index = 3, Type = MediaStreamType.Subtitle, Language = null, Codec = "subrip", IsExternal = true, Path = "/media/Movies/Sidecar Contrast.eng.sdh.srt" },
            },
        };

        // Case A: Understood English audio (WhenAudioUnderstood = PartialOnly) -> picks .eng.forced.srt (#2), skips .eng.sdh.srt (#3).
        var understoodResolved = Ctx.Resolve(Ctx.Person(), null, Ctx.Movie(original: "en")) with
        {
            Profile = Starter("en") with
            {
                WhenAudioUnderstood = SubtitleWant.PartialOnly,
                WhenAudioNotUnderstood = SubtitleWant.Full,
                Sdh = Preference.Avoid,
            },
        };
        var understoodDecider = new EngineTrackDecider(
            CallProxy.Create<IProfileResolver>((m, _) => m.Name == nameof(IProfileResolver.Resolve) ? understoodResolved : null).Proxy,
            NullLogger<EngineTrackDecider>.Instance);

        var understoodDecision = understoodDecider.Decide(movie, MakeSource("understood-sidecars", "eng"), user)!;
        Assert.Equal(1, understoodDecision.AudioIndex);
        Assert.Equal(2, understoodDecision.SubtitleIndex);
        Assert.True(understoodDecision.Engine!.AudioUnderstood);
        Assert.True(understoodDecision.Engine.Has("subs.skipped.full", 3));

        // Case B: Foreign Japanese audio (WhenAudioNotUnderstood = Full) -> picks .eng.sdh.srt (#3) over uncertain-forced .eng.forced.srt (#2).
        var foreignResolved = Ctx.Resolve(Ctx.Person(), null, Ctx.Movie(original: "ja")) with
        {
            Profile = OriginalAudio("en") with
            {
                WhenAudioUnderstood = SubtitleWant.PartialOnly,
                WhenAudioNotUnderstood = SubtitleWant.Full,
                Sdh = Preference.Avoid,
            },
        };
        var foreignDecider = new EngineTrackDecider(
            CallProxy.Create<IProfileResolver>((m, _) => m.Name == nameof(IProfileResolver.Resolve) ? foreignResolved : null).Proxy,
            NullLogger<EngineTrackDecider>.Instance);

        var foreignDecision = foreignDecider.Decide(movie, MakeSource("foreign-sidecars", "jpn"), user)!;
        Assert.Equal(1, foreignDecision.AudioIndex);
        Assert.Equal(3, foreignDecision.SubtitleIndex);
        Assert.False(foreignDecision.Engine!.AudioUnderstood);
    }
}
