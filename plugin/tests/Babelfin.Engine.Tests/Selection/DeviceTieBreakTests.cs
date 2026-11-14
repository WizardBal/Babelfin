using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Babelfin.Engine.Tests.Regression;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Xunit;
using static Babelfin.Engine.Tests.Selection.Fx;

namespace Babelfin.Engine.Tests.Selection;

/// <summary>
/// The app's limits as a tie-break: an audio track the app can play without converting, or a subtitle track it can show without burning it
/// in, wins only among tracks that match the person's preferences equally. A device-free view only notes that the app is checked when
/// playback starts, and never changes a choice.
/// </summary>
public class DeviceTieBreakTests
{
    private static readonly DeviceCapabilities ShowsText = new(CanShowSubtitle: t => t.Format == SubtitleFormat.Text);

    private static readonly DeviceCapabilities ShowsImages = new(CanShowSubtitle: t => t.Format == SubtitleFormat.Image);

    // ---------- audio ----------

    [Fact]
    public void DirectPlayableBeforeMoreChannels_PicksThePlayableTrack()
    {
        var d = Decide(AacAndTrueHd(), Starter("en"), device: Plays(1));

        Assert.Equal(1, d.AudioIndex);
        var line = Assert.Single(d.Trace, l => l.Code == TraceCodes.AudioTieBreakDevice);
        Assert.Equal(1, line.TrackIndex);
        Assert.Equal("2", line.Args!["other"]);
        Assert.Equal(2, Decide(AacAndTrueHd(), Starter("en")).AudioIndex);
        Assert.Equal(2, Decide(AacAndTrueHd(), Starter("en"), device: new DeviceCapabilities()).AudioIndex);
    }

    [Fact]
    public void RememberedManualTrack_WinsOverTheApp()
    {
        var manual = new ManualOverride(TrackDescriptor.From(Classify(Audio(2, "eng", isDefault: true, codec: "truehd", channels: 8))), false, null);

        var d = Decide(AacAndTrueHd(), Starter("en"), device: Plays(1), manual: manual);

        Assert.Equal(2, d.AudioIndex);
        Assert.True(d.Has(TraceCodes.AudioManual, 2));
        Assert.False(d.Has(TraceCodes.AudioTieBreakDevice));
    }

    [Fact]
    public void AvoidedCommentary_IsNeverPicked_AlthoughOnlyItIsPlayable()
    {
        var tracks = new[] { Audio(1, "eng", "Commentary", codec: "aac", channels: 2), Audio(2, "eng", isDefault: true, codec: "truehd", channels: 8) };

        var d = Decide(tracks, Starter("en"), device: Plays(1));

        Assert.Equal(2, d.AudioIndex);
        Assert.False(d.Has(TraceCodes.AudioTieBreakDevice));
    }

    [Fact]
    public void LanguageOrder_IsNeverCrossed()
    {
        var tracks = new[] { Audio(1, "eng", codec: "aac"), Audio(2, "jpn", codec: "truehd") };

        Assert.Equal(2, Decide(tracks, Starter("en").Chain(Lang("ja"), Lang("en")), device: Plays(1)).AudioIndex);
    }

    [Fact]
    public void AudioDescriptionPreference_IsNeverCrossed()
    {
        var tracks = new[] { Audio(1, "eng", codec: "aac"), Audio(2, "eng", "Audio Description", codec: "truehd") };

        var d = Decide(tracks, Starter("en") with { UsesAudioDescription = true }, device: Plays(1));

        Assert.Equal(2, d.AudioIndex);
        Assert.False(d.Has(TraceCodes.AudioTieBreakDevice));
    }

    [Fact]
    public void TieBreakOrder_IsRespected()
    {
        var channelsFirst = Starter("en") with { TieBreaks = new[] { TieBreak.MoreChannels, TieBreak.DirectPlayable } };

        var d = Decide(AacAndTrueHd(), channelsFirst, device: Plays(1));

        Assert.Equal(2, d.AudioIndex);
        Assert.False(d.Has(TraceCodes.AudioTieBreakDevice));
    }

