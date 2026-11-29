using System.Linq;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Xunit;
using static Babelfin.Engine.Tests.Selection.Fx;

namespace Babelfin.Engine.Tests.Selection;

/// <summary>
/// Full subtitles wanted, no labelled track matches, and some subtitle tracks have no language: the subtitles are left to Jellyfin
/// (its own default stands) instead of being turned off.
/// </summary>
public class UnlabelledSubtitleTests
{
    private const string LeftCode = "subs.unlabelled.videodefault";

    private static readonly ResolvedProfile JapaneseAudio = OriginalAudio("en");

    private static ItemFacts Japanese(int? jellyfinSubtitle = null) => Item("ja") with { JellyfinSubtitleIndex = jellyfinSubtitle };

    [Fact]
    public void OneUntaggedSubtitle_FullWanted_IsLeftToJellyfin()
    {
        var d = Decide(new[] { Audio(1, "jpn"), Sub(2, null, external: true) }, JapaneseAudio, Japanese(2));

        Assert.False(d.AudioUnderstood);
        Assert.True(d.SubtitlesWanted);
        Assert.True(d.SubtitlesLeftToVideo);
        Assert.Equal(2, d.SubtitleIndex); // what Jellyfin shows
        var line = d.Trace.Single(l => l.Code == LeftCode);
        Assert.Equal("1", line.Args!["count"]);
        Assert.Equal(2, line.TrackIndex);
        Assert.Contains("1 subtitle track has no language", line.Text, System.StringComparison.Ordinal);
        Assert.Contains("the video's default", d.Explain(), System.StringComparison.Ordinal);
    }

