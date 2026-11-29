using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Xunit;
using static Babelfin.Engine.Tests.Selection.Fx;

namespace Babelfin.Engine.Tests.Selection;

/// <summary>
/// Jellyfin's own remembered audio and "the video's default" subtitles. When the person's Jellyfin setting to remember audio selections
/// is on and the server prefers tracks the app can play, Jellyfin's audio index may be the track an app played rather than Babelfin's
/// choice. A track there of the same language and kind as that choice, labelled alike, is then the audio already in use, so the subtitles
/// stay the video's instead of Babelfin recalculating Jellyfin's policy and dropping a subtitle Jellyfin remembered. Without that fact
/// nothing changes.
/// </summary>
public class JellyfinRememberedAudioTests
{
    // English AAC stereo (the track an app plays without converting), English TrueHD 7.1 flagged default (the choice without the app's
    // limits, on channels), an English commentary, Japanese, and the English subtitle Jellyfin remembered for the person.
    private static readonly Track[] Tracks =
    {
        Audio(1, "eng", codec: "aac", channels: 2), Audio(2, "eng", isDefault: true, codec: "truehd", channels: 8),
        Audio(3, "eng", "Commentary", codec: "aac", channels: 2), Audio(4, "jpn", codec: "aac", channels: 2), Sub(5, "eng", codec: "subrip"),
    };

    // English is understood, so the subtitles are the video's default.
    private static readonly ResolvedProfile English = Starter("en").Chain(Lang("en")) with { WhenAudioUnderstood = SubtitleWant.VideoDefault };

    private static readonly DeviceCapabilities PlaysTheAac = new(CanDirectPlayAudio: t => t.Index == 1);

    private static readonly DeviceCapabilities?[] Devices = { null, DeviceCapabilities.NotKnown, PlaysTheAac };

    [Fact]
    public void WithoutTheFact_TheDecisionIsTheOneBefore()
    {
        foreach (var jellyfin in new int?[] { 1, 2, 3, 4, 5, 99, null })
        foreach (var device in Devices)
        {
            var without = Decide(Tracks, English, Facts(jellyfin, mayBeAppsTrack: false), device);

            Assert.Equal(ReferenceEquals(device, PlaysTheAac) ? 1 : 2, without.AudioIndex);
            Assert.False(without.SubtitlesWanted);
            var line = Assert.Single(without.Trace, l => l.Code == TraceCodes.SubsVideoDefault);
            if (jellyfin == 2)
            {
                // Only Jellyfin's index on the choice without the app's limits is the audio already in use: the subtitles stay the video's.
                Assert.True(without.SubtitlesLeftToVideo);
                Assert.Equal(5, without.SubtitleIndex);
                Assert.False(line.Args!.ContainsKey("recomputed"));
            }
            else
            {
                // Any other index, the app's own track included: Jellyfin's policy is recalculated for that choice, and its "Default"
                // mode finds no default, external or forced subtitle.
                Assert.False(without.SubtitlesLeftToVideo);
                Assert.Null(without.SubtitleIndex);
                Assert.Equal("true", line.Args!["recomputed"]);
            }
        }

        // Jellyfin plays the app's track: its policy is recalculated for Babelfin's choice, which drops the subtitle it remembered.
        var d = Decide(Tracks, English, Facts(1, mayBeAppsTrack: false));
        Assert.Equal(2, d.AudioIndex);
        Assert.False(d.SubtitlesLeftToVideo);
        Assert.Null(d.SubtitleIndex);
        Assert.Equal("true", Assert.Single(d.Trace, l => l.Code == TraceCodes.SubsVideoDefault).Args!["recomputed"]);
    }

    [Fact]
    public void WithTheFact_AJellyfinTrackOfTheSameLanguageAndKindLeavesTheSubtitlesToTheVideo()
    {
        foreach (var device in Devices)
        {
            var d = Decide(Tracks, English, Facts(1, mayBeAppsTrack: true), device);

            Assert.Equal(ReferenceEquals(device, PlaysTheAac) ? 1 : 2, d.AudioIndex);
            Assert.True(d.SubtitlesLeftToVideo);
            Assert.Equal(5, d.SubtitleIndex);
            Assert.False(d.SubtitlesWanted);
            var line = Assert.Single(d.Trace, l => l.Code == TraceCodes.SubsVideoDefault);
            Assert.Equal(5, line.TrackIndex);
            Assert.False(line.Args!.ContainsKey("recomputed"));
            Assert.EndsWith("Subtitles: English full (#5): the video's default.", d.Explain(), StringComparison.Ordinal);
        }

        // Jellyfin's index on Babelfin's own choice leaves them to the video with or without the fact.
        Same(Decide(Tracks, English, Facts(2, mayBeAppsTrack: false)), Decide(Tracks, English, Facts(2, mayBeAppsTrack: true)));
    }

