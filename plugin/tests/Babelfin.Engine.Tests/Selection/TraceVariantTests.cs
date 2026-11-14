using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Xunit;
using static Babelfin.Engine.Tests.Selection.Fx;

namespace Babelfin.Engine.Tests.Selection;

/// <summary>One fixture that produces one trace sentence variant.</summary>
/// <param name="Name">A stable name, used by the parity snapshot.</param>
/// <param name="Tracks">The tracks.</param>
/// <param name="Profile">The resolved profile.</param>
/// <param name="Item">The item facts.</param>
/// <param name="Manual">A remembered manual change, or null.</param>
/// <param name="Code">The trace code under test.</param>
/// <param name="Text">The exact sentence one line with <paramref name="Code"/> must carry.</param>
/// <param name="Explanation">The exact <see cref="Decision.Explain"/> result.</param>
/// <param name="Device">The app's capabilities, or null when no app is known.</param>
public sealed record TraceVariant(string Name, Track[] Tracks, ResolvedProfile Profile, ItemFacts Item, ManualOverride? Manual, string Code, string Text, string Explanation, DeviceCapabilities? Device = null);

/// <summary>
/// Characterisation of every trace sentence variant and every branch of the helpers that build trace text, so a later move of the
/// English text out of the selector can be shown to change nothing. Each fixture pins one literal sentence and the literal explanation.
/// </summary>
public class TraceVariantTests
{
    private const string Unknown = "Elvish9";

