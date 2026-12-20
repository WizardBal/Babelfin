using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Xunit;
using static Babelfin.Engine.Tests.Selection.Fx;

namespace Babelfin.Engine.Tests.Selection;

/// <summary>
/// Regression tests protecting subtitle classification (Signs &amp; Songs vs Full vs SDH vs Forced)
/// and native Jellyfin subtitle-mode policy parity (R4).
/// </summary>
public sealed class ClassificationAndPolicyRegressionTests
{
    [Fact]
    public void AnimeMultiSubtitleMatrixPrefersFullOverDefaultSignsAndSongsOnForeignAudioAndSignsOnUnderstood()
    {
        var tracks = new[]
        {
            Audio(1, "eng", "English Dub"),
            Audio(2, "jpn", "Japanese Original", isOriginal: true),
            Audio(3, "eng", "Director's Commentary"),
            Sub(4, "eng", "Signs & Songs", isDefault: true, isForced: false, format: SubtitleFormat.Text, codec: "ass"),
            Sub(5, "eng", "Forced Foreign Parts", isDefault: false, isForced: true, format: SubtitleFormat.Text, codec: "ass"),
            Sub(6, "eng", "Full Dialogue", isDefault: false, isForced: false, format: SubtitleFormat.Text, codec: "ass"),
            Sub(7, "eng", "English SDH", isDefault: false, isForced: false, hi: true, format: SubtitleFormat.Text, codec: "srt"),
        };

        // Foreign audio (Japanese original) with Full subtitles wanted: #6 Full beats default-flagged #4 Signs & Songs and #5 Forced.
        var foreignProfile = OriginalAudio("en") with
        {
            WhenAudioNotUnderstood = SubtitleWant.Full,
            WhenAudioUnderstood = SubtitleWant.PartialOnly,
        };
        var foreignDecision = Decide(tracks, foreignProfile, Item(original: "ja"));
        Assert.Equal(2, foreignDecision.AudioIndex);
        Assert.Equal(6, foreignDecision.SubtitleIndex);
        Assert.True(foreignDecision.Has("subs.skipped.partial", 4));
        Assert.True(foreignDecision.Has("subs.skipped.partial", 5));

        // Understood audio (English dub, avoiding commentary #3) with PartialOnly wanted: default #4 Signs & Songs wins over #6 Full and #7 SDH.
        var understoodProfile = Starter("en") with
        {
            WhenAudioUnderstood = SubtitleWant.PartialOnly,
            WhenAudioNotUnderstood = SubtitleWant.Full,
        };
        var understoodDecision = Decide(tracks, understoodProfile, Item(original: "ja"));
        Assert.Equal(1, understoodDecision.AudioIndex);
        Assert.Equal(4, understoodDecision.SubtitleIndex);
        Assert.True(understoodDecision.Has("subs.skipped.full", 6));
        Assert.True(understoodDecision.Has("subs.skipped.full", 7));
    }

    [Fact]
    public void UncertainForcedSubtitleIsDeferredBelowConfirmedFullAcrossAllWantedLanguagesAndChosenAsFallback()
    {
        var profile = OriginalAudio("en") with
        {
            Reads = new[] { "en", "fr" },
            SubtitleLanguages = new[] { "en", "fr" },
            WhenAudioNotUnderstood = SubtitleWant.Full,
        };

        // English has only an uncertain forced track (IsForced=true, no partial keywords), while French has a confirmed Full track.
        var withFrenchFull = new[]
        {
            Audio(1, "jpn", isOriginal: true),
            Sub(2, "eng", title: null, isForced: true, format: SubtitleFormat.Text, codec: "srt"),
            Sub(3, "fre", title: "Français", isForced: false, format: SubtitleFormat.Text, codec: "srt"),
        };
        var multiLang = Decide(withFrenchFull, profile, Item(original: "ja"));
        Assert.Equal(1, multiLang.AudioIndex);
        Assert.Equal(3, multiLang.SubtitleIndex);

        // When no wanted language has a confirmed Full or SDH track, the uncertain English forced track is chosen instead of turning subs off.
        var onlyUncertainForced = new[]
        {
            Audio(1, "jpn", isOriginal: true),
            Sub(2, "eng", title: null, isForced: true, format: SubtitleFormat.Text, codec: "srt"),
            Sub(3, "ger", title: "Deutsch", isForced: false, format: SubtitleFormat.Text, codec: "srt"),
        };
        var fallback = Decide(onlyUncertainForced, profile, Item(original: "ja"));
        Assert.Equal(1, fallback.AudioIndex);
        Assert.Equal(2, fallback.SubtitleIndex);
    }