    [Fact]
    public void NoTieBreaks_TheAppHasNoEffect()
    {
        var none = Starter("en") with { TieBreaks = Array.Empty<TieBreak>() };

        var d = Decide(AacAndTrueHd(), none, device: Plays(2));

        Assert.Equal(1, d.AudioIndex);
        Assert.Equal(1, Decide(AacAndTrueHd(), none).AudioIndex);
        Assert.False(d.Has(TraceCodes.AudioTieBreakDevice));
        Assert.False(Decide(AacAndTrueHd(), none, device: DeviceCapabilities.NotKnown).Has(TraceCodes.AudioTieBreakDeviceUnchecked));
    }

    [Fact]
    public void VideoDefaultReplacement_PicksAPlayableTrackOfTheSameLanguage()
    {
        var tracks = new[] { Audio(1, "eng", "Commentary", isDefault: true), Audio(2, "eng", codec: "aac", channels: 2), Audio(3, "eng", codec: "truehd", channels: 8) };
        var profile = Starter("en").Chain(Step(AudioStepKind.VideoDefault));
        var facts = ItemFacts.None with { JellyfinAudioIndex = 1 };

        var d = Decide(tracks, profile, facts, Plays(2));

        Assert.Equal(2, d.AudioIndex);
        Assert.False(d.AudioLeftToVideo);
        Assert.True(d.Has(TraceCodes.AudioTieBreakDevice, 2));
        Assert.Equal(3, Decide(tracks, profile, facts).AudioIndex);
        Assert.True(Decide(tracks, profile, facts, DeviceCapabilities.NotKnown).Has(TraceCodes.AudioTieBreakDeviceUnchecked, 3));
    }

    // ---------- the app never crosses the language or kind of the choice made without it ----------

    [Fact]
    public void FileDefaultAcrossLanguages_KeepsTheLanguage()
    {
        var tracks = new[] { Audio(1, "spa", isDefault: true, codec: "aac", channels: 2), Audio(2, "eng", isDefault: true, codec: "truehd", channels: 6) };

        var d = Decide(tracks, OriginalAudio("en"), Item("ja"), Plays(1));
        var free = Decide(tracks, OriginalAudio("en"), Item("ja"));

        Assert.Equal(2, d.AudioIndex);
        Assert.False(d.Has(TraceCodes.AudioTieBreakDevice));
        Assert.Equal(free.AudioUnderstood, d.AudioUnderstood);
        Assert.Equal(free.SubtitlesWanted, d.SubtitlesWanted);
    }

    [Fact]
    public void FileDefaultAcrossLanguages_PicksAPlayableTrackOfTheSameLanguage()
    {
        var tracks = new[]
        {
            Audio(1, "spa", isDefault: true, codec: "aac", channels: 2), Audio(2, "eng", isDefault: true, codec: "truehd", channels: 6),
            Audio(3, "eng", isDefault: true, codec: "aac", channels: 2),
        };

        var d = Decide(tracks, OriginalAudio("en"), Item("ja"), Plays(1, 3));

        Assert.Equal(3, d.AudioIndex);
        var line = Assert.Single(d.Trace, l => l.Code == TraceCodes.AudioTieBreakDevice);
        Assert.Equal(3, line.TrackIndex);
        Assert.Equal("Audio #3 (English) was chosen over #2 because this app can play it without converting.", line.Text);
    }

    [Fact]
    public void FallbackAcrossLanguages_KeepsTheLanguage()
    {
        var tracks = new[] { Audio(1, "fra", codec: "aac", channels: 2), Audio(2, "eng", codec: "truehd", channels: 8) };

        var d = Decide(tracks, Starter("en").Chain(Lang("de")), device: Plays(1));

        Assert.Equal(2, d.AudioIndex);
        Assert.True(d.Has(TraceCodes.AudioFallback, 2));
        Assert.False(d.Has(TraceCodes.AudioTieBreakDevice));
    }

    [Fact]
    public void CommentaryThatIsNotAvoided_KeepsTheKind()
    {
        var tracks = new[] { Audio(1, "eng", "Commentary", codec: "aac", channels: 2), Audio(2, "eng", codec: "truehd", channels: 8) };

        Assert.Equal(2, Decide(tracks, Starter("en").Chain(Lang("en")) with { AvoidCommentary = false }, device: Plays(1)).AudioIndex);
    }

    [Fact]
    public void UnknownLanguageInTheFallback_IsNotTheSameLanguage()
    {
        var tracks = new[] { Audio(1, null, codec: "aac", channels: 2), Audio(2, "eng", codec: "truehd", channels: 8) };
        var profile = Starter("en").Chain(Lang("de")) with { UnlabelledAudio = UnlabelledAudioRule.OriginalLanguage };

        var d = Decide(tracks, profile, device: Plays(1));

        Assert.Equal(2, d.AudioIndex);
        Assert.True(d.Has(TraceCodes.AudioUnlabelledUnknown, 1));
    }

