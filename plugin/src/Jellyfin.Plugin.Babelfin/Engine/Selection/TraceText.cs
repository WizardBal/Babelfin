using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Languages;

namespace Jellyfin.Plugin.Babelfin.Engine.Selection;

/// <summary>
/// The English wording of the selection trace: every sentence template and the words they are built from. It is the only place under
/// Engine/Selection that phrases trace lines. <see cref="TraceRecorder"/> decides which sentence a fact gets and which arguments go with it;
/// this class only says it in English. Every number goes through <see cref="Num"/> so the text never depends on the server's culture.
/// </summary>
internal static class TraceText
{
    /// <summary>The name <see cref="Name"/> gives a track or language with no language tag; the trace's "name" arguments carry it as is.</summary>
    internal const string UnknownLanguageName = "an unknown language";

    /// <summary>Gets the provenance named when the profile doesn't say where the audio steps came from.</summary>
    internal static string EverydaySettings => "your everyday settings";

    /// <summary>Gets the note added to a kept video-default track's name when the metadata-only original choice found no original language.</summary>
    internal static string MetadataMissing => " (original language missing from metadata)";

    // ---------- words ----------

    /// <summary>A number in the invariant culture.</summary>
    /// <param name="value">The number.</param>
    /// <returns>The digits.</returns>
    internal static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>The trace's word for a subtitle kind.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>"partial", "SDH" or "full".</returns>
    internal static string KindWord(SubtitleKind kind) => kind switch
    {
        SubtitleKind.Partial => "partial",
        SubtitleKind.Sdh => "SDH",
        _ => "full",
    };

    /// <summary>The trace's word for a subtitle track's kind; forced metadata that doesn't establish coverage is "forced".</summary>
    /// <param name="track">The track.</param>
    /// <returns>The kind word.</returns>
    internal static string KindWord(ClassifiedTrack track) => TrackClassifier.HasUncertainForcedCoverage(track) ? "forced" : KindWord(track.SubtitleKind);

    /// <summary>The trace's word for wanted subtitles.</summary>
    /// <param name="want">The want.</param>
    /// <returns>The word.</returns>
    internal static string WantWord(SubtitleWant want) => want switch
    {
        SubtitleWant.Off => "off",
        SubtitleWant.PartialOnly => "partial",
        SubtitleWant.VideoDefault => "the video's default",
        _ => "full",
    };

    /// <summary>A language's English name, or its code when the table has no name.</summary>
    /// <param name="languages">The language table.</param>
    /// <param name="tag">The language, or null.</param>
    /// <returns>The name.</returns>
    internal static string Name(LanguageTable languages, LanguageTag? tag) => tag is null ? UnknownLanguageName : languages.EnglishName(tag) ?? tag.Code;

    /// <summary>A subtitle track as the trace's sentences and the explanation label it: "&lt;name&gt; &lt;kind&gt;" ("English full"), or, for a
    /// track with no language tag, "&lt;kind&gt;, no language tag" ("forced, no language tag"). Only the text changes: the trace's "name"
    /// argument for such a track stays <see cref="UnknownLanguageName"/>, and the label is rebuilt from the arguments.</summary>
    /// <param name="name">The track's language name (<see cref="Name"/>).</param>
    /// <param name="kind">The track's kind word (<see cref="KindWord(ClassifiedTrack)"/>).</param>
    /// <returns>The label.</returns>
    internal static string SubtitleLabel(string name, string kind) =>
        string.Equals(name, UnknownLanguageName, StringComparison.Ordinal) ? $"{kind}, no language tag" : $"{name} {kind}";

    /// <summary>An audio track's language as the trace names it, marked when assumed.</summary>
    /// <param name="languages">The language table.</param>
    /// <param name="audio">The track's language.</param>
    /// <returns>The name.</returns>
    internal static string AudioName(LanguageTable languages, Spoken audio)
    {
        var tag = audio.Language;
        if (tag is null)
        {
            return "unknown language";
        }

        return audio.Assumed ? Name(languages, tag) + " (assumed)" : Name(languages, tag);
    }

