using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Languages;

namespace Jellyfin.Plugin.Babelfin.Engine.Selection;

/// <summary>
/// Collects the trace of one selection run. The selector passes typed facts (track indices, tracks, languages, reasons); each method turns
/// one of them into exactly one <see cref="TraceLine"/>: its code, track index, arguments (keys in a fixed order) and English text from
/// <see cref="TraceText"/>. It exists only while the trace is captured: the selector holds it in a nullable field and calls it with
/// <c>?.</c>, so with tracing off no argument is evaluated and no string is built.
/// </summary>
internal sealed class TraceRecorder
{
    private readonly LanguageTable _l;
    private readonly ResolvedProfile _p;
    private readonly List<TraceLine> _lines = new();

    /// <summary>Initializes a new instance of the <see cref="TraceRecorder"/> class.</summary>
    /// <param name="languages">The language table, for language names.</param>
    /// <param name="profile">The profile being decided, for its field sources.</param>
    internal TraceRecorder(LanguageTable languages, ResolvedProfile profile)
    {
        _l = languages;
        _p = profile;
    }

    /// <summary>The lines recorded so far, in decision order.</summary>
    /// <returns>A copy of the lines.</returns>
    internal TraceLine[] ToArray() => _lines.ToArray();

    // ---------- profile and original language ----------

    /// <summary>A language string in the profile or item facts isn't recognised (one line per occurrence).</summary>
    /// <param name="field">Where the string came from.</param>
    /// <param name="value">The string.</param>
    internal void UnknownLanguage(LanguageField field, string? value) =>
        Add(TraceCodes.ProfileLanguageUnknown, TraceText.UnknownLanguage(field, value), null, ("value", value ?? string.Empty), ("field", TraceText.Field(field)));

    /// <summary>The title's original language is known.</summary>
    /// <param name="original">The original language.</param>
    /// <param name="flagIndex">The index of the track flagged original it came from, or null when it came from metadata.</param>
    internal void OriginalKnown(LanguageTag original, int? flagIndex)
    {
        var name = Name(original);
        var from = TraceText.OriginFrom(flagIndex);
        Add(TraceCodes.OriginalKnown, TraceText.OriginalKnown(name, from), flagIndex, ("language", original.Code), ("name", name), ("from", from));
    }

    /// <summary>An audio track with no language was assumed to be a language.</summary>
    /// <param name="index">The track index.</param>
    /// <param name="assumed">The assumed language.</param>
    /// <param name="rule">The rule that assumed it.</param>
    internal void UnlabelledAssumed(int index, LanguageTag assumed, UnlabelledAudioRule rule)
    {
        var name = Name(assumed);
        Add(TraceCodes.AudioUnlabelledAssumed, TraceText.UnlabelledAssumed(index, name, rule), index, ("index", TraceText.Num(index)), ("language", assumed.Code), ("name", name));
    }

    /// <summary>An audio track with no language stays unknown.</summary>
    /// <param name="index">The track index.</param>
    /// <param name="reason">Why.</param>
    internal void UnlabelledUnknown(int index, UnlabelledReason reason) =>
        Add(TraceCodes.AudioUnlabelledUnknown, TraceText.UnlabelledUnknown(index, reason), index, ("index", TraceText.Num(index)));

    // ---------- audio ----------

    /// <summary>The file has no audio tracks.</summary>
    internal void NoAudio() => Add(TraceCodes.AudioNone, TraceText.NoAudio);

    /// <summary>The audio matches a remembered manual change.</summary>
    /// <param name="index">The track index.</param>
    /// <param name="audio">The track's language.</param>
    /// <param name="score">The match score.</param>
    internal void AudioManual(int index, Spoken audio, int score)
    {
        var name = AudioName(audio);
        Add(TraceCodes.AudioManual, TraceText.AudioManual(index, name, score), index, ("index", TraceText.Num(index)), ("name", name), ("score", TraceText.Num(score)));
    }

    /// <summary>A remembered audio change matches no track.</summary>
    internal void AudioManualNoMatch() => Add(TraceCodes.AudioManualNoMatch, TraceText.AudioManualNoMatch);