    /// <summary>Gets the variant fixtures, in a stable order.</summary>
    /// <returns>Every fixture.</returns>
    public static IReadOnlyList<TraceVariant> Corpus() => new[]
    {
        // ---------- profile.language.unknown: the "in X" form (ResolveList, audio steps) and the "(X)" form (ResolveItem) ----------
        V("v/unknown-in-my-languages", new[] { Audio(1, "eng") }, Base() with { Understood = new[] { "en", Unknown } },
            TraceCodes.ProfileLanguageUnknown, "\"Elvish9\" in My languages isn't a language Babelfin recognises, so it was ignored.", EnglishOff),
        V("v/unknown-in-languages-for-subtitles", new[] { Audio(1, "eng") }, Base() with { Reads = new[] { "en", Unknown } },
            TraceCodes.ProfileLanguageUnknown, "\"Elvish9\" in Languages for subtitles isn't a language Babelfin recognises, so it was ignored.", EnglishOff),
        V("v/unknown-in-subtitle-languages", new[] { Audio(1, "eng") }, Base() with { SubtitleLanguages = new[] { Unknown } },
            TraceCodes.ProfileLanguageUnknown, "\"Elvish9\" in your subtitle languages isn't a language Babelfin recognises, so it was ignored.", EnglishOff),
        V("v/unknown-in-burned-in", new[] { Audio(1, "eng"), Sub(2, "eng") }, Base() with { WhenAudioUnderstood = SubtitleWant.Full },
            TraceCodes.ProfileLanguageUnknown, "\"Elvish9\" in the burned-in languages isn't a language Babelfin recognises, so it was ignored.",
            "Audio: English (#1): your everyday settings, step 1. Subtitles: English full (#2): your setting for audio in My languages.",
            item: Item(burned: new[] { Unknown })),
        V("v/unknown-library-usual", new[] { Audio(1, "eng") }, Base(),
            TraceCodes.ProfileLanguageUnknown, "\"Elvish9\" (this library's usual original language) isn't a language Babelfin recognises, so it was ignored.", EnglishOff,
            item: Item(null, Unknown)),
        V("v/unknown-title-original", new[] { Audio(1, "eng") }, Base(),
            TraceCodes.ProfileLanguageUnknown, "\"Elvish9\" (the title's original language) isn't a language Babelfin recognises, so it was ignored.", EnglishOff,
            item: Item(Unknown)),
        V("v/unknown-unlabelled-audio-language", new[] { Audio(1, null) }, Base() with { UnlabelledAudio = UnlabelledAudioRule.SpecificLanguage, UnlabelledAudioLanguage = Unknown },
            TraceCodes.ProfileLanguageUnknown, "\"Elvish9\" (the server's language for audio tracks with no language) isn't a language Babelfin recognises, so it was ignored.", UnknownOff),
        V("v/unknown-in-audio-steps", new[] { Audio(1, "eng") }, Base().Chain(Lang(Unknown), Step(AudioStepKind.FirstTrack)),
            TraceCodes.ProfileLanguageUnknown, "\"Elvish9\" in your audio steps isn't a language Babelfin recognises, so it was ignored.", EnglishOffStep2),

        // ---------- audio.original.known ----------
        V("v/original-from-metadata", new[] { Audio(1, "eng") }, Base(),
            TraceCodes.OriginalKnown, "The original language is Japanese (from metadata).", EnglishOff, item: Item("ja")),
        V("v/original-from-flag", new[] { Audio(1, "eng"), Audio(2, "jpn", isOriginal: true) }, Base(),
            TraceCodes.OriginalKnown, "The original language is Japanese (from the track flagged original, #2).", EnglishOff),

        // ---------- audio.unlabelled.assumed: one per rule ----------
        V("v/assumed-original-rule", new[] { Audio(1, null) }, Base() with { UnlabelledAudio = UnlabelledAudioRule.OriginalLanguage },
            TraceCodes.AudioUnlabelledAssumed, "Audio #1 has no language; assumed Japanese (the server's setting for audio tracks with no language: the original language).", AssumedOff,
            item: Item("ja")),
        V("v/assumed-library-rule", new[] { Audio(1, null) }, Base() with { UnlabelledAudio = UnlabelledAudioRule.LibraryUsualOriginalLanguage },
            TraceCodes.AudioUnlabelledAssumed, "Audio #1 has no language; assumed Japanese (the server's setting for audio tracks with no language: this library's usual original language).", AssumedOff,
            item: Item(null, "ja")),
        V("v/assumed-specific-rule", new[] { Audio(1, null) }, Base() with { UnlabelledAudio = UnlabelledAudioRule.SpecificLanguage, UnlabelledAudioLanguage = "ja" },
            TraceCodes.AudioUnlabelledAssumed, "Audio #1 has no language; assumed Japanese (the server's setting for audio tracks with no language).", AssumedOff),
        V("v/assumed-only-track-rule", new[] { Audio(1, null) }, Base(),
            TraceCodes.AudioUnlabelledAssumed, "Audio #1 has no language; assumed Japanese (it's the only audio track, so it's taken as the original language).", AssumedOff,
            item: Item("ja")),

        // ---------- audio.unlabelled.unknown: one per reason ----------
        V("v/unknown-original-rule-no-original", new[] { Audio(1, null) }, Base() with { UnlabelledAudio = UnlabelledAudioRule.OriginalLanguage },
            TraceCodes.AudioUnlabelledUnknown, "Audio #1 has no language and stays unknown (the original language is unknown).", UnknownOff),
        V("v/unknown-library-rule-no-usual", new[] { Audio(1, null) }, Base() with { UnlabelledAudio = UnlabelledAudioRule.LibraryUsualOriginalLanguage },
            TraceCodes.AudioUnlabelledUnknown, "Audio #1 has no language and stays unknown (this library has no usual original language).", UnknownOff),
        V("v/unknown-specific-rule-no-language", new[] { Audio(1, null) }, Base() with { UnlabelledAudio = UnlabelledAudioRule.SpecificLanguage },
            TraceCodes.AudioUnlabelledUnknown, "Audio #1 has no language and stays unknown (no language is set for audio tracks with no language).", UnknownOff),
        V("v/unknown-not-only-track", new[] { Audio(1, null), Audio(2, "eng") }, Base(),
            TraceCodes.AudioUnlabelledUnknown, "Audio #1 has no language and stays unknown (it isn't the only audio track).", UnknownOff, item: Item("ja")),
        V("v/unknown-only-track-no-original", new[] { Audio(1, null) }, Base(),
            TraceCodes.AudioUnlabelledUnknown, "Audio #1 has no language and stays unknown (the original language is unknown).", UnknownOff),
        V("v/unknown-rule-unknown", new[] { Audio(1, null) }, Base() with { UnlabelledAudio = UnlabelledAudioRule.Unknown },
            TraceCodes.AudioUnlabelledUnknown, "Audio #1 has no language and stays unknown (the server's setting leaves audio tracks with no language unknown).", UnknownOff),

        // ---------- audio.none and audio.unknown ----------
        V("v/no-audio-outside", Array.Empty<Track>(), Base(),
            TraceCodes.AudioUnknown, "With no audio, it counts as outside My languages (your setting for unknown audio).", "Audio: none in this file. Subtitles: off (your settings)."),
        V("v/no-audio-counts-in", Array.Empty<Track>(), Base() with { UnknownAudioCountsAsUnderstood = true },
            TraceCodes.AudioUnknown, "With no audio, it counts as in My languages (your setting for unknown audio).", "Audio: none in this file. Subtitles: off (your settings)."),
        V("v/unknown-audio-counts-in-subs-off", new[] { Audio(1, null) }, Base() with { UnlabelledAudio = UnlabelledAudioRule.Unknown, UnknownAudioCountsAsUnderstood = true },
            TraceCodes.SubsOff, "Subtitles are off in your settings.", UnknownOff),
        V("v/unknown-audio-counts-in-partial", new[] { Audio(1, null), Sub(2, "eng", "Signs & Songs") },
            Base() with { UnlabelledAudio = UnlabelledAudioRule.Unknown, UnknownAudioCountsAsUnderstood = true, WhenAudioUnderstood = SubtitleWant.PartialOnly },
            TraceCodes.AudioUnknown, "The language of audio #1 is unknown, so it counts as in My languages (your setting).",
            "Audio: unknown language (#1): your everyday settings, step 1. Subtitles: English partial (#2): signs and songs only, from your settings."),
        V("v/partial-understood", new[] { Audio(1, "eng"), Sub(2, "eng", "Signs & Songs") }, Base() with { WhenAudioUnderstood = SubtitleWant.PartialOnly },
            TraceCodes.SubsWant, "Subtitles wanted: partial (your setting when the audio is in My languages).",
            "Audio: English (#1): your everyday settings, step 1. Subtitles: English partial (#2): signs and songs only, because English is in My languages."),
        V("v/partial-outside", new[] { Audio(1, "jpn"), Sub(2, "eng", "Signs & Songs") }, Base() with { WhenAudioNotUnderstood = SubtitleWant.PartialOnly },
            TraceCodes.SubsWant, "Subtitles wanted: partial (your setting when the audio is outside My languages).",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English partial (#2): signs and songs only, from your settings."),

        // ---------- audio.manual, audio.manual.nomatch ----------
        V("v/audio-manual", new[] { Audio(1, "eng"), Audio(2, "jpn") }, Base(),
            TraceCodes.AudioManual, "Audio #2 (Japanese) matches your earlier track change (score 6).", "Audio: Japanese (#2): remembered from your track change. Subtitles: off (your settings).",
            manual: new ManualOverride(TrackDescriptor.From(Classify(Audio(2, "jpn"))), false, null)),
        V("v/audio-manual-nomatch", new[] { Audio(1, "eng") }, Base(),
            TraceCodes.AudioManualNoMatch, "Your earlier audio change matches no track in this file, so your audio steps decide.", EnglishOff,
            manual: new ManualOverride(TrackDescriptor.From(Classify(Audio(9, "deu"))), false, null)),

        // ---------- audio.videodefault ----------
        V("v/audio-video-default", new[] { Audio(1, "eng"), Audio(2, "jpn", isDefault: true) }, Base().Chain(Step(AudioStepKind.VideoDefault)),
            TraceCodes.AudioVideoDefault, "The audio is left to the video: audio #2 (Japanese).", "Audio: Japanese (#2): the video's default. Subtitles: off (your settings)."),
        V("v/audio-video-default-filtered", new[] { Audio(1, "eng", "Commentary", isDefault: true), Audio(2, "eng") }, Base().Chain(Step(AudioStepKind.VideoDefault)),
            TraceCodes.AudioVideoDefault, "The video default was skipped by your audio preferences; audio #2 (English) in the same language plays instead.",
            "Audio: English (#2): another track in the same language replaces the skipped video default. Subtitles: off (English is in My languages)."),
        V("v/audio-video-default-metadata-missing", new[] { Audio(1, "jpn") }, Base().Chain(Step(AudioStepKind.OriginalLanguage), Step(AudioStepKind.VideoDefault)),
            TraceCodes.AudioVideoDefault, "The audio is left to the video: audio #1 (Japanese).",
            "Audio: Japanese (original language missing from metadata) (#1): the video's default. Subtitles: off (your settings)."),

        // ---------- audio.step.matched: one per step description ----------
        V("v/step-original", new[] { Audio(1, "eng"), Audio(2, "jpn") }, Base().Chain(Step(AudioStepKind.OriginalLanguage)),
            TraceCodes.AudioStepMatched, "Step 1 (the original language, Japanese) of your everyday settings matched audio #2 (Japanese).", JapaneseTwoOff, item: Item("ja")),
        V("v/step-library-usual", new[] { Audio(1, "eng"), Audio(2, "jpn") }, Base().Chain(Step(AudioStepKind.LibraryUsualOriginalLanguage)),
            TraceCodes.AudioStepMatched, "Step 1 (this library's usual original language, Japanese) of your everyday settings matched audio #2 (Japanese).", JapaneseTwoOff,
            item: Item(null, "ja")),
        V("v/step-language-titled", new[] { Audio(1, "jpn", "Surround"), Audio(2, "jpn", "Stereo mix") }, Base().Chain(Lang("ja", "Stereo")),
            TraceCodes.AudioStepMatched, "Step 1 (Japanese titled \"Stereo\") of your everyday settings matched audio #2 (Japanese).", JapaneseTwoOff),
        V("v/step-my-languages-with-sources", new[] { Audio(1, "eng") },
            Base().Chain(Step(AudioStepKind.MyLanguages)) with
            {
                FieldSources = new Dictionary<string, string> { ["AudioChain"] = "your Anime library rule", ["WhenAudioUnderstood"] = "the admin's everyday default" },
            },
            TraceCodes.AudioStepMatched, "Step 1 (your languages, English) of your Anime library rule matched audio #1 (English).",
            "Audio: English (#1): your Anime library rule, step 1. Subtitles: off (English is in My languages)."),
        V("v/step-file-default", new[] { Audio(1, "eng"), Audio(2, "eng", isDefault: true) }, Base().Chain(Step(AudioStepKind.FileDefault)),
            TraceCodes.AudioStepMatched, "Step 1 (the file's default track) of your everyday settings matched audio #2 (English).",
            "Audio: English (#2): your everyday settings, step 1. Subtitles: off (English is in My languages)."),

        // ---------- audio.step.skipped: one per reason ----------
        V("v/skip-no-language-set", new[] { Audio(1, "eng") }, Base().Chain(new AudioStep(AudioStepKind.Language), Step(AudioStepKind.FirstTrack)),
            TraceCodes.AudioStepSkipped, "Step 1 (a language) was skipped: no language is set for this step.", EnglishOffStep2),
        V("v/skip-original-unknown", new[] { Audio(1, "eng") }, Base().Chain(Step(AudioStepKind.OriginalLanguage), Step(AudioStepKind.FirstTrack)),
            TraceCodes.AudioStepSkipped, "Step 1 (the original language) was skipped: the original language is unknown.", EnglishOffStep2),
        V("v/skip-no-library-usual", new[] { Audio(1, "eng") }, Base().Chain(Step(AudioStepKind.LibraryUsualOriginalLanguage), Step(AudioStepKind.FirstTrack)),
            TraceCodes.AudioStepSkipped, "Step 1 (this library's usual original language) was skipped: this library has no usual original language.", EnglishOffStep2),
        V("v/skip-my-languages-empty", new[] { Audio(1, "eng") },
            Base().Chain(Step(AudioStepKind.MyLanguages), Step(AudioStepKind.FirstTrack)) with { Understood = Array.Empty<string>() },
            TraceCodes.AudioStepSkipped, "Step 1 (your languages) was skipped: My languages is empty.",
            "Audio: English (#1): your everyday settings, step 2. Subtitles: off (your settings)."),
        V("v/skip-my-languages-several", new[] { Audio(1, "jpn") },
            Base().Chain(Step(AudioStepKind.MyLanguages), Step(AudioStepKind.FirstTrack)) with { Understood = new[] { "en", "de", "fr", "it" } },
            TraceCodes.AudioStepSkipped, "Step 1 (your languages) was skipped: no English audio track; no German audio track; no French audio track.",
            "Audio: Japanese (#1): your everyday settings, step 2. Subtitles: off (your settings)."),
        V("v/skip-titled", new[] { Audio(1, "eng") }, Base().Chain(Lang("en", "Director"), Step(AudioStepKind.FirstTrack)),
            TraceCodes.AudioStepSkipped, "Step 1 (English titled \"Director\") was skipped: no English audio track with \"Director\" in its title.", EnglishOffStep2),
        V("v/skip-only-commentary-in-language", new[] { Audio(1, "eng"), Audio(2, "jpn", "Commentary") }, Base().Chain(Lang("ja"), Step(AudioStepKind.FirstTrack)),
            TraceCodes.AudioStepSkipped, "Step 1 (Japanese) was skipped: the only Japanese audio is commentary or audio description.", EnglishOffStep2),
        V("v/skip-no-default-flag", new[] { Audio(1, "eng") }, Base().Chain(Step(AudioStepKind.FileDefault), Step(AudioStepKind.FirstTrack)),
            TraceCodes.AudioStepSkipped, "Step 1 (the file's default track) was skipped: no audio track is flagged default.", EnglishOffStep2),
        V("v/skip-default-avoided", new[] { Audio(1, "eng", "Commentary", isDefault: true), Audio(2, "eng") },
            Base().Chain(Step(AudioStepKind.FileDefault), Step(AudioStepKind.FirstTrack)),
            TraceCodes.AudioStepSkipped, "Step 1 (the file's default track) was skipped: the default track is commentary or audio description.",
            "Audio: English (#2): your everyday settings, step 2. Subtitles: off (English is in My languages)."),

        // ---------- audio.fallback (with the last two skip reasons) ----------
        V("v/fallback-only-avoided", new[] { Audio(1, "eng", "Commentary") }, Base(),
            TraceCodes.AudioFallback, "Only commentary or audio-description tracks exist, so audio #1 (English) was used.", EnglishFallbackOff),
        V("v/fallback-tie-breaks", new[] { Audio(1, "eng") }, Base().Chain(Lang("ja")),
            TraceCodes.AudioFallback, "No audio step matched, so audio #1 (English) was chosen by the tie-breaks.", EnglishFallbackOff),

        // ---------- subs.matched reasons and the four skip codes ----------
        V("v/matched-outside", new[] { Audio(1, "jpn"), Sub(2, "eng") }, FullOutside(),
            TraceCodes.SubsMatched, "Subtitle #2 (English full) is the best match in English.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#2): Japanese is outside My languages."),
        V("v/skipped-partial", new[] { Audio(1, "jpn"), Sub(2, "eng", "Signs & Songs"), Sub(3, "eng") }, FullOutside(),
            TraceCodes.SubsSkippedPartial, "Subtitle #2 (Signs & Songs) was skipped: it's partial.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#3): the Signs & Songs track (#2) was skipped because it's partial."),
        V("v/skipped-partial-long-title", new[] { Audio(1, "jpn"), Sub(2, "eng", "Signs and Songs, extended edition version"), Sub(3, "eng") }, FullOutside(),
            TraceCodes.SubsSkippedPartial, "Subtitle #2 (Signs and Songs, extended edition versi…) was skipped: it's partial.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#3): the Signs and Songs, extended edition versi… track (#2) was skipped because it's partial."),
        V("v/skipped-image-forced", new[] { Audio(1, "eng"), Sub(2, "eng", isForced: true, format: SubtitleFormat.Image), Sub(3, "eng", "Signs & Songs") },
            Base() with { WhenAudioUnderstood = SubtitleWant.PartialOnly, Format = FormatPreference.TextOnly },
            TraceCodes.SubsSkippedImage, "Subtitle #2 (forced) was skipped: it's an image track and you chose text only.",
            "Audio: English (#1): your everyday settings, step 1. Subtitles: English partial (#3): signs and songs only, because English is in My languages."),
        V("v/skipped-full-and-sdh", new[] { Audio(1, "eng"), Sub(2, "eng"), Sub(3, "eng", hi: true), Sub(4, "eng", "Signs & Songs") },
            Base() with { WhenAudioUnderstood = SubtitleWant.PartialOnly },
            TraceCodes.SubsSkippedFull, "Subtitle #3 (SDH) was skipped: only partial subtitles are wanted.",
            "Audio: English (#1): your everyday settings, step 1. Subtitles: English partial (#4): signs and songs only, because English is in My languages."),
        V("v/skipped-partial-no-title", new[] { Audio(1, "jpn"), Sub(2, "eng") with { Comment = "Signs" }, Sub(3, "eng") }, FullOutside(),
            TraceCodes.SubsSkippedPartial, "Subtitle #2 (partial) was skipped: it's partial.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#3): the partial track (#2) was skipped because it's partial."),
        V("v/skipped-sdh", new[] { Audio(1, "jpn"), Sub(2, "eng", hi: true), Sub(3, "eng") }, FullOutside() with { Sdh = Preference.Avoid },
            TraceCodes.SubsSkippedSdh, "Subtitle #2 (SDH) was skipped: it's SDH, which you avoid, and a full track exists.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#3): Japanese is outside My languages."),
        V("v/matched-next-language", new[] { Audio(1, "jpn"), Sub(2, "eng") }, FullOutside() with { SubtitleLanguages = new[] { "de", "en" } },
            TraceCodes.SubsSkippedLanguage, "No usable German subtitles.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#2): nothing usable in German, so your next language."),
        V("v/matched-forced-unknown-coverage", new[] { Audio(1, "jpn"), Sub(2, "eng", isForced: true) }, FullOutside(),
            TraceCodes.SubsMatched, "Subtitle #2 (English forced) is the best match in English.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English forced (#2): a forced track in the requested language; its metadata does not identify dialogue coverage."),
        V("v/always-show-subtitles", new[] { Audio(1, "eng"), Sub(2, "eng") }, Base() with { PrefersSdh = true },
            TraceCodes.SubsWant, "Subtitles wanted: full (Always show subtitles is on).",
            "Audio: English (#1): your everyday settings, step 1. Subtitles: English full (#2): Always show subtitles is on."),
        V("v/understood-full-setting", new[] { Audio(1, "eng"), Sub(2, "eng") },
            Base() with { WhenAudioUnderstood = SubtitleWant.Full, WhenAudioNotUnderstood = SubtitleWant.Full, SubtitleLanguages = new[] { "en" } },
            TraceCodes.SubsWant, "Subtitles wanted: full (your setting when the audio is in My languages).",
            "Audio: English (#1): your everyday settings, step 1. Subtitles: English full (#2): your setting for audio in My languages."),
        V("v/matched-unknown-audio", new[] { Audio(1, null), Sub(2, "eng") }, FullOutside() with { UnlabelledAudio = UnlabelledAudioRule.Unknown },
            TraceCodes.AudioUnknown, "The language of audio #1 is unknown, so it counts as outside My languages (your setting).",
            "Audio: unknown language (#1): your everyday settings, step 1. Subtitles: English full (#2): the audio language is unknown."),

        // ---------- burned in, manual, video default ----------
        V("v/burned-in", new[] { Audio(1, "jpn"), Sub(2, "eng") }, FullOutside(),
            TraceCodes.SubsBurnedIn, "English subtitles are burned into the picture, so no subtitle track is picked.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: none (English is burned in).", item: Item(burned: new[] { "en" })),
        V("v/manual-off", new[] { Audio(1, "jpn"), Sub(2, "eng") }, FullOutside(),
            TraceCodes.SubsManualOff, "You turned subtitles off by hand earlier, so they stay off.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: off (you turned them off).", manual: new ManualOverride(null, true, null)),
        V("v/manual-subtitle-unlabelled", new[] { Audio(1, "jpn"), Sub(2, null), Sub(3, "eng") }, FullOutside(),
            TraceCodes.SubsManual, "Subtitle #2 (full, no language tag) matches your earlier track change (score 6).",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: full, no language tag (#2): remembered from your track change.",
            manual: new ManualOverride(null, false, TrackDescriptor.From(Classify(Sub(9, null))))),
        V("v/manual-subtitle-nomatch", new[] { Audio(1, "jpn"), Sub(2, "eng") }, FullOutside(),
            TraceCodes.SubsManualNoMatch, "Your earlier subtitle change matches no track in this file, so your subtitle settings decide.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#2): Japanese is outside My languages.",
            manual: new ManualOverride(null, false, TrackDescriptor.From(Classify(Sub(9, "deu"))))),
        V("v/recomputed-shown", PolicyTracks(), JapaneseAndVideoSubs(),
            TraceCodes.SubsVideoDefault, "Jellyfin's subtitle policy was recalculated for the chosen audio.",
            "Audio: Japanese (#2): your everyday settings, step 1. Subtitles: English full (#4): Jellyfin's policy for the chosen audio.", item: PolicyFacts("Always")),
        V("v/recomputed-none", PolicyTracks(), JapaneseAndVideoSubs(),
            TraceCodes.SubsVideoDefault, "Jellyfin's subtitle policy was recalculated for the chosen audio.",
            "Audio: Japanese (#2): your everyday settings, step 1. Subtitles: off (Jellyfin's policy for the chosen audio).", item: PolicyFacts("None")),
        V("v/left-to-video", new[] { Audio(1, "jpn"), Sub(2, "eng") }, VideoSubs(),
            TraceCodes.SubsVideoDefault, "The subtitles are left to the video.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: the video's default."),
        V("v/left-to-video-shown", new[] { Audio(1, "jpn"), Sub(2, null) }, VideoSubs(),
            TraceCodes.SubsVideoDefault, "The subtitles are left to the video: subtitle #2 (full, no language tag).",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: full, no language tag (#2): the video's default.",
            item: ItemFacts.None with { JellyfinSubtitleIndex = 2 }),

        // ---------- unlabelled subtitles, nothing found, fallbacks ----------
        V("v/unlabelled-left-one", new[] { Audio(1, "jpn"), Sub(2, null) }, FullOutside(),
            TraceCodes.SubsUnlabelledLeftToVideo, "No labelled subtitle track matched, but 1 subtitle track has no language, so Jellyfin decides the subtitles.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: the video's default (nothing labelled in English; some tracks have no language)."),
        V("v/unlabelled-left-two-shown", new[] { Audio(1, "jpn"), Sub(2, null), Sub(3, null) }, FullOutside(),
            TraceCodes.SubsUnlabelledLeftToVideo,
            "No labelled subtitle track matched, but 2 subtitle tracks have no language, so Jellyfin decides the subtitles: subtitle #3 (full, no language tag).",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: full, no language tag (#3): the video's default (nothing labelled in English; some tracks have no language).",
            item: ItemFacts.None with { JellyfinSubtitleIndex = 3 }),
        V("v/unlabelled-left-no-languages", new[] { Audio(1, "jpn"), Sub(2, null) }, FullOutside() with { Reads = Array.Empty<string>() },
            TraceCodes.SubsUnlabelledIgnored, "Subtitle #2 has no language, so it was ignored.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: the video's default (no labelled track matched; some tracks have no language)."),
        V("v/nothing-no-languages", new[] { Audio(1, "jpn") }, FullOutside() with { Reads = Array.Empty<string>() },
            TraceCodes.SubsNothing, "No subtitle languages are set.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: none (no subtitle languages set)."),
        V("v/nothing-and-others", new[] { Audio(1, "jpn") }, FullOutside() with { SubtitleLanguages = new[] { "de", "fr", "it", "es" } },
            TraceCodes.SubsNothing, "No full subtitles in German, French, Italian and others.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: none found in German, French, Italian and others."),
        V("v/fallback-partial-in-reads", new[] { Audio(1, "jpn"), Sub(2, "eng", "Signs & Songs") },
            FullOutside() with { SubtitleLanguages = new[] { "de" }, IfNothingMatches = WhenNothingMatches.PartialInMyLanguage },
            TraceCodes.SubsFallback, "Nothing in German, so subtitle #2 (English partial) is shown: partial subtitles in Languages for subtitles.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English partial (#2): nothing in German, so a fallback."),
        V("v/fallback-full-in-backup", new[] { Audio(1, "jpn"), Sub(2, "eng") },
            FullOutside() with { SubtitleLanguages = new[] { "de" }, IfNothingMatches = WhenNothingMatches.FullInAnyBackupLanguage },
            TraceCodes.SubsFallback, "Nothing in German, so subtitle #2 (English full) is shown: full subtitles in a backup language.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#2): nothing in German, so a fallback."),
        V("v/fallback-unlabelled-forced", new[] { Audio(1, "eng"), Sub(2, null, isForced: true) }, Base() with { WhenAudioUnderstood = SubtitleWant.PartialOnly },
            TraceCodes.SubsFallback, "Nothing in English, so subtitle #2 (forced, no language tag) is shown: a forced track with no language tag.",
            "Audio: English (#1): your everyday settings, step 1. Subtitles: forced, no language tag (#2): nothing in English, so a fallback."),

        // ---------- the app's limits, and the view that checks the app when playback starts ----------
        V("v/device-audio-chosen", new[] { Audio(1, "eng", codec: "aac", channels: 2), Audio(2, "eng", isDefault: true, codec: "truehd", channels: 8) },
            Base().Chain(Lang("en")),
            TraceCodes.AudioTieBreakDevice, "Audio #1 (English) was chosen over #2 because this app can play it without converting.",
            "Audio: English (#1): your everyday settings, step 1; this app can play it without converting. Subtitles: off (English is in My languages).",
            device: new DeviceCapabilities(CanDirectPlayAudio: t => t.Index == 1)),
        V("v/device-audio-unchecked", new[] { Audio(1, "eng", codec: "aac", channels: 2), Audio(2, "eng", isDefault: true, codec: "truehd", channels: 8) },
            Base().Chain(Lang("en")),
            TraceCodes.AudioTieBreakDeviceUnchecked,
            "Audio #2 and #1 match your preferences equally; which of them this app can play without converting is checked when playback starts.",
            "Audio: English (#2): your everyday settings, step 1; checked against the app when playback starts. Subtitles: off (English is in My languages).",
            device: DeviceCapabilities.NotKnown),
        V("v/device-subtitle-chosen",
            new[] { Audio(1, "jpn"), Sub(2, "eng", format: SubtitleFormat.Image, codec: "pgssub"), Sub(3, "eng", format: SubtitleFormat.Text, codec: "subrip") },
            FullOutside() with { Format = FormatPreference.Neutral },
            TraceCodes.SubsDevice, "Subtitle #3 (English full) was chosen over #2 because this app can show it without burning it into the picture.",
            "Audio: Japanese (#1): your everyday settings, step 1. Subtitles: English full (#3): Japanese is outside My languages; this app can show it without burning it in.",
            device: new DeviceCapabilities(CanShowSubtitle: t => t.Index == 3)),
    };

    /// <summary>Decides one fixture, with the trace captured eagerly or deferred.</summary>
    /// <param name="variant">The fixture.</param>
    /// <param name="includeTrace">False for the hot path's deferred trace.</param>
    /// <returns>The decision.</returns>
    public static Decision Decide(TraceVariant variant, bool includeTrace = true)
    {
        ArgumentNullException.ThrowIfNull(variant);
        return Selector.Decide(variant.Tracks, variant.Item, variant.Profile, variant.Device, variant.Manual, includeTrace);
    }

    public static TheoryData<string> Names()
    {
        var data = new TheoryData<string>();
        foreach (var variant in Corpus())
        {
            data.Add(variant.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Variant_HasItsExactSentenceAndExplanation(string name)
    {
        var variant = Corpus().Single(v => v.Name == name);
        var decision = Decide(variant);
        Assert.Contains(variant.Text, decision.Trace.Where(l => l.Code == variant.Code).Select(l => l.Text));
        Assert.Equal(variant.Explanation, decision.Explain());
    }

    [Fact]
    public void Corpus_NamesAreUnique_AndEveryTraceCodeIsExercised()
    {
        var corpus = Corpus();
        Assert.Equal(corpus.Count, corpus.Select(v => v.Name).Distinct(StringComparer.Ordinal).Count());
        var seen = corpus.SelectMany(v => Decide(v).Trace).Select(l => l.Code).ToHashSet(StringComparer.Ordinal);
        Assert.Empty(TraceCodes.All.Except(seen));
    }

    private static readonly Regex BannedPersonLanguage = new(@"\b(?:understand(?:s|ing)?|understood|read(?:s|ing)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [Fact]
    public void Corpus_SentencesUseMyLanguages_AndExplanationsStayShort()
    {
        foreach (var variant in Corpus())
        {
            var decision = Decide(variant);
            var explain = decision.Explain();
            Assert.False(BannedPersonLanguage.IsMatch(explain), variant.Name + ": " + explain);
            Assert.All(decision.Trace, l => Assert.False(BannedPersonLanguage.IsMatch(l.Text), variant.Name + ": " + l.Text));
            var parts = explain.Split(" Subtitles: ");
            Assert.Equal(2, parts.Length);
            Assert.All(parts, p => Assert.True(p.Length <= 160, variant.Name + ": " + p));
        }
    }

    // ---------- fixture building blocks ----------
    private const string EnglishOff = "Audio: English (#1): your everyday settings, step 1. Subtitles: off (English is in My languages).";
    private const string EnglishOffStep2 = "Audio: English (#1): your everyday settings, step 2. Subtitles: off (English is in My languages).";
    private const string EnglishFallbackOff = "Audio: English (#1): no audio step matched, so the best remaining track. Subtitles: off (English is in My languages).";
    private const string JapaneseTwoOff = "Audio: Japanese (#2): your everyday settings, step 1. Subtitles: off (your settings).";
    private const string UnknownOff = "Audio: unknown language (#1): your everyday settings, step 1. Subtitles: off (your settings).";
    private const string AssumedOff = "Audio: Japanese (assumed) (#1): your everyday settings, step 1. Subtitles: off (your settings).";

    /// <summary>English understood, one "first track" audio step, subtitles off either way: the smallest trace around the line under test.</summary>
    private static ResolvedProfile Base() => Starter("en").Chain(Step(AudioStepKind.FirstTrack)) with
    {
        WhenAudioUnderstood = SubtitleWant.Off,
        WhenAudioNotUnderstood = SubtitleWant.Off,
    };

    /// <summary>As <see cref="Base"/>, with full subtitles when the audio is outside My languages.</summary>
    private static ResolvedProfile FullOutside() => Base() with { WhenAudioNotUnderstood = SubtitleWant.Full };

    /// <summary>As <see cref="Base"/>, with the subtitles left to the video either way.</summary>
    private static ResolvedProfile VideoSubs() => Base() with { WhenAudioUnderstood = SubtitleWant.VideoDefault, WhenAudioNotUnderstood = SubtitleWant.VideoDefault };

    /// <summary>Japanese audio by step, subtitles left to the video, as in <c>SelectionSafetyTests</c>.</summary>
    private static ResolvedProfile JapaneseAndVideoSubs() => Starter("en").Chain(Lang("ja")) with
    {
        WhenAudioUnderstood = SubtitleWant.VideoDefault,
        WhenAudioNotUnderstood = SubtitleWant.VideoDefault,
    };

    private static Track[] PolicyTracks() => new[]
    {
        Audio(1, "eng", isDefault: true), Audio(2, "jpn"), Sub(3, "eng", "Signs & Songs", isDefault: true, isForced: true), Sub(4, "eng", "Full"),
    };

    private static ItemFacts PolicyFacts(string mode) => ItemFacts.None with
    {
        JellyfinAudioIndex = 1, JellyfinSubtitleIndex = 3, JellyfinSubtitleMode = mode, JellyfinSubtitleLanguage = "eng",
    };

    private static TraceVariant V(string name, Track[] tracks, ResolvedProfile profile, string code, string text, string explanation, ItemFacts? item = null, ManualOverride? manual = null, DeviceCapabilities? device = null)
        => new(name, tracks, profile, item ?? ItemFacts.None, manual, code, text, explanation, device);
}