    [Fact]
    public void TwoUnknownLanguagesInTheFallback_AreTheSameLanguage()
    {
        // Two unlabelled tracks are not the only track, so neither is assumed to be in the original language and both stay unknown.
        var tracks = new[] { Audio(1, null, codec: "aac", channels: 2), Audio(2, null, codec: "truehd", channels: 8) };
        var profile = Starter("en").Chain(Lang("de"));

        var d = Decide(tracks, profile, device: Plays(1));

        Assert.Equal(1, d.AudioIndex);
        Assert.True(d.Has(TraceCodes.AudioUnlabelledUnknown, 1));
        Assert.True(d.Has(TraceCodes.AudioUnlabelledUnknown, 2));
        Assert.True(d.Has(TraceCodes.AudioFallback, 1));
        var line = Assert.Single(d.Trace, l => l.Code == TraceCodes.AudioTieBreakDevice);
        Assert.Equal(1, line.TrackIndex);
        Assert.Equal("2", line.Args!["other"]);

        var notKnown = Decide(tracks, profile, device: DeviceCapabilities.NotKnown);

        Assert.Equal(2, notKnown.AudioIndex);
        var note = Assert.Single(notKnown.Trace, l => l.Code == TraceCodes.AudioTieBreakDeviceUnchecked);
        Assert.Equal(2, note.TrackIndex);
        Assert.Equal("1", note.Args!["others"]);
    }

    [Fact]
    public void SameLanguageFileDefault_PicksThePlayableTrack()
    {
        var tracks = new[] { Audio(1, "eng", isDefault: true, codec: "aac", channels: 2), Audio(2, "eng", isDefault: true, codec: "truehd", channels: 8) };

        var d = Decide(tracks, OriginalAudio("en"), Item("ja"), Plays(1));

        Assert.Equal(1, d.AudioIndex);
        Assert.True(d.Has(TraceCodes.AudioTieBreakDevice, 1));
    }

    [Fact]
    public void SubtitleStateFollowsTheChoiceMadeWithoutTheApp()
    {
        var tracks = new[] { Audio(1, "eng", codec: "aac", channels: 2), Audio(2, "eng", isDefault: true, codec: "truehd", channels: 8), Sub(3, "eng") };
        var profile = Starter("en").Chain(Lang("en")) with { WhenAudioUnderstood = SubtitleWant.VideoDefault };
        var facts = ItemFacts.None with { JellyfinAudioIndex = 2, JellyfinSubtitleIndex = -1, JellyfinSubtitleMode = "Default", JellyfinSubtitleLanguage = "eng" };

        var d = Decide(tracks, profile, facts, Plays(1));
        var free = Decide(tracks, profile, facts);

        Assert.Equal(1, d.AudioIndex);
        Assert.Equal(2, free.AudioIndex);
        Assert.True(d.SubtitlesLeftToVideo);
        Assert.True(free.SubtitlesLeftToVideo);
        Assert.Equal(free.SubtitleIndex, d.SubtitleIndex);
        Assert.Equal(free.SubtitlesWanted, d.SubtitlesWanted);
        Assert.Equal(SubtitleLines(free), SubtitleLines(d));
    }

    // ---------- the view that checks the app when playback starts ----------

    [Fact]
    public void NotKnown_NeverChangesAChoice_AndOnlyAddsTheCheckedAtPlaybackLine()
    {
        var notes = 0;
        foreach (var (tracks, item, profile, manual) in EquivalenceInputs())
        {
            foreach (var files in new[] { tracks, AlternatingCodecs(tracks) })
            {
                var plain = Selector.Decide(files, item, profile, null, manual);
                var notKnown = Selector.Decide(files, item, profile, DeviceCapabilities.NotKnown, manual);

                Assert.Equal(plain.AudioIndex, notKnown.AudioIndex);
                Assert.Equal(plain.SubtitleIndex, notKnown.SubtitleIndex);
                Assert.Equal(plain.SubtitlesWanted, notKnown.SubtitlesWanted);
                Assert.Equal(plain.AudioUnderstood, notKnown.AudioUnderstood);
                Assert.Equal(plain.AudioLeftToVideo, notKnown.AudioLeftToVideo);
                Assert.Equal(plain.SubtitlesLeftToVideo, notKnown.SubtitlesLeftToVideo);
                Assert.Equal(plain.SubtitlesLeftUnlabelled, notKnown.SubtitlesLeftUnlabelled);
                Assert.Equal(plain.Trace.Select(Line), notKnown.Trace.Where(l => l.Code != TraceCodes.AudioTieBreakDeviceUnchecked).Select(Line));
                notes += notKnown.Trace.Count(l => l.Code == TraceCodes.AudioTieBreakDeviceUnchecked);
            }
        }

        Assert.True(notes > 0, "no input gave a checked-at-playback line, so the comparison proves nothing");
    }