    /// <summary>The audio is left to the video and the file has no track to name.</summary>
    internal void AudioLeftToVideo() => Add(TraceCodes.AudioVideoDefault, TraceText.AudioLeftToVideo, null, ("source", AudioSource()));

    /// <summary>The video-default step keeps a track.</summary>
    /// <param name="step">The step number, from 1.</param>
    /// <param name="index">The kept track's index.</param>
    /// <param name="audio">The kept track's language.</param>
    /// <param name="filtered">Whether the video default was avoided and replaced by a track in the same language.</param>
    /// <param name="metadataMissing">Whether the metadata-only original choice found no original language; only the name argument says so.</param>
    internal void AudioVideoDefault(int step, int index, Spoken audio, bool filtered, bool metadataMissing)
    {
        var name = AudioName(audio);
        Add(
            TraceCodes.AudioVideoDefault,
            TraceText.AudioVideoDefault(index, name, filtered),
            index,
            ("index", TraceText.Num(index)),
            ("name", metadataMissing ? name + TraceText.MetadataMissing : name),
            ("step", TraceText.Num(step)),
            ("source", AudioSource()),
            ("filtered", filtered ? "true" : "false"));
    }

    /// <summary>An audio step matched a track.</summary>
    /// <param name="step">The step number, from 1.</param>
    /// <param name="audioStep">The step.</param>
    /// <param name="detail">The language the step resolved to, or null.</param>
    /// <param name="index">The chosen track's index.</param>
    /// <param name="audio">The chosen track's language.</param>
    internal void AudioStepMatched(int step, AudioStep audioStep, LanguageTag? detail, int index, Spoken audio)
    {
        var name = AudioName(audio);
        var source = AudioSource();
        Add(
            TraceCodes.AudioStepMatched,
            TraceText.AudioStepMatched(step, TraceText.StepDescription(_l, audioStep, detail), source, index, name),
            index,
            ("index", TraceText.Num(index)),
            ("name", name),
            ("step", TraceText.Num(step)),
            ("kind", audioStep.Kind.ToString()),
            ("source", source));
    }

    /// <summary>An audio step matched no track.</summary>
    /// <param name="step">The step number, from 1.</param>
    /// <param name="audioStep">The step.</param>
    /// <param name="detail">The language the step resolved to, or null.</param>
    /// <param name="why">Why it matched nothing.</param>
    internal void AudioStepSkipped(int step, AudioStep audioStep, LanguageTag? detail, StepSkip why)
    {
        var reason = TraceText.StepSkipped(_l, why);
        Add(
            TraceCodes.AudioStepSkipped,
            TraceText.AudioStepSkipped(step, TraceText.StepDescription(_l, audioStep, detail), reason),
            null,
            ("step", TraceText.Num(step)),
            ("kind", audioStep.Kind.ToString()),
            ("reason", reason));
    }

    /// <summary>No audio step matched; the tie-breaks chose a track.</summary>
    /// <param name="index">The chosen track's index.</param>
    /// <param name="audio">The chosen track's language.</param>
    /// <param name="onlyAvoided">Whether only avoided tracks exist.</param>
    internal void AudioFallback(int index, Spoken audio, bool onlyAvoided)
    {
        var name = AudioName(audio);
        Add(TraceCodes.AudioFallback, TraceText.AudioFallback(index, name, onlyAvoided), index, ("index", TraceText.Num(index)), ("name", name));
    }

    /// <summary>Among tracks that match equally, the app's limits chose a track other than the one chosen without them.</summary>
    /// <param name="index">The chosen track's index.</param>
    /// <param name="audio">The chosen track's language.</param>
    /// <param name="other">The index of the track chosen without the app's limits.</param>
    internal void AudioDeviceDecided(int index, Spoken audio, int other)
    {
        var name = AudioName(audio);
        Add(
            TraceCodes.AudioTieBreakDevice,
            TraceText.AudioDeviceDecided(index, name, other),
            index,
            ("index", TraceText.Num(index)),
            ("name", name),
            ("other", TraceText.Num(other)));
    }