    [Theory]
    [InlineData(4)] // another language
    [InlineData(3)] // a commentary track
    [InlineData(5)] // a subtitle track
    [InlineData(99)] // no track
    [InlineData(null)] // no index
    public void WithTheFact_AnotherLanguageACommentaryOrNoAudioTrackIsRecalculatedAsBefore(int? jellyfin)
    {
        foreach (var device in Devices)
        {
            var withFact = Decide(Tracks, English, Facts(jellyfin, mayBeAppsTrack: true), device);
            var without = Decide(Tracks, English, Facts(jellyfin, mayBeAppsTrack: false), device);

            Same(without, withFact);
            Assert.False(withFact.SubtitlesLeftToVideo);
            Assert.Equal("true", Assert.Single(withFact.Trace, l => l.Code == TraceCodes.SubsVideoDefault).Args!["recomputed"]);
        }
    }

    [Fact]
    public void WithTheFact_AJellyfinTrackLabelledOtherwiseIsRecalculatedAsBefore()
    {
        // Jellyfin's policy reads the audio's language label as written. For the unlabelled AAC track (assumed English here), or one
        // labelled "en", Smart mode gave full English subtitles; for the English TrueHD choice it gives forced ones only, none here.
        var assumed = English with { UnlabelledAudio = UnlabelledAudioRule.SpecificLanguage, UnlabelledAudioLanguage = "en" };
        var layouts = new (ResolvedProfile Profile, Track Jellyfin)[]
        {
            (assumed, Audio(1, null, codec: "aac", channels: 2)),
            (English, Audio(1, "en", codec: "aac", channels: 2)),
        };
        var smart = Facts(1, mayBeAppsTrack: true) with { JellyfinSubtitleMode = "Smart" };
        foreach (var (profile, jellyfin) in layouts)
        foreach (var device in Devices)
        {
            var tracks = new[] { jellyfin, Audio(2, "eng", isDefault: true, codec: "truehd", channels: 8), Sub(5, "eng", codec: "subrip") };
            var withFact = Decide(tracks, profile, smart, device);
            var without = Decide(tracks, profile, smart with { JellyfinAudioMayBeAppsTrack = false }, device);

            Same(without, withFact);
            Assert.False(withFact.SubtitlesLeftToVideo);
            Assert.Null(withFact.SubtitleIndex);
            Assert.Equal("true", Assert.Single(withFact.Trace, l => l.Code == TraceCodes.SubsVideoDefault).Args!["recomputed"]);
        }
    }

    private static ItemFacts Facts(int? jellyfinAudio, bool mayBeAppsTrack) => ItemFacts.None with
    {
        JellyfinAudioIndex = jellyfinAudio,
        JellyfinSubtitleIndex = 5,
        JellyfinSubtitleMode = "Default",
        JellyfinSubtitleLanguage = "eng",
        JellyfinAudioMayBeAppsTrack = mayBeAppsTrack,
    };

    private static void Same(Decision expected, Decision actual)
    {
        Assert.Equal(expected.AudioIndex, actual.AudioIndex);
        Assert.Equal(expected.SubtitleIndex, actual.SubtitleIndex);
        Assert.Equal(expected.SubtitlesWanted, actual.SubtitlesWanted);
        Assert.Equal(expected.AudioUnderstood, actual.AudioUnderstood);
        Assert.Equal(expected.AudioLeftToVideo, actual.AudioLeftToVideo);
        Assert.Equal(expected.SubtitlesLeftToVideo, actual.SubtitlesLeftToVideo);
        Assert.Equal(expected.Trace.Select(Line), actual.Trace.Select(Line));
        Assert.Equal(expected.Explain(), actual.Explain());
    }

    private static string Line(TraceLine line) =>
        line.Code + "|" + (line.TrackIndex?.ToString(CultureInfo.InvariantCulture) ?? "-") + "|" + line.Text + "|"
        + string.Join(";", (line.Args ?? new Dictionary<string, string>()).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value));
}