    [Fact]
    public void Unchecked_AlsoWhenTheCodecsAreTheSame()
    {
        var d = Decide(AacAndTrueHd(), Starter("en"), device: DeviceCapabilities.NotKnown);

        Assert.Equal(2, d.AudioIndex);
        var line = Assert.Single(d.Trace, l => l.Code == TraceCodes.AudioTieBreakDeviceUnchecked);
        Assert.Equal(2, line.TrackIndex);
        Assert.Equal("1", line.Args!["others"]);
        Assert.Contains("; checked against the app when playback starts.", d.Explain(), StringComparison.Ordinal);
        Assert.False(Decide(AacAndTrueHd(), Starter("en")).Has(TraceCodes.AudioTieBreakDeviceUnchecked));

        // An app can still play only one of two tracks of one codec (a browser direct-plays only a file's first audio track).
        var bothAac = new[] { Audio(1, "eng", codec: "aac", channels: 2), Audio(2, "eng", isDefault: true, codec: "aac", channels: 8) };
        var same = Decide(bothAac, Starter("en"), device: DeviceCapabilities.NotKnown);
        Assert.Equal(2, same.AudioIndex);
        var sameLine = Assert.Single(same.Trace, l => l.Code == TraceCodes.AudioTieBreakDeviceUnchecked);
        Assert.Equal(2, sameLine.TrackIndex);
        Assert.Equal("1", sameLine.Args!["others"]);
        Assert.Contains("; checked against the app when playback starts.", same.Explain(), StringComparison.Ordinal);
        Assert.False(Decide(bothAac, Starter("en")).Has(TraceCodes.AudioTieBreakDeviceUnchecked));
    }

    [Fact]
    public void Unchecked_ListsTheChosenTrackFirst_ThenTheOthersInRankingOrder()
    {
        // More channels rank #2, #3, #1, which is not the index order, so a list sorted by index would fail here.
        var tracks = new[] { Audio(1, "eng", codec: "aac", channels: 2), Audio(2, "eng", codec: "truehd", channels: 8), Audio(3, "eng", codec: "ac3", channels: 6) };

        var d = Decide(tracks, Starter("en"), device: DeviceCapabilities.NotKnown);

        Assert.Equal(2, d.AudioIndex);
        var line = Assert.Single(d.Trace, l => l.Code == TraceCodes.AudioTieBreakDeviceUnchecked);
        Assert.Equal("Audio #2, #3 and #1 match your preferences equally; which of them this app can play without converting is checked when playback starts.", line.Text);
        Assert.Equal("3,1", line.Args!["others"]);
    }

    [Fact]
    public void Unchecked_OnlyWhenTheAppIsAheadOfTheDecidingKey()
    {
        var channelsFirst = Starter("en") with { TieBreaks = new[] { TieBreak.MoreChannels, TieBreak.DirectPlayable } };

        Assert.False(Decide(AacAndTrueHd(), channelsFirst, device: DeviceCapabilities.NotKnown).Has(TraceCodes.AudioTieBreakDeviceUnchecked));

        var sameChannels = new[] { Audio(1, "eng", codec: "aac", channels: 2), Audio(2, "eng", codec: "truehd", channels: 2) };
        var d = Decide(sameChannels, channelsFirst, device: DeviceCapabilities.NotKnown);
        Assert.Equal(1, d.AudioIndex);
        Assert.True(d.Has(TraceCodes.AudioTieBreakDeviceUnchecked, 1));
    }

    // ---------- subtitles ----------