    /// <summary>A track's label: its title (shortened), else its kind.</summary>
    /// <param name="track">The track.</param>
    /// <returns>The label.</returns>
    internal static string Label(ClassifiedTrack track)
    {
        var title = track.Track.Title?.Trim();
        if (!string.IsNullOrEmpty(title))
        {
            return title.Length > 40 ? title[..39] + "…" : title;
        }

        if (track.Track.Type == TrackType.Subtitle)
        {
            return track.Track.IsForced ? "forced" : KindWord(track.SubtitleKind);
        }

        return TrackDescriptor.KindOf(track);
    }

    /// <summary>Up to three language names, then "and others".</summary>
    /// <param name="languages">The language table.</param>
    /// <param name="tags">The languages.</param>
    /// <returns>The list.</returns>
    internal static string Names(LanguageTable languages, IEnumerable<LanguageTag> tags)
    {
        var list = tags.Select(t => Name(languages, t)).ToList();
        return list.Count <= 3 ? string.Join(", ", list) : string.Join(", ", list.Take(3)) + " and others";
    }

    /// <summary>What an audio step looks for.</summary>
    /// <param name="languages">The language table.</param>
    /// <param name="step">The step.</param>
    /// <returns>The description.</returns>
    internal static string Describe(LanguageTable languages, AudioStep step) => step.Kind switch
    {
        AudioStepKind.Language => (string.IsNullOrWhiteSpace(step.Language) ? "a language" : languages.Resolve(step.Language) is { } tag ? Name(languages, tag) : $"\"{step.Language}\"")
            + (string.IsNullOrEmpty(step.TitleContains) ? string.Empty : $" titled \"{step.TitleContains}\""),
        AudioStepKind.OriginalLanguage => "the original language",
        AudioStepKind.LibraryUsualOriginalLanguage => "this library's usual original language",
        AudioStepKind.MyLanguages => "your languages",
        AudioStepKind.FileDefault => "the file's default track",
        AudioStepKind.VideoDefault => "the video's default",
        _ => "the first track",
    };

    /// <summary>What an audio step looks for, followed by the language it resolved to when there is one.</summary>
    /// <param name="languages">The language table.</param>
    /// <param name="step">The step.</param>
    /// <param name="detail">The language the step resolved to (the original, the library's usual or the matching My-languages entry), or null.</param>
    /// <returns>The description.</returns>
    internal static string StepDescription(LanguageTable languages, AudioStep step, LanguageTag? detail)
    {
        var resolved = detail is null ? string.Empty : Name(languages, detail);
        return Describe(languages, step) + (resolved.Length > 0 ? ", " + resolved : string.Empty);
    }

    /// <summary>A profile or item field as the trace names it.</summary>
    /// <param name="field">The field.</param>
    /// <returns>The name.</returns>
    internal static string Field(LanguageField field) => field switch
    {
        LanguageField.MyLanguages => "My languages",
        LanguageField.LanguagesForSubtitles => "Languages for subtitles",
        LanguageField.SubtitleLanguages => "your subtitle languages",
        LanguageField.BurnedIn => "the burned-in languages",
        LanguageField.AudioSteps => "your audio steps",
        LanguageField.OriginalLanguage => "the title's original language",
        LanguageField.LibraryUsualOriginalLanguage => "this library's usual original language",
        _ => "the server's language for audio tracks with no language",
    };

    /// <summary>Where the original language came from.</summary>
    /// <param name="flagIndex">The index of the track flagged original it came from, or null for metadata.</param>
    /// <returns>The source.</returns>
    internal static string OriginFrom(int? flagIndex) => flagIndex is int index ? $"the track flagged original, #{Num(index)}" : "metadata";