    [Fact]
    public void OneUntaggedSubtitle_JellyfinShowsNothing_StillLeftToJellyfin()
    {
        var d = Decide(new[] { Audio(1, "jpn"), Sub(2, null) }, JapaneseAudio, Japanese());

        Assert.True(d.SubtitlesLeftToVideo);
        Assert.Null(d.SubtitleIndex);
        Assert.Null(d.Trace.Single(l => l.Code == LeftCode).TrackIndex);
        Assert.Contains("Subtitles: the video's default (", d.Explain(), System.StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("und")]
    [InlineData("")]
    public void EveryNoLanguageSpelling_CountsAsUnlabelled(string? language)
    {
        var d = Decide(new[] { Audio(1, "jpn"), Sub(2, language) }, JapaneseAudio, Japanese(2));

        Assert.True(d.SubtitlesLeftToVideo);
        Assert.Equal(2, d.SubtitleIndex);
    }

    [Fact]
    public void UntaggedAndLabelledNonMatching_IsLeftToJellyfin()
    {
        var d = Decide(new[] { Audio(1, "jpn"), Sub(2, "ita"), Sub(3, null) }, JapaneseAudio, Japanese(3));

        Assert.True(d.SubtitlesLeftToVideo);
        Assert.Equal(3, d.SubtitleIndex);
        Assert.Equal("1", d.Trace.Single(l => l.Code == LeftCode).Args!["count"]);
        Assert.True(d.Has("subs.nothing"));
    }

    [Fact]
    public void TwoUntaggedSubtitles_AreCounted()
    {
        var d = Decide(new[] { Audio(1, "jpn"), Sub(2, null), Sub(3, "und") }, JapaneseAudio, Japanese(-1));

        Assert.True(d.SubtitlesLeftToVideo);
        Assert.Null(d.SubtitleIndex);
        Assert.Equal("2", d.Trace.Single(l => l.Code == LeftCode).Args!["count"]);
    }

    [Fact]
    public void LabelledNonMatchingOnly_StaysOff()
    {
        var d = Decide(new[] { Audio(1, "jpn"), Sub(2, "ita") }, JapaneseAudio, Japanese(2));

        Assert.True(d.SubtitlesWanted);
        Assert.False(d.SubtitlesLeftToVideo);
        Assert.Null(d.SubtitleIndex);
        Assert.True(d.Has("subs.nothing"));
        Assert.False(d.Has(LeftCode));
    }

    [Fact]
    public void UntaggedTrackRescuedByTitle_IsChosenAsBefore()
    {
        var d = Decide(new[] { Audio(1, "jpn"), Sub(2, null, "English") }, JapaneseAudio, Japanese());

        Assert.False(d.SubtitlesLeftToVideo);
        Assert.Equal(2, d.SubtitleIndex);
        Assert.True(d.Has("subs.matched", 2));
        Assert.False(d.Has(LeftCode));
    }

    [Fact]
    public void LabelledMatch_StillWinsOverUntagged()
    {
        var d = Decide(new[] { Audio(1, "jpn"), Sub(2, null), Sub(3, "eng") }, JapaneseAudio, Japanese(2));

        Assert.False(d.SubtitlesLeftToVideo);
        Assert.Equal(3, d.SubtitleIndex);
        Assert.True(d.Has("subs.unlabelled.ignored", 2));
    }

    [Fact]
    public void IfNothingMatchesFallback_StillDecidesFirst()
    {
        var profile = JapaneseAudio with { SubtitleLanguages = new[] { "de" }, IfNothingMatches = WhenNothingMatches.FullInAnyBackupLanguage };

        var d = Decide(new[] { Audio(1, "jpn"), Sub(2, null), Sub(3, "eng") }, profile, Japanese(2));

        Assert.False(d.SubtitlesLeftToVideo);
        Assert.Equal(3, d.SubtitleIndex);
        Assert.True(d.Has("subs.fallback", 3));
        Assert.False(d.Has(LeftCode));
    }

    [Fact]
    public void BurnedInWantedLanguage_StillPicksNothing()
    {
        var d = Decide(new[] { Audio(1, "jpn"), Sub(2, null) }, JapaneseAudio, Item("ja", null, "en") with { JellyfinSubtitleIndex = 2 });

        Assert.False(d.SubtitlesLeftToVideo);
        Assert.Null(d.SubtitleIndex);
        Assert.True(d.Has("subs.burnedin"));
    }

    [Fact]
    public void SubtitlesNotWanted_Unchanged()
    {
        var off = Decide(new[] { Audio(1, "eng"), Sub(2, null) }, Starter("en") with { WhenAudioUnderstood = SubtitleWant.Off }, ItemFacts.None with { JellyfinSubtitleIndex = 2 });
        Assert.False(off.SubtitlesWanted);
        Assert.False(off.SubtitlesLeftToVideo);
        Assert.Null(off.SubtitleIndex);
        Assert.True(off.Has("subs.off"));

        // Signs only (the audio is in My languages): an untagged full track is still not used, and nothing is left to Jellyfin.
        var partial = Decide(new[] { Audio(1, "eng"), Sub(2, null) }, Starter("en"), ItemFacts.None with { JellyfinSubtitleIndex = 2 });
        Assert.False(partial.SubtitlesLeftToVideo);
        Assert.Null(partial.SubtitleIndex);
        Assert.False(partial.Has(LeftCode));
    }

    [Fact]
    public void RememberedManualOff_Unchanged()
    {
        var d = Decide(new[] { Audio(1, "jpn"), Sub(2, null) }, JapaneseAudio, Japanese(2), manual: new ManualOverride(null, true, null));

        Assert.False(d.SubtitlesLeftToVideo);
        Assert.Null(d.SubtitleIndex);
        Assert.True(d.Has("subs.manual.off"));
        Assert.False(d.Has(LeftCode));
    }

    [Fact]
    public void RememberedUntaggedPick_IsHonoured()
    {
        var remembered = new ManualOverride(null, false, TrackDescriptor.From(Classify(Sub(2, null, codec: "subrip"))));

        var d = Decide(new[] { Audio(1, "jpn"), Sub(2, null, codec: "subrip") }, JapaneseAudio, Japanese(), manual: remembered);

        Assert.False(d.SubtitlesLeftToVideo);
        Assert.Equal(2, d.SubtitleIndex);
        Assert.True(d.Has("subs.manual", 2));
    }

    [Fact]
    public void WithoutTrace_SameOutcome()
    {
        var tracks = new[] { Audio(1, "jpn"), Sub(2, null), Sub(3, "ita") };
        var eager = Selector.Decide(tracks, Japanese(2), JapaneseAudio);
        var lazy = Selector.Decide(tracks, Japanese(2), JapaneseAudio, includeTrace: false);

        Assert.Equal((eager.SubtitleIndex, eager.SubtitlesLeftToVideo, eager.SubtitlesWanted), (lazy.SubtitleIndex, lazy.SubtitlesLeftToVideo, lazy.SubtitlesWanted));
        Assert.Equal(eager.Explain(), lazy.Explain());
    }
}