    /// <summary>Tracks that match equally differ in codec, so the app's limits could decide between them; they are checked when playback starts.</summary>
    /// <param name="index">The chosen track's index.</param>
    /// <param name="others">The indices of the other tracks that match equally, in the device-free ranking order.</param>
    internal void AudioDeviceUnchecked(int index, IReadOnlyList<int> others) =>
        Add(
            TraceCodes.AudioTieBreakDeviceUnchecked,
            TraceText.AudioDeviceUnchecked(index, others),
            index,
            ("index", TraceText.Num(index)),
            ("others", string.Join(",", others.Select(TraceText.Num))));

    /// <summary>The chosen audio's language is unknown (or there is no audio), so the setting for unknown audio decides.</summary>
    /// <param name="index">The chosen track's index, or null when the file has no audio.</param>
    /// <param name="counts">Whether unknown audio counts as in My languages.</param>
    internal void AudioUnknown(int? index, bool counts)
    {
        if (index is int i)
        {
            Add(TraceCodes.AudioUnknown, TraceText.AudioUnknown(i, counts), i, ("index", TraceText.Num(i)));
        }
        else
        {
            Add(TraceCodes.AudioUnknown, TraceText.AudioUnknown(null, counts));
        }
    }

    /// <summary>The chosen audio's language is or isn't in My languages.</summary>
    /// <param name="index">The chosen track's index.</param>
    /// <param name="audio">The chosen track's language.</param>
    /// <param name="understood">Whether it is in My languages.</param>
    internal void AudioUnderstanding(int index, Spoken audio, bool understood)
    {
        var name = AudioName(audio);
        Add(understood ? TraceCodes.AudioUnderstood : TraceCodes.AudioNotUnderstood, TraceText.AudioUnderstanding(name, understood), index, ("name", name));
    }

    // ---------- subtitles ----------

    /// <summary>Which subtitles are wanted, and why.</summary>
    /// <param name="want">The want after the "Always show subtitles" upgrade.</param>
    /// <param name="reason">Which setting decided.</param>
    /// <param name="understood">Whether the chosen audio is in My languages.</param>
    /// <param name="audio">The chosen audio's language, or null when there is no audio.</param>
    internal void SubtitlesWanted(SubtitleWant want, WantReason reason, Understanding understood, Spoken? audio)
    {
        var word = TraceText.WantWord(want);
        var source = reason switch
        {
            WantReason.UnderstoodSetting => FieldSource("WhenAudioUnderstood"),
            WantReason.NotUnderstoodSetting => FieldSource("WhenAudioNotUnderstood"),
            _ => null,
        };
        Add(
            TraceCodes.SubsWant,
            TraceText.SubtitlesWanted(word, reason, source),
            null,
            ("want", word),
            ("understood", understood switch { Understanding.Understood => "true", Understanding.NotUnderstood => "false", _ => "unknown" }),
            ("audio", audio is { } a ? AudioName(a) : string.Empty),
            ("reason", reason switch { WantReason.AlwaysShowSubtitles => "always", WantReason.UnderstoodSetting => "understood", _ => "notUnderstood" }));
    }

    /// <summary>A wanted subtitle language is burned into the picture.</summary>
    /// <param name="language">The burned-in language.</param>
    internal void BurnedIn(LanguageTag language)
    {
        var name = Name(language);
        Add(TraceCodes.SubsBurnedIn, TraceText.BurnedIn(name), null, ("language", language.Code), ("name", name));
    }

    /// <summary>Subtitles stay off because the person turned them off by hand.</summary>
    internal void SubtitlesManualOff() => Add(TraceCodes.SubsManualOff, TraceText.SubtitlesManualOff);

    /// <summary>A subtitle track matches a remembered manual change.</summary>
    /// <param name="track">The track.</param>
    /// <param name="score">The match score.</param>
    internal void SubtitleManual(ClassifiedTrack track, int score)
    {
        var i = track.Track.Index;
        var name = Name(track.Language);
        var kind = TraceText.KindWord(track);
        Add(TraceCodes.SubsManual, TraceText.SubtitleManual(i, name, kind, score), i, ("index", TraceText.Num(i)), ("name", name), ("kind", kind), ("score", TraceText.Num(score)));
    }