    [Fact]
    public void SdhThreeWayPreferenceAndAlwaysShowSubtitlesPreserveTieBreakAndFallbackSemantics()
    {
        var mixedTracks = new[]
        {
            Audio(1, "eng", isDefault: true),
            Audio(2, "jpn", isOriginal: true),
            Sub(3, "eng", "English Full PGS", format: SubtitleFormat.Image, codec: "pgssub"),
            Sub(4, "eng", "English SDH", hi: true, format: SubtitleFormat.Text, codec: "srt"),
            Sub(5, "eng", "English Full SRT", external: true, format: SubtitleFormat.Text, codec: "srt"),
        };

        // Sdh = Prefer chooses SDH (#4) even when plain Full text (#5) exists.
        var preferSdh = Decide(mixedTracks, OriginalAudio("en") with { Sdh = Preference.Prefer }, Item(original: "ja"));
        Assert.Equal(4, preferSdh.SubtitleIndex);

        // Sdh = Neutral with PreferText lets format beat kind (SDH text #4 beats Full PGS #3), and plain Full text (#5) wins ties over SDH text (#4).
        var neutralWithoutFullText = Decide(new[] { mixedTracks[0], mixedTracks[1], mixedTracks[2], mixedTracks[3] },
            OriginalAudio("en") with { Sdh = Preference.Neutral, Format = FormatPreference.PreferText }, Item(original: "ja"));
        Assert.Equal(4, neutralWithoutFullText.SubtitleIndex);

        var neutralWithBothText = Decide(mixedTracks,
            OriginalAudio("en") with { Sdh = Preference.Neutral, Format = FormatPreference.PreferText }, Item(original: "ja"));
        Assert.Equal(5, neutralWithBothText.SubtitleIndex);

        // Sdh = Avoid skips SDH when Full exists (#5), yet still falls back to SDH (#4) when ONLY SDH exists.
        var avoidWithFull = Decide(mixedTracks, OriginalAudio("en") with { Sdh = Preference.Avoid }, Item(original: "ja"));
        Assert.Equal(5, avoidWithFull.SubtitleIndex);
        Assert.True(avoidWithFull.Has("subs.skipped.sdh", 4));

        var avoidOnlySdh = Decide(new[] { mixedTracks[1], mixedTracks[3] },
            OriginalAudio("en") with { Sdh = Preference.Avoid }, Item(original: "ja"));
        Assert.Equal(4, avoidOnlySdh.SubtitleIndex);

        // PrefersSdh ("Always show subtitles") forces Full subtitles even when audio is understood and WhenAudioUnderstood == Off.
        var alwaysShow = Decide(mixedTracks, Starter("en") with
        {
            WhenAudioUnderstood = SubtitleWant.Off,
            PrefersSdh = true,
            Sdh = Preference.Prefer,
        }, Item(original: "en"));
        Assert.Equal(1, alwaysShow.AudioIndex);
        Assert.Equal(4, alwaysShow.SubtitleIndex);
        Assert.True(alwaysShow.SubtitlesWanted);
    }