    /// <summary>The reason a skipped audio step gives; the per-language reasons behind "nothing in My languages" are joined with "; ".</summary>
    /// <param name="languages">The language table.</param>
    /// <param name="why">The reason.</param>
    /// <returns>The reason, without a final full stop.</returns>
    internal static string StepSkipped(LanguageTable languages, StepSkip why) => why.Kind switch
    {
        StepSkipKind.NoLanguageSet => "no language is set for this step",
        StepSkipKind.Unrecognised => $"\"{why.Text}\" isn't a recognised language",
        StepSkipKind.MetadataHasNoOriginal => "the title's metadata has no original language",
        StepSkipKind.OriginalUnknown => "the original language is unknown",
        StepSkipKind.NoLibraryUsual => "this library has no usual original language",
        StepSkipKind.MyLanguagesEmpty => "My languages is empty",
        StepSkipKind.NoTrack => $"no {Name(languages, why.Language)} audio track",
        StepSkipKind.NoTrackTitled => $"no {Name(languages, why.Language)} audio track with \"{why.Text}\" in its title",
        StepSkipKind.OnlyAvoided => $"the only {Name(languages, why.Language)} audio is commentary or audio description",
        StepSkipKind.NoDefaultFlag => "no audio track is flagged default",
        StepSkipKind.DefaultAvoided => "the default track is commentary or audio description",
        StepSkipKind.OnlyAvoidedExist => "only commentary or audio-description tracks exist",
        StepSkipKind.NothingInMyLanguages => string.Join("; ", (why.Parts ?? Array.Empty<StepSkip>()).Select(p => StepSkipped(languages, p))),
        _ => string.Empty,
    };

    // ---------- sentences ----------

    /// <summary>Text for <see cref="TraceCodes.ProfileLanguageUnknown"/>. Lists use the "in" form, single item fields the bracketed one.</summary>
    /// <param name="field">The field.</param>
    /// <param name="value">The unrecognised string.</param>
    /// <returns>The sentence.</returns>
    internal static string UnknownLanguage(LanguageField field, string? value) => field switch
    {
        LanguageField.OriginalLanguage or LanguageField.LibraryUsualOriginalLanguage or LanguageField.UnlabelledAudioLanguage =>
            $"\"{value}\" ({Field(field)}) isn't a language Babelfin recognises, so it was ignored.",
        _ => $"\"{value}\" in {Field(field)} isn't a language Babelfin recognises, so it was ignored.",
    };

    /// <summary>Text for <see cref="TraceCodes.OriginalKnown"/>.</summary>
    /// <param name="name">The language's name.</param>
    /// <param name="from">Where it came from (<see cref="OriginFrom"/>).</param>
    /// <returns>The sentence.</returns>
    internal static string OriginalKnown(string name, string from) => $"The original language is {name} (from {from}).";

    /// <summary>Text for <see cref="TraceCodes.AudioUnlabelledAssumed"/>.</summary>
    /// <param name="index">The track index.</param>
    /// <param name="name">The assumed language's name.</param>
    /// <param name="rule">The rule that assumed it.</param>
    /// <returns>The sentence.</returns>
    internal static string UnlabelledAssumed(int index, string name, UnlabelledAudioRule rule)
    {
        var why = rule switch
        {
            UnlabelledAudioRule.OriginalLanguage => "the server's setting for audio tracks with no language: the original language",
            UnlabelledAudioRule.LibraryUsualOriginalLanguage => "the server's setting for audio tracks with no language: this library's usual original language",
            UnlabelledAudioRule.OriginalWhenOnlyTrack => "it's the only audio track, so it's taken as the original language",

            // SpecificLanguage; the other rules never assume a language.
            _ => "the server's setting for audio tracks with no language",
        };
        return $"Audio #{Num(index)} has no language; assumed {name} ({why}).";
    }

