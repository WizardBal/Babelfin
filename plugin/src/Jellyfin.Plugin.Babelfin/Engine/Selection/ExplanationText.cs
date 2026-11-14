using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.Babelfin.Engine.Selection;

/// <summary>
/// The English one-paragraph explanation behind <see cref="Decision.Explain"/>, read from a decision's trace: the line that decided the
/// audio, the line that decided the subtitles and the subtitles-wanted line for the reason. A line about the app's limits for the same
/// track adds a clause in place of the deciding sentence's full stop.
/// </summary>
internal static class ExplanationText
{
    private const string PlayableClause = "; this app can play it without converting.";

    private const string UncheckedClause = "; checked against the app when playback starts.";

    private const string ShowableClause = "; this app can show it without burning it in.";

    private static readonly string[] AudioDeciders = { TraceCodes.AudioStepMatched, TraceCodes.AudioManual, TraceCodes.AudioFallback, TraceCodes.AudioVideoDefault, TraceCodes.AudioNone };

    private static readonly string[] SubtitleDeciders =
    {
        TraceCodes.SubsManualOff, TraceCodes.SubsBurnedIn, TraceCodes.SubsManual, TraceCodes.SubsVideoDefault, TraceCodes.SubsOff,
        TraceCodes.SubsMatched, TraceCodes.SubsFallback, TraceCodes.SubsUnlabelledLeftToVideo, TraceCodes.SubsNothing, // order = priority
    };

    /// <summary>The audio sentence.</summary>
    /// <param name="trace">The decision's trace.</param>
    /// <returns>The sentence.</returns>
    internal static string Audio(IReadOnlyList<TraceLine> trace)
    {
        var line = trace.LastOrDefault(l => AudioDeciders.Contains(l.Code));
        if (line is null)
        {
            return "Audio: no decision.";
        }

        var head = $"Audio: {Arg(line, "name")} (#{Arg(line, "index")})";
        var sentence = line.Code switch
        {
            TraceCodes.AudioStepMatched => $"{head}: {Arg(line, "source")}, step {Arg(line, "step")}.",
            TraceCodes.AudioManual => $"{head}: remembered from your track change.",
            TraceCodes.AudioFallback => $"{head}: no audio step matched, so the best remaining track.",
            TraceCodes.AudioVideoDefault => Arg(line, "filtered") == "true" ? $"{head}: another track in the same language replaces the skipped video default."
                : line.TrackIndex is null ? "Audio: the video's default." : $"{head}: the video's default.",
            _ => "Audio: none in this file.",
        };

        if (line.TrackIndex is int index)
        {
            if (HasLine(trace, TraceCodes.AudioTieBreakDevice, index))
            {
                return WithClause(sentence, PlayableClause);
            }

            if (HasLine(trace, TraceCodes.AudioTieBreakDeviceUnchecked, index))
            {
                return WithClause(sentence, UncheckedClause);
            }
        }

        return sentence;
    }