    /// <summary>A remembered subtitle change matches no track.</summary>
    internal void SubtitleManualNoMatch() => Add(TraceCodes.SubsManualNoMatch, TraceText.SubtitleManualNoMatch);

    /// <summary>Jellyfin's subtitle policy was recalculated for a changed audio track.</summary>
    /// <param name="native">The track the policy picks, or null for none.</param>
    internal void SubtitlePolicyRecomputed(ClassifiedTrack? native) =>
        Add(
            TraceCodes.SubsVideoDefault,
            TraceText.SubtitlePolicyRecomputed,
            native?.Track.Index,
            ("index", native is null ? string.Empty : TraceText.Num(native.Track.Index)),
            ("name", native is null ? string.Empty : Name(native.Language)),
            ("kind", native is null ? string.Empty : TraceText.KindWord(native)),
            ("recomputed", "true"));

    /// <summary>The subtitles are left to the video.</summary>
    /// <param name="shown">The track Jellyfin shows, or null when none is known.</param>
    internal void SubtitlesLeftToVideo(ClassifiedTrack? shown)
    {
        if (shown is null)
        {
            Add(TraceCodes.SubsVideoDefault, TraceText.SubtitlesLeftToVideo);
            return;
        }

        var si = shown.Track.Index;
        var name = Name(shown.Language);
        var kind = TraceText.KindWord(shown);
        Add(TraceCodes.SubsVideoDefault, TraceText.SubtitlesLeftToVideoShown(si, name, kind), si, ("index", TraceText.Num(si)), ("name", name), ("kind", kind));
    }

    /// <summary>Subtitles are off.</summary>
    /// <param name="understood">Whether the chosen audio is in My languages; only then is it named.</param>
    /// <param name="audio">The chosen audio's language, or null when there is no audio.</param>
    internal void SubtitlesOff(Understanding understood, Spoken? audio) =>
        Add(TraceCodes.SubsOff, TraceText.SubtitlesOff(understood == Understanding.Understood ? (audio is { } a ? AudioName(a) : string.Empty) : null));

    /// <summary>A subtitle track with no language was ignored.</summary>
    /// <param name="index">The track index.</param>
    internal void UnlabelledSubtitleIgnored(int index) =>
        Add(TraceCodes.SubsUnlabelledIgnored, TraceText.UnlabelledSubtitleIgnored(index), index, ("index", TraceText.Num(index)));

    /// <summary>A subtitle track in a wanted language was skipped.</summary>
    /// <param name="code">The skip code, which fixes the reason.</param>
    /// <param name="track">The track.</param>
    internal void SubtitleSkipped(string code, ClassifiedTrack track)
    {
        var i = track.Track.Index;
        var label = TraceText.Label(track);
        Add(code, TraceText.SubtitleSkipped(code, i, label), i, ("index", TraceText.Num(i)), ("label", label));
    }

    /// <summary>A wanted subtitle language has no usable track.</summary>
    /// <param name="language">The language.</param>
    internal void NoUsableLanguage(LanguageTag language)
    {
        var name = Name(language);
        Add(TraceCodes.SubsSkippedLanguage, TraceText.NoUsableLanguage(name), null, ("language", language.Code), ("name", name));
    }

    /// <summary>No wanted subtitle track exists.</summary>
    /// <param name="want">The want.</param>
    /// <param name="tried">The wanted languages, in order.</param>
    internal void NothingFound(SubtitleWant want, IReadOnlyList<LanguageTag> tried)
    {
        var names = tried.Count == 0 ? null : TraceText.Names(_l, tried);
        Add(TraceCodes.SubsNothing, TraceText.NothingFound(TraceText.WantWord(want), names), null, ("tried", names ?? string.Empty));
    }