    [Fact]
    public void SdhPreferred_KeepsTheImageSdhTrack_WhenOnlyTextCanBeShown()
    {
        var tracks = new[] { Audio(1, "jpn"), Sub(2, "eng", "SDH", hi: true, format: SubtitleFormat.Image, codec: "pgssub"), Sub(3, "eng", format: SubtitleFormat.Text, codec: "subrip") };

        var d = Decide(tracks, FullSubtitles() with { Sdh = Preference.Prefer }, device: ShowsText);

        Assert.Equal(2, d.SubtitleIndex);
        Assert.False(d.Has(TraceCodes.SubsDevice));
    }

    [Fact]
    public void TextPreferred_IsKept_WhenOnlyImagesCanBeShown()
    {
        var tracks = new[] { Audio(1, "jpn"), Sub(2, "eng", format: SubtitleFormat.Image, codec: "pgssub"), Sub(3, "eng", format: SubtitleFormat.Text, codec: "subrip") };

        var d = Decide(tracks, FullSubtitles(), device: ShowsImages);

        Assert.Equal(3, d.SubtitleIndex);
        Assert.False(d.Has(TraceCodes.SubsDevice));
    }

    [Fact]
    public void EmbeddedPreferred_KeepsTheEmbeddedAssTrack_WhenOnlyTheExternalSrtCanBeShown()
    {
        var tracks = new[]
        {
            Audio(1, "jpn"), Sub(2, "eng", format: SubtitleFormat.Text, codec: "ass"),
            Sub(3, "eng", external: true, format: SubtitleFormat.Text, codec: "subrip", fileName: "Show.S01E01.en.srt"),
        };

        var d = Decide(tracks, FullSubtitles() with { Embedded = EmbeddedPreference.PreferEmbedded }, device: Shows(3));

        Assert.Equal(2, d.SubtitleIndex);
        Assert.False(d.Has(TraceCodes.SubsDevice));

        // Without the embedded preference the two tracks match equally, so the app decides.
        var neutral = Decide(tracks, FullSubtitles(), device: Shows(3));
        Assert.Equal(3, neutral.SubtitleIndex);
        Assert.True(neutral.Has(TraceCodes.SubsDevice, 3));
    }

    [Fact]
    public void NoPreferences_TextSdhBeatsAnImageFullTrackTheAppCannotShow()
    {
        var tracks = new[] { Audio(1, "jpn"), Sub(2, "eng", format: SubtitleFormat.Image, codec: "pgssub"), Sub(3, "eng", "SDH", hi: true, format: SubtitleFormat.Text, codec: "subrip") };
        var profile = FullSubtitles() with { Format = FormatPreference.Neutral };

        var d = Decide(tracks, profile, device: new DeviceCapabilities(SupportsImageSubtitles: false));

        Assert.Equal(2, Decide(tracks, profile).SubtitleIndex);
        Assert.Equal(3, d.SubtitleIndex);
        var line = Assert.Single(d.Trace, l => l.Code == TraceCodes.SubsDevice);
        Assert.Equal(3, line.TrackIndex);
        Assert.Equal("Subtitle #3 (English SDH) was chosen over #2 because this app can show it without burning it into the picture.", line.Text);
        Assert.EndsWith("Japanese is outside My languages; this app can show it without burning it in.", d.Explain(), StringComparison.Ordinal);
    }

    [Fact]
    public void TextOnly_NeverShowsAnImage()
    {
        var tracks = new[] { Audio(1, "jpn"), Sub(2, "eng", format: SubtitleFormat.Image, codec: "pgssub"), Sub(3, "eng", format: SubtitleFormat.Text, codec: "subrip") };
        var textOnly = FullSubtitles() with { Format = FormatPreference.TextOnly };

        var d = Decide(tracks, textOnly, device: ShowsImages);

        Assert.Equal(3, d.SubtitleIndex);
        Assert.True(d.Has(TraceCodes.SubsSkippedImage, 2));
        Assert.False(d.Has(TraceCodes.SubsDevice));
        Assert.Null(Decide(new[] { Audio(1, "jpn"), Sub(2, "eng", format: SubtitleFormat.Image, codec: "pgssub") }, textOnly, device: ShowsImages).SubtitleIndex);
    }