    [Fact]
    public void NativeJellyfinSubtitleModesRecomputeIdenticallyAcrossAllFiveModesWhenBabelfinChangesAudio()
    {
        var tracks = new[]
        {
            Audio(1, "eng", isDefault: true),
            Audio(2, "jpn", isOriginal: true),
            Sub(3, "eng", "Forced", isForced: true, format: SubtitleFormat.Text, codec: "srt"),
            Sub(4, "eng", "Full", isDefault: false, format: SubtitleFormat.Text, codec: "srt"),
            Sub(5, "spa", "External Spanish", external: true, format: SubtitleFormat.Text, codec: "srt"),
        };

        var profile = OriginalAudio("en") with
        {
            WhenAudioUnderstood = SubtitleWant.VideoDefault,
            WhenAudioNotUnderstood = SubtitleWant.VideoDefault,
        };

        // Jellyfin originally picked English audio (#1) and forced English subtitle (#3). Babelfin switches audio to Japanese (#2).
        var expectedByMode = new (string Mode, int? ExpectedSubtitle)[]
        {
            ("Default", 5),    // External subtitle wins Jellyfin's Default ordering (IsExternal > IsDefault > IsForced).
            ("Always", 4),     // Non-forced matching language ("eng") beats forced.
            ("OnlyForced", 3), // Forced matching language ("eng").
            ("None", null),    // Never show subtitles.
            ("Smart", 4),      // Audio changed to "jpn" != "eng", so Smart picks matching full "eng" (#4).
        };

        foreach (var (mode, expectedSubtitle) in expectedByMode)
        {
            var facts = new ItemFacts(
                OriginalLanguage: "ja",
                LibraryUsualOriginalLanguage: null,
                BurnedInLanguages: Array.Empty<string>(),
                IsEpisode: true,
                JellyfinAudioIndex: 1,
                JellyfinSubtitleIndex: 3,
                JellyfinSubtitleMode: mode,
                JellyfinSubtitleLanguage: "eng",
                JellyfinSubtitleLanguages: new[] { "eng" });

            var decision = Decide(tracks, profile, facts);
            Assert.Equal(2, decision.AudioIndex);
            Assert.False(decision.SubtitlesLeftToVideo);
            Assert.Equal(expectedSubtitle, decision.SubtitleIndex);
            Assert.Equal(expectedSubtitle is not null, decision.SubtitlesWanted);
        }
    }

    [Fact]
    public void NativeJellyfinSubtitlePolicyIsPreservedUnchangedWhenBabelfinSelectsSameAudioAsJellyfin()
    {
        var tracks = new[]
        {
            Audio(1, "eng", "AAC Stereo", codec: "aac", channels: 2, isDefault: true),
            Audio(2, "eng", "TrueHD 5.1", codec: "truehd", channels: 6, isLossless: true),
            Audio(3, "en", "English Alternate Tag", codec: "aac", channels: 2),
            Sub(4, "eng", "Full", format: SubtitleFormat.Text, codec: "srt"),
        };

        var profile = Starter("en") with
        {
            WhenAudioUnderstood = SubtitleWant.VideoDefault,
            WhenAudioNotUnderstood = SubtitleWant.VideoDefault,
        };

        // Case 1: Babelfin picks exact audio Jellyfin already selected (#2 lossless) -> preserves Jellyfin's subtitle Off without recomputing.
        var sameExact = new ItemFacts(
            OriginalLanguage: "en",
            LibraryUsualOriginalLanguage: null,
            BurnedInLanguages: Array.Empty<string>(),
            IsEpisode: false,
            JellyfinAudioIndex: 2,
            JellyfinSubtitleIndex: -1,
            JellyfinSubtitleMode: "Always",
            JellyfinSubtitleLanguage: "eng",
            JellyfinSubtitleLanguages: new[] { "eng" });
        var exactDecision = Decide(tracks, profile, sameExact);
        Assert.Equal(2, exactDecision.AudioIndex);
        Assert.True(exactDecision.SubtitlesLeftToVideo);
        Assert.Null(exactDecision.SubtitleIndex);

        // Case 2: Jellyfin remembered app's playable audio (#1 "eng") while Babelfin picks #2 ("eng", same language/kind/raw tag) with JellyfinAudioMayBeAppsTrack=true -> still preserved.
        var appTrackFacts = sameExact with { JellyfinAudioIndex = 1, JellyfinAudioMayBeAppsTrack = true };
        var appTrackDecision = Decide(tracks, profile, appTrackFacts);
        Assert.Equal(2, appTrackDecision.AudioIndex);
        Assert.True(appTrackDecision.SubtitlesLeftToVideo);
        Assert.Null(appTrackDecision.SubtitleIndex);

        // Case 3: Jellyfin's remembered audio had raw tag "en" (#3) while Babelfin picks #2 ("eng") -> raw language tag differs, so native policy IS recomputed (#4).
        var differentTagFacts = sameExact with { JellyfinAudioIndex = 3, JellyfinAudioMayBeAppsTrack = true };
        var recomputedDecision = Decide(tracks, profile, differentTagFacts);
        Assert.Equal(2, recomputedDecision.AudioIndex);
        Assert.False(recomputedDecision.SubtitlesLeftToVideo);
        Assert.Equal(4, recomputedDecision.SubtitleIndex);
    }
}
