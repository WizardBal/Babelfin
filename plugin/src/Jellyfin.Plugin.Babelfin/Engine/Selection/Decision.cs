using System.Collections.Generic;
using Jellyfin.Plugin.Babelfin.Engine.Classification;

namespace Jellyfin.Plugin.Babelfin.Engine.Selection;

/// <summary>The result of one selection: audio and subtitles decided together, with the trace that explains them.</summary>
/// <param name="AudioIndex">The chosen audio stream index; null only when the source has no audio at all.</param>
/// <param name="SubtitleIndex">The chosen subtitle stream index; null = no subtitles.</param>
/// <param name="SubtitlesWanted">Whether the profile wanted subtitles (even if none matched).</param>
/// <param name="AudioUnderstood">Whether the chosen audio counts as understood.</param>
/// <param name="Tracks">Every track, classified, ordered by index.</param>
/// <param name="Trace">The explanation trace, in decision order.</param>
/// <param name="SubtitlesLeftUnlabelled">The subtitles are left to the video (<paramref name="SubtitlesLeftToVideo"/>) because full subtitles
/// were wanted, no labelled track fits and some tracks have no language (trace code <c>subs.unlabelled.videodefault</c>).</param>
public sealed record Decision(
    int? AudioIndex,
    int? SubtitleIndex,
    bool SubtitlesWanted,
    bool AudioUnderstood,
    IReadOnlyList<ClassifiedTrack> Tracks,
    IReadOnlyList<TraceLine> Trace,
    bool AudioLeftToVideo = false,
    bool SubtitlesLeftToVideo = false,
    bool SubtitlesLeftUnlabelled = false)
{
    /// <summary>
    /// One short paragraph explaining the choice, for example
    /// "Audio: Japanese (#2): your Anime library rule, step 1. Subtitles: English full (#5): the Signs &amp; Songs track (#4) was skipped because it's partial."
    /// Each sentence stays short; it never contains file paths (the engine never sees them).
    /// </summary>
    /// <returns>The explanation.</returns>
    public string Explain() => ExplanationText.Audio(Trace) + " " + ExplanationText.Subtitles(Trace);
}