    [Fact]
    public void CanShowSubtitle_OverridesTheTwoBooleans()
    {
        var tracks = new[] { Audio(1, "jpn"), Sub(2, "eng", format: SubtitleFormat.Text, codec: "subrip"), Sub(3, "eng", format: SubtitleFormat.Image, codec: "pgssub") };
        var profile = FullSubtitles() with { Format = FormatPreference.Neutral };

        Assert.Equal(2, Decide(tracks, profile, device: new DeviceCapabilities(SupportsImageSubtitles: false)).SubtitleIndex);

        var d = Decide(tracks, profile, device: new DeviceCapabilities(SupportsImageSubtitles: false, CanShowSubtitle: t => t.Format == SubtitleFormat.Image));

        Assert.Equal(3, d.SubtitleIndex);
        Assert.True(d.Has(TraceCodes.SubsDevice, 3));
    }

    [Fact]
    public void UnlabelledForcedFallback_RanksTheAppBelowTheFormatPreference()
    {
        // English audio is in My languages, so only partial subtitles are wanted and the forced tracks with no language tag are the fallback.
        var profile = Starter("en").Chain(Step(AudioStepKind.FirstTrack));
        var bothText = new[]
        {
            Audio(1, "eng"), Sub(2, null, isForced: true, format: SubtitleFormat.Text, codec: "subrip"), Sub(3, null, isForced: true, format: SubtitleFormat.Text, codec: "ass"),
        };

        var d = Decide(bothText, profile, device: Shows(3));

        Assert.Equal(3, d.SubtitleIndex);
        Assert.True(d.Has(TraceCodes.SubsFallback, 3));
        var line = Assert.Single(d.Trace, l => l.Code == TraceCodes.SubsDevice);
        Assert.Equal(3, line.TrackIndex);
        Assert.Equal("2", line.Args!["other"]);
        Assert.EndsWith("so a fallback; this app can show it without burning it in.", d.Explain(), StringComparison.Ordinal);

        // The text preference ranks above the app: the text track stays although only the image track can be shown.
        var textAndImage = new[]
        {
            Audio(1, "eng"), Sub(2, null, isForced: true, format: SubtitleFormat.Text, codec: "subrip"), Sub(3, null, isForced: true, format: SubtitleFormat.Image, codec: "pgssub"),
        };
        var kept = Decide(textAndImage, profile, device: Shows(3));
        Assert.Equal(2, kept.SubtitleIndex);
        Assert.False(kept.Has(TraceCodes.SubsDevice));
    }

    // ---------- the deferred trace ----------

    [Fact]
    public void EagerAndDeferredTraces_AreIdenticalForEveryDeviceInput()
    {
        var deviceLines = 0;
        foreach (var (tracks, profile, item, device) in DeviceInputs())
        {
            var eager = Selector.Decide(tracks, item, profile, device, null, includeTrace: true);
            var deferred = Selector.Decide(tracks, item, profile, device, null, includeTrace: false);

            Assert.Equal(eager.AudioIndex, deferred.AudioIndex);
            Assert.Equal(eager.SubtitleIndex, deferred.SubtitleIndex);
            Assert.Equal(eager.Trace.Select(Line), deferred.Trace.Select(Line));
            Assert.Equal(eager.Explain(), deferred.Explain());
            deviceLines += eager.Trace.Count(l => l.Code is TraceCodes.AudioTieBreakDevice or TraceCodes.AudioTieBreakDeviceUnchecked or TraceCodes.SubsDevice);
        }

        Assert.True(deviceLines > 0, "no input gave a line about the app's limits, so the comparison proves nothing");
    }

    // ---------- fixtures ----------

    /// <summary>English AAC stereo, then English TrueHD 7.1 flagged default: more channels and lossless favour #2, the app favours #1.</summary>
    private static Track[] AacAndTrueHd() => new[] { Audio(1, "eng", codec: "aac", channels: 2), Audio(2, "eng", isDefault: true, codec: "truehd", channels: 8) };

    /// <summary>Full subtitles for Japanese audio, chosen by the first-track step.</summary>
    private static ResolvedProfile FullSubtitles() => Starter("en").Chain(Step(AudioStepKind.FirstTrack));

    private static DeviceCapabilities Plays(params int[] indices) => new(CanDirectPlayAudio: t => indices.Contains(t.Index));

    private static DeviceCapabilities Shows(params int[] indices) => new(CanShowSubtitle: t => indices.Contains(t.Index));