    /// <summary>Text for <see cref="TraceCodes.AudioUnlabelledUnknown"/>.</summary>
    /// <param name="index">The track index.</param>
    /// <param name="reason">Why it stays unknown.</param>
    /// <returns>The sentence.</returns>
    internal static string UnlabelledUnknown(int index, UnlabelledReason reason)
    {
        var why = reason switch
        {
            UnlabelledReason.OriginalUnknown => "the original language is unknown",
            UnlabelledReason.NoLibraryUsual => "this library has no usual original language",
            UnlabelledReason.NoSpecificLanguage => "no language is set for audio tracks with no language",
            UnlabelledReason.NotOnlyTrack => "it isn't the only audio track",
            _ => "the server's setting leaves audio tracks with no language unknown",
        };
        return $"Audio #{Num(index)} has no language and stays unknown ({why}).";
    }

    /// <summary>Gets the text for <see cref="TraceCodes.AudioNone"/>.</summary>
    internal static string NoAudio => "This file has no audio tracks.";

    /// <summary>Text for <see cref="TraceCodes.AudioManual"/>.</summary>
    /// <param name="index">The track index.</param>
    /// <param name="name">The track's language name.</param>
    /// <param name="score">The match score.</param>
    /// <returns>The sentence.</returns>
    internal static string AudioManual(int index, string name, int score) => $"Audio #{Num(index)} ({name}) matches your earlier track change (score {Num(score)}).";

    /// <summary>Gets the text for <see cref="TraceCodes.AudioManualNoMatch"/>.</summary>
    internal static string AudioManualNoMatch => "Your earlier audio change matches no track in this file, so your audio steps decide.";

    /// <summary>Gets the text for <see cref="TraceCodes.AudioVideoDefault"/> when no track is kept.</summary>
    internal static string AudioLeftToVideo => "The audio is left to the video.";

    /// <summary>Text for <see cref="TraceCodes.AudioVideoDefault"/> with the kept track.</summary>
    /// <param name="index">The kept track's index.</param>
    /// <param name="name">The kept track's language name.</param>
    /// <param name="filtered">Whether the video default was avoided and replaced by a track in the same language.</param>
    /// <returns>The sentence.</returns>
    internal static string AudioVideoDefault(int index, string name, bool filtered) => filtered
        ? $"The video default was skipped by your audio preferences; audio #{Num(index)} ({name}) in the same language plays instead."
        : $"The audio is left to the video: audio #{Num(index)} ({name}).";

    /// <summary>Text for <see cref="TraceCodes.AudioStepMatched"/>.</summary>
    /// <param name="step">The step number, from 1.</param>
    /// <param name="description">The step's description (<see cref="StepDescription"/>).</param>
    /// <param name="source">Where the audio steps came from.</param>
    /// <param name="index">The chosen track's index.</param>
    /// <param name="name">The chosen track's language name.</param>
    /// <returns>The sentence.</returns>
    internal static string AudioStepMatched(int step, string description, string source, int index, string name) =>
        $"Step {Num(step)} ({description}) of {source} matched audio #{Num(index)} ({name}).";

    /// <summary>Text for <see cref="TraceCodes.AudioStepSkipped"/>.</summary>
    /// <param name="step">The step number, from 1.</param>
    /// <param name="description">The step's description (<see cref="StepDescription"/>).</param>
    /// <param name="why">The reason (<see cref="StepSkipped(LanguageTable, StepSkip)"/>).</param>
    /// <returns>The sentence.</returns>
    internal static string AudioStepSkipped(int step, string description, string why) => $"Step {Num(step)} ({description}) was skipped: {why}.";

    /// <summary>Text for <see cref="TraceCodes.AudioFallback"/>.</summary>
    /// <param name="index">The chosen track's index.</param>
    /// <param name="name">The chosen track's language name.</param>
    /// <param name="onlyAvoided">Whether only avoided tracks exist.</param>
    /// <returns>The sentence.</returns>
    internal static string AudioFallback(int index, string name, bool onlyAvoided) => onlyAvoided
        ? $"Only commentary or audio-description tracks exist, so audio #{Num(index)} ({name}) was used."
        : $"No audio step matched, so audio #{Num(index)} ({name}) was chosen by the tie-breaks.";