    /// <summary>The subtitles sentence.</summary>
    /// <param name="trace">The decision's trace.</param>
    /// <returns>The sentence.</returns>
    internal static string Subtitles(IReadOnlyList<TraceLine> trace)
    {
        // Priority order: a fallback line follows "subs.nothing" in the trace but decides the outcome.
        var line = SubtitleDeciders.Select(code => trace.FirstOrDefault(l => l.Code == code)).FirstOrDefault(l => l is not null);
        var want = trace.FirstOrDefault(l => l.Code == TraceCodes.SubsWant);
        var audio = want is null ? string.Empty : Arg(want, "audio");
        var understood = want is null ? string.Empty : Arg(want, "understood");
        var wanted = want is null ? string.Empty : Arg(want, "want");
        var wantReason = want is null ? string.Empty : Arg(want, "reason");
        if (line is null)
        {
            return "Subtitles: none.";
        }

        var head = $"Subtitles: {TraceText.SubtitleLabel(Arg(line, "name"), Arg(line, "kind"))} (#{Arg(line, "index")})";
        switch (line.Code)
        {
            case TraceCodes.SubsManualOff:
                return "Subtitles: off (you turned them off).";
            case TraceCodes.SubsBurnedIn:
                return $"Subtitles: none ({Arg(line, "name")} is burned in).";
            case TraceCodes.SubsManual:
                return $"{head}: remembered from your track change.";
            case TraceCodes.SubsVideoDefault:
                return Arg(line, "recomputed") == "true"
                    ? line.TrackIndex is null ? "Subtitles: off (Jellyfin's policy for the chosen audio)." : $"{head}: Jellyfin's policy for the chosen audio."
                    : line.TrackIndex is null ? "Subtitles: the video's default." : $"{head}: the video's default.";
            case TraceCodes.SubsOff:
                return understood == "true" && audio.Length > 0 ? $"Subtitles: off ({audio} is in My languages)." : "Subtitles: off (your settings).";
            case TraceCodes.SubsFallback:
                return WithShowableClause(trace, line, $"{head}: nothing in {Arg(line, "tried")}, so a fallback.");
            case TraceCodes.SubsUnlabelledLeftToVideo:
                var where = Arg(line, "tried");
                var why = where.Length == 0 ? "no labelled track matched" : $"nothing labelled in {where}";
                return line.TrackIndex is null
                    ? $"Subtitles: the video's default ({why}; some tracks have no language)."
                    : $"{head}: the video's default ({why}; some tracks have no language).";
            case TraceCodes.SubsNothing:
                var tried = Arg(line, "tried");
                var none = tried.Length == 0 ? "Subtitles: none (no subtitle languages set)" : $"Subtitles: none found in {tried}";
                return none + ".";
            default:
                break;
        }

        // subs.matched
        string reason;
        var skipped = trace.FirstOrDefault(l => l.Code == TraceCodes.SubsSkippedPartial);
        if (Arg(line, "coverage") == "unknown")
        {
            reason = "a forced track in the requested language; its metadata does not identify dialogue coverage";
        }
        else if (Arg(line, "position") is var position && position.Length > 0 && position != "1")
        {
            reason = $"nothing usable in {Arg(line, "firstName")}, so your next language";
        }
        else if (wanted == "full" && skipped is not null)
        {
            reason = $"the {Arg(skipped, "label")} track (#{Arg(skipped, "index")}) was skipped because it's partial";
        }
        else if (wanted == "partial")
        {
            // Decided from the understood fact: unknown audio that counts as understood must not read as "unknown language is in My languages".
            reason = understood == "true" && audio.Length > 0 ? $"signs and songs only, because {audio} is in My languages" : "signs and songs only, from your settings";
        }
        else if (wantReason == "always")
        {
            reason = "Always show subtitles is on";
        }
        else if (understood == "true")
        {
            // Older traces carry no reason; they never claim "Always show subtitles".
            reason = "your setting for audio in My languages";
        }
        else if (understood == "unknown" || audio.Length == 0)
        {
            reason = "the audio language is unknown";
        }
        else
        {
            reason = $"{audio} is outside My languages";
        }

        return WithShowableClause(trace, line, $"{head}: {reason}.");
    }

    private static string Arg(TraceLine line, string key) =>
        line.Args is not null && line.Args.TryGetValue(key, out var value) ? value : string.Empty;

    private static bool HasLine(IReadOnlyList<TraceLine> trace, string code, int index) => trace.Any(l => l.Code == code && l.TrackIndex == index);

    // Every deciding sentence ends with a full stop; the clause carries its own.
    private static string WithClause(string sentence, string clause) => sentence[..^1] + clause;

    private static string WithShowableClause(IReadOnlyList<TraceLine> trace, TraceLine line, string sentence) =>
        line.TrackIndex is int index && HasLine(trace, TraceCodes.SubsDevice, index) ? WithClause(sentence, ShowableClause) : sentence;
}