    /// <summary>Full subtitles were wanted, no labelled track fits and some tracks have no language, so the subtitles are left to Jellyfin.</summary>
    /// <param name="count">How many subtitle tracks have no language.</param>
    /// <param name="tried">The wanted languages, in order.</param>
    /// <param name="shown">The track Jellyfin shows, or null when none is known.</param>
    internal void UnlabelledLeftToVideo(int count, IReadOnlyList<LanguageTag> tried, ClassifiedTrack? shown)
    {
        var c = TraceText.Num(count);
        var names = TraceText.Names(_l, tried);
        if (shown is null)
        {
            Add(TraceCodes.SubsUnlabelledLeftToVideo, TraceText.UnlabelledLeftToVideo(count), null, ("count", c), ("tried", names));
            return;
        }

        var si = shown.Track.Index;
        var name = Name(shown.Language);
        var kind = TraceText.KindWord(shown);
        Add(
            TraceCodes.SubsUnlabelledLeftToVideo,
            TraceText.UnlabelledLeftToVideo(count, si, name, kind),
            si,
            ("count", c),
            ("tried", names),
            ("index", TraceText.Num(si)),
            ("name", name),
            ("kind", kind));
    }

    /// <summary>A subtitle track is the best match in a wanted language.</summary>
    /// <param name="track">The track.</param>
    /// <param name="wanted">The wanted languages, in order.</param>
    /// <param name="position">The position of the matched language in <paramref name="wanted"/>, from 0.</param>
    internal void SubtitleMatched(ClassifiedTrack track, IReadOnlyList<LanguageTag> wanted, int position)
    {
        var i = track.Track.Index;
        var name = Name(track.Language);
        var kind = TraceText.KindWord(track);
        var language = wanted[position];
        Add(
            TraceCodes.SubsMatched,
            TraceText.SubtitleMatched(i, name, kind, Name(language)),
            i,
            ("index", TraceText.Num(i)),
            ("name", name),
            ("kind", kind),
            ("language", language.Code),
            ("position", TraceText.Num(position + 1)),
            ("firstName", Name(wanted[0])),
            ("coverage", TrackClassifier.HasUncertainForcedCoverage(track) ? "unknown" : "identified"));
    }

    /// <summary>Nothing matched in the wanted languages, so a fallback track is shown.</summary>
    /// <param name="track">The track.</param>
    /// <param name="tried">The wanted languages, in order.</param>
    /// <param name="fallback">Which fallback found it.</param>
    internal void SubtitleFallback(ClassifiedTrack track, IReadOnlyList<LanguageTag> tried, SubtitleFallbackKind fallback)
    {
        var i = track.Track.Index;
        var name = Name(track.Language);
        var kind = TraceText.KindWord(track);
        var names = TraceText.Names(_l, tried);
        Add(TraceCodes.SubsFallback, TraceText.SubtitleFallback(names, i, name, kind, fallback), i, ("index", TraceText.Num(i)), ("name", name), ("kind", kind), ("tried", names));
    }

    /// <summary>Among subtitle tracks that match equally, the app's limits chose a track other than the one chosen without them.</summary>
    /// <param name="track">The chosen track.</param>
    /// <param name="displaced">The track chosen without the app's limits.</param>
    internal void SubtitleDevice(ClassifiedTrack track, ClassifiedTrack displaced)
    {
        var i = track.Track.Index;
        var name = Name(track.Language);
        var kind = TraceText.KindWord(track);
        var other = displaced.Track.Index;
        Add(
            TraceCodes.SubsDevice,
            TraceText.SubtitleDeviceDecided(i, name, kind, other),
            i,
            ("index", TraceText.Num(i)),
            ("name", name),
            ("kind", kind),
            ("other", TraceText.Num(other)));
    }

    // ---------- helpers ----------
    private string Name(LanguageTag? tag) => TraceText.Name(_l, tag);

    private string AudioName(Spoken audio) => TraceText.AudioName(_l, audio);

    // Where a field's value came from ("your Anime library rule"), or null when the profile doesn't say.
    private string? FieldSource(string field) =>
        _p.FieldSources is not null && _p.FieldSources.TryGetValue(field, out var source) && !string.IsNullOrWhiteSpace(source) ? source : null;

    private string AudioSource() => FieldSource("AudioChain") ?? TraceText.EverydaySettings;

    private void Add(string code, string text, int? index = null, params (string Key, string Value)[] args)
    {
        IReadOnlyDictionary<string, string>? dict = null;
        if (args.Length > 0)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in args)
            {
                d[key] = value;
            }

            dict = new ReadOnlyDictionary<string, string>(d);
        }

        _lines.Add(new TraceLine(code, text, index, dict));
    }
}