    private static IReadOnlyList<Track> AlternatingCodecs(IReadOnlyList<Track> tracks) =>
        tracks.Select(t => t.Type == TrackType.Audio ? t with { Codec = t.Index % 2 == 0 ? "aac" : "truehd" } : t).ToArray();

    // The corpus never offers two audio tracks of one language and kind in one pool, so its settings are repeated over files that do;
    // without them no checked-at-playback line could appear and the comparison would prove nothing.
    private static List<(IReadOnlyList<Track> Tracks, ItemFacts Item, ResolvedProfile Profile, ManualOverride? Manual)> EquivalenceInputs()
    {
        var inputs = SelectionSafetyTests.TraceCorpusInputs().ToList();
        var first = inputs[0].Tracks;
        var settings = inputs.Where(i => ReferenceEquals(i.Tracks, first)).Select(i => (i.Item, i.Profile, i.Manual)).ToList();
        var sameLanguage = new[]
        {
            new[] { Audio(1, "eng"), Audio(2, "eng", isDefault: true), Sub(3, "eng"), Sub(4, "eng", "Signs & Songs", isForced: true) },
            new[] { Audio(1, "jpn", channels: 2), Audio(2, "jpn", isDefault: true, channels: 2), Audio(3, "eng"), Sub(4, "eng"), Sub(5, null) },
        };
        foreach (var tracks in sameLanguage)
        {
            foreach (var (item, profile, manual) in settings)
            {
                inputs.Add((Tracks: tracks, Item: item, Profile: profile, Manual: manual));
            }
        }

        return inputs;
    }

    private static IEnumerable<(Track[] Tracks, ResolvedProfile Profile, ItemFacts Item, DeviceCapabilities Device)> DeviceInputs()
    {
        var files = new[]
        {
            AacAndTrueHd().Concat(new[] { Sub(3, "eng", format: SubtitleFormat.Image, codec: "pgssub"), Sub(4, "eng", format: SubtitleFormat.Text, codec: "subrip") }).ToArray(),
            new[] { Audio(1, "spa", isDefault: true, codec: "aac", channels: 2), Audio(2, "eng", isDefault: true, codec: "truehd", channels: 6), Audio(3, "eng", isDefault: true, codec: "aac", channels: 2) },
            new[]
            {
                Audio(1, "jpn", codec: "ac3", channels: 6), Audio(2, "jpn", isDefault: true, codec: "dts", channels: 6),
                Sub(3, "eng", "SDH", hi: true, format: SubtitleFormat.Image, codec: "pgssub"), Sub(4, "eng", format: SubtitleFormat.Text, codec: "ass"),
            },
            new[] { Audio(1, "eng", "Commentary", isDefault: true), Audio(2, "eng", codec: "aac", channels: 2), Audio(3, "eng", codec: "truehd", channels: 8) },
            new[] { Audio(1, "eng"), Sub(2, null, isForced: true, format: SubtitleFormat.Text, codec: "subrip"), Sub(3, null, isForced: true, format: SubtitleFormat.Text, codec: "ass") },
        };
        var profiles = new[]
        {
            Starter("en"), Starter("en") with { Format = FormatPreference.Neutral, WhenAudioUnderstood = SubtitleWant.Full }, OriginalAudio("en"),
            Starter("en").Chain(Lang("de")), Starter("en").Chain(Step(AudioStepKind.VideoDefault)),
        };
        var devices = new[]
        {
            DeviceCapabilities.NotKnown, Plays(1), Plays(2), Shows(3), Shows(4), new DeviceCapabilities(CanDirectPlayAudio: t => t.Index == 1, CanShowSubtitle: t => t.Index == 4),
            new DeviceCapabilities(SupportsImageSubtitles: false),
        };
        var facts = new[] { Item("ja"), ItemFacts.None with { JellyfinAudioIndex = 1 } };
        foreach (var tracks in files)
        foreach (var profile in profiles)
        foreach (var item in facts)
        foreach (var device in devices)
            yield return (tracks, profile, item, device);
    }

    private static IEnumerable<string> SubtitleLines(Decision decision) =>
        decision.Trace.Where(l => l.Code.StartsWith("subs.", StringComparison.Ordinal)).Select(Line);

    private static string Line(TraceLine line) =>
        line.Code + "|" + (line.TrackIndex?.ToString(CultureInfo.InvariantCulture) ?? "-") + "|" + line.Text + "|"
        + string.Join(";", (line.Args ?? new Dictionary<string, string>()).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value));
}