    /// <summary>Text for <see cref="TraceCodes.AudioTieBreakDevice"/>.</summary>
    /// <param name="index">The chosen track's index.</param>
    /// <param name="name">The chosen track's language name.</param>
    /// <param name="other">The index of the track chosen without the app's limits.</param>
    /// <returns>The sentence.</returns>
    internal static string AudioDeviceDecided(int index, string name, int other) =>
        $"Audio #{Num(index)} ({name}) was chosen over #{Num(other)} because this app can play it without converting.";

    /// <summary>Text for <see cref="TraceCodes.AudioTieBreakDeviceUnchecked"/>: the chosen track first, then the others ("#2 and #1",
    /// "#2, #1 and #3").</summary>
    /// <param name="index">The chosen track's index.</param>
    /// <param name="others">The indices of the other tracks that match equally, in ranking order.</param>
    /// <returns>The sentence.</returns>
    internal static string AudioDeviceUnchecked(int index, IReadOnlyList<int> others)
    {
        var all = new List<string> { "#" + Num(index) };
        all.AddRange(others.Select(o => "#" + Num(o)));
        var list = all.Count == 1 ? all[0] : string.Join(", ", all.Take(all.Count - 1)) + " and " + all[^1];
        return $"Audio {list} match your preferences equally; which of them this app can play without converting is checked when playback starts.";
    }

    /// <summary>Text for <see cref="TraceCodes.AudioUnknown"/>.</summary>
    /// <param name="index">The chosen track's index, or null when the file has no audio.</param>
    /// <param name="counts">Whether unknown audio counts as in My languages.</param>
    /// <returns>The sentence.</returns>
    internal static string AudioUnknown(int? index, bool counts) => index is int i
        ? $"The language of audio #{Num(i)} is unknown, so it counts as {(counts ? "in My languages" : "outside My languages")} (your setting)."
        : $"With no audio, it counts as {(counts ? "in My languages" : "outside My languages")} (your setting for unknown audio).";

    /// <summary>Text for <see cref="TraceCodes.AudioUnderstood"/> and <see cref="TraceCodes.AudioNotUnderstood"/>.</summary>
    /// <param name="name">The chosen track's language name.</param>
    /// <param name="understood">Whether it is in My languages.</param>
    /// <returns>The sentence.</returns>
    internal static string AudioUnderstanding(string name, bool understood) => understood ? $"{name} is in My languages." : $"{name} is outside My languages.";

    /// <summary>Text for <see cref="TraceCodes.SubsWant"/>.</summary>
    /// <param name="want">The want word (<see cref="WantWord"/>).</param>
    /// <param name="reason">Which setting decided.</param>
    /// <param name="source">Where that setting came from, or null when the profile doesn't say.</param>
    /// <returns>The sentence.</returns>
    internal static string SubtitlesWanted(string want, WantReason reason, string? source)
    {
        var why = reason switch
        {
            WantReason.AlwaysShowSubtitles => "Always show subtitles is on",
            WantReason.UnderstoodSetting => "your setting when the audio is in My languages",
            _ => "your setting when the audio is outside My languages",
        };
        if (reason != WantReason.AlwaysShowSubtitles && source is not null)
        {
            why += ", from " + source;
        }

        return $"Subtitles wanted: {want} ({why}).";
    }

    /// <summary>Text for <see cref="TraceCodes.SubsBurnedIn"/>.</summary>
    /// <param name="name">The burned-in language's name.</param>
    /// <returns>The sentence.</returns>
    internal static string BurnedIn(string name) => $"{name} subtitles are burned into the picture, so no subtitle track is picked.";

