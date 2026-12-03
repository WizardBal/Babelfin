using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Xunit;
using static Babelfin.Engine.Tests.Selection.Fx;

namespace Babelfin.Engine.Tests.Selection;

/// <summary>
/// SDH at "No preference": the text/image and embedded/external preferences decide between plain full and SDH tracks;
/// plain full before SDH only breaks a remaining tie. "Prefer" and "Avoid" keep kind first.
/// </summary>
public class SdhNoPreferenceTests
{
    private static readonly ResolvedProfile JapaneseAudio = OriginalAudio("en");

    private static readonly ItemFacts Japanese = Item(original: "ja");

    private static Track PgsFull(int index) => Sub(index, "eng", format: SubtitleFormat.Image, codec: "hdmv_pgs_subtitle");

    private static Track SrtSdh(int index) => Sub(index, "eng", "English SDH", hi: true, format: SubtitleFormat.Text, codec: "subrip");

    private static Track SrtFull(int index) => Sub(index, "eng", format: SubtitleFormat.Text, codec: "subrip");

    [Fact]
    public void Fixtures_AreClassifiedAsIntended()
    {
        Assert.Equal(SubtitleKind.Full, Classify(PgsFull(2)).SubtitleKind);
        Assert.Equal(SubtitleKind.Sdh, Classify(SrtSdh(3)).SubtitleKind);
        Assert.Equal(SubtitleKind.Full, Classify(SrtFull(3)).SubtitleKind);
    }

    [Fact]
    public void Neutral_PreferText_PicksTextSdhOverImageFull()
    {
        Assert.Equal(FormatPreference.PreferText, JapaneseAudio.Format);
        Assert.Equal(Preference.Neutral, JapaneseAudio.Sdh);

        var d = Decide(new[] { Audio(1, "jpn"), PgsFull(2), SrtSdh(3) }, JapaneseAudio, Japanese);

        Assert.Equal(3, d.SubtitleIndex);
    }

    [Fact]
    public void Neutral_PreferText_DoesNotDependOnStreamOrder()
    {
        var d = Decide(new[] { Audio(1, "jpn"), SrtSdh(2), PgsFull(3) }, JapaneseAudio, Japanese);

        Assert.Equal(2, d.SubtitleIndex);
    }

    [Fact]
    public void Neutral_SameFormats_StillPicksPlainFull()
    {
        Assert.Equal(2, Decide(new[] { Audio(1, "jpn"), SrtFull(2), SrtSdh(3) }, JapaneseAudio, Japanese).SubtitleIndex);
        Assert.Equal(3, Decide(new[] { Audio(1, "jpn"), SrtSdh(2), SrtFull(3) }, JapaneseAudio, Japanese).SubtitleIndex);
        Assert.Equal(2, Decide(new[] { Audio(1, "jpn"), PgsFull(2), Sub(3, "eng", "English SDH", hi: true, format: SubtitleFormat.Image, codec: "hdmv_pgs_subtitle") }, JapaneseAudio, Japanese).SubtitleIndex);
    }

    [Fact]
    public void Neutral_FormatNeutral_PicksPlainFull()
    {
        var d = Decide(new[] { Audio(1, "jpn"), PgsFull(2), SrtSdh(3) }, JapaneseAudio with { Format = FormatPreference.Neutral }, Japanese);

        Assert.Equal(2, d.SubtitleIndex);
    }

    [Fact]
    public void Neutral_EmbeddedPreference_ComesBeforePlainVersusSdh()
    {
        var external = Sub(3, "eng", "English SDH", hi: true, external: true, format: SubtitleFormat.Text, codec: "subrip");
        var profile = JapaneseAudio with { Embedded = EmbeddedPreference.PreferExternal };

        Assert.Equal(3, Decide(new[] { Audio(1, "jpn"), SrtFull(2), external }, profile, Japanese).SubtitleIndex);
        Assert.Equal(2, Decide(new[] { Audio(1, "jpn"), SrtFull(2), external }, JapaneseAudio, Japanese).SubtitleIndex);
    }

    [Fact]
    public void Neutral_FullStillBeatsPartial_WhateverTheFormat()
    {
        var signs = Sub(3, "eng", "Signs & Songs", isForced: true, format: SubtitleFormat.Text, codec: "ass");

        var d = Decide(new[] { Audio(1, "jpn"), PgsFull(2), signs }, JapaneseAudio, Japanese);

        Assert.Equal(2, d.SubtitleIndex);
        Assert.True(d.Has("subs.skipped.partial", 3));
    }

    [Fact]
    public void Prefer_StillPicksSdh()
    {
        Assert.Equal(3, Decide(new[] { Audio(1, "jpn"), PgsFull(2), SrtSdh(3) }, JapaneseAudio with { Sdh = Preference.Prefer }, Japanese).SubtitleIndex);
        Assert.Equal(3, Decide(new[] { Audio(1, "jpn"), SrtFull(2), Sub(3, "eng", "English SDH", hi: true, format: SubtitleFormat.Image, codec: "hdmv_pgs_subtitle") }, JapaneseAudio with { Sdh = Preference.Prefer }, Japanese).SubtitleIndex);
    }

    [Fact]
    public void Avoid_StillPicksPlainFull()
    {
        var d = Decide(new[] { Audio(1, "jpn"), PgsFull(2), SrtSdh(3) }, JapaneseAudio with { Sdh = Preference.Avoid }, Japanese);

        Assert.Equal(2, d.SubtitleIndex);
        Assert.True(d.Has("subs.skipped.sdh", 3));
    }

    [Fact]
    public void Neutral_TextOnly_PicksTheTextSdh()
    {
        var d = Decide(new[] { Audio(1, "jpn"), PgsFull(2), SrtSdh(3) }, JapaneseAudio with { Format = FormatPreference.TextOnly }, Japanese);

        Assert.Equal(3, d.SubtitleIndex);
    }
}