    /// <summary>Gets the text for <see cref="TraceCodes.SubsManualOff"/>.</summary>
    internal static string SubtitlesManualOff => "You turned subtitles off by hand earlier, so they stay off.";

    /// <summary>Text for <see cref="TraceCodes.SubsManual"/>.</summary>
    /// <param name="index">The track index.</param>
    /// <param name="name">The track's language name.</param>
    /// <param name="kind">The track's kind word.</param>
    /// <param name="score">The match score.</param>
    /// <returns>The sentence.</returns>
    internal static string SubtitleManual(int index, string name, string kind, int score) =>
        $"Subtitle #{Num(index)} ({SubtitleLabel(name, kind)}) matches your earlier track change (score {Num(score)}).";

    /// <summary>Gets the text for <see cref="TraceCodes.SubsManualNoMatch"/>.</summary>
    internal static string SubtitleManualNoMatch => "Your earlier subtitle change matches no track in this file, so your subtitle settings decide.";

    /// <summary>Gets the text for <see cref="TraceCodes.SubsVideoDefault"/> when Jellyfin's policy was recalculated.</summary>
    internal static string SubtitlePolicyRecomputed => "Jellyfin's subtitle policy was recalculated for the chosen audio.";

    /// <summary>Gets the text for <see cref="TraceCodes.SubsVideoDefault"/> when no track is shown.</summary>
    internal static string SubtitlesLeftToVideo => "The subtitles are left to the video.";

    /// <summary>Text for <see cref="TraceCodes.SubsVideoDefault"/> with the shown track.</summary>
    /// <param name="index">The shown track's index.</param>
    /// <param name="name">Its language name.</param>
    /// <param name="kind">Its kind word.</param>
    /// <returns>The sentence.</returns>
    internal static string SubtitlesLeftToVideoShown(int index, string name, string kind) => $"The subtitles are left to the video: subtitle #{Num(index)} ({SubtitleLabel(name, kind)}).";

    /// <summary>Text for <see cref="TraceCodes.SubsOff"/>.</summary>
    /// <param name="understoodAudio">The chosen audio's name when its language is in My languages, else null.</param>
    /// <returns>The sentence.</returns>
    internal static string SubtitlesOff(string? understoodAudio) => understoodAudio is not null
        ? $"Subtitles are off because {understoodAudio} is in My languages."
        : "Subtitles are off in your settings.";

    /// <summary>Text for <see cref="TraceCodes.SubsUnlabelledIgnored"/>.</summary>
    /// <param name="index">The track index.</param>
    /// <returns>The sentence.</returns>
    internal static string UnlabelledSubtitleIgnored(int index) => $"Subtitle #{Num(index)} has no language, so it was ignored.";

    /// <summary>Text for the subtitle skip codes; the code fixes the reason.</summary>
    /// <param name="code">One of <see cref="TraceCodes.SubsSkippedPartial"/>, <see cref="TraceCodes.SubsSkippedFull"/>,
    /// <see cref="TraceCodes.SubsSkippedImage"/> or <see cref="TraceCodes.SubsSkippedSdh"/>.</param>
    /// <param name="index">The track index.</param>
    /// <param name="label">The track's label (<see cref="Label"/>).</param>
    /// <returns>The sentence.</returns>
    internal static string SubtitleSkipped(string code, int index, string label)
    {
        var why = code switch
        {
            TraceCodes.SubsSkippedPartial => "it's partial",
            TraceCodes.SubsSkippedFull => "only partial subtitles are wanted",
            TraceCodes.SubsSkippedImage => "it's an image track and you chose text only",
            TraceCodes.SubsSkippedSdh => "it's SDH, which you avoid, and a full track exists",
            _ => string.Empty,
        };
        return $"Subtitle #{Num(index)} ({label}) was skipped: {why}.";
    }

    /// <summary>Text for <see cref="TraceCodes.SubsSkippedLanguage"/>.</summary>
    /// <param name="name">The language's name.</param>
    /// <returns>The sentence.</returns>
    internal static string NoUsableLanguage(string name) => $"No usable {name} subtitles.";

    /// <summary>Text for <see cref="TraceCodes.SubsNothing"/>.</summary>
    /// <param name="want">The want word (<see cref="WantWord"/>).</param>
    /// <param name="tried">The tried languages (<see cref="Names"/>), or null when no subtitle languages are set.</param>
    /// <returns>The sentence.</returns>
    internal static string NothingFound(string want, string? tried) => tried is null ? "No subtitle languages are set." : $"No {want} subtitles in {tried}.";

    /// <summary>Text for <see cref="TraceCodes.SubsUnlabelledLeftToVideo"/>.</summary>
    /// <param name="count">How many subtitle tracks have no language.</param>
    /// <returns>The sentence.</returns>
    internal static string UnlabelledLeftToVideo(int count) => UnlabelledLeftToVideoStart(count) + ".";

    /// <summary>Text for <see cref="TraceCodes.SubsUnlabelledLeftToVideo"/> with the shown track.</summary>
    /// <param name="count">How many subtitle tracks have no language.</param>
    /// <param name="index">The shown track's index.</param>
    /// <param name="name">Its language name.</param>
    /// <param name="kind">Its kind word.</param>
    /// <returns>The sentence.</returns>
    internal static string UnlabelledLeftToVideo(int count, int index, string name, string kind) =>
        $"{UnlabelledLeftToVideoStart(count)}: subtitle #{Num(index)} ({SubtitleLabel(name, kind)}).";

    /// <summary>Text for <see cref="TraceCodes.SubsMatched"/>.</summary>
    /// <param name="index">The track index.</param>
    /// <param name="name">The track's language name.</param>
    /// <param name="kind">The track's kind word.</param>
    /// <param name="language">The wanted language's name.</param>
    /// <returns>The sentence.</returns>
    internal static string SubtitleMatched(int index, string name, string kind, string language) =>
        $"Subtitle #{Num(index)} ({SubtitleLabel(name, kind)}) is the best match in {language}.";

    /// <summary>Text for <see cref="TraceCodes.SubsFallback"/>.</summary>
    /// <param name="tried">The tried languages (<see cref="Names"/>).</param>
    /// <param name="index">The track index.</param>
    /// <param name="name">The track's language name.</param>
    /// <param name="kind">The track's kind word.</param>
    /// <param name="fallback">Which fallback found it.</param>
    /// <returns>The sentence.</returns>
    internal static string SubtitleFallback(string tried, int index, string name, string kind, SubtitleFallbackKind fallback)
    {
        var what = fallback switch
        {
            SubtitleFallbackKind.UnlabelledForced => "a forced track with no language tag",
            SubtitleFallbackKind.PartialInReads => "partial subtitles in Languages for subtitles",
            _ => "full subtitles in a backup language",
        };
        return $"Nothing in {tried}, so subtitle #{Num(index)} ({SubtitleLabel(name, kind)}) is shown: {what}.";
    }

    /// <summary>Text for <see cref="TraceCodes.SubsDevice"/>.</summary>
    /// <param name="index">The chosen track's index.</param>
    /// <param name="name">The chosen track's language name.</param>
    /// <param name="kind">The chosen track's kind word.</param>
    /// <param name="other">The index of the track chosen without the app's limits.</param>
    /// <returns>The sentence.</returns>
    internal static string SubtitleDeviceDecided(int index, string name, string kind, int other) =>
        $"Subtitle #{Num(index)} ({SubtitleLabel(name, kind)}) was chosen over #{Num(other)} because this app can show it without burning it into the picture.";

    private static string UnlabelledLeftToVideoStart(int count) =>
        $"No labelled subtitle track matched, but {Num(count)} subtitle track{(count == 1 ? " has" : "s have")} no language, so Jellyfin decides the subtitles";
}
