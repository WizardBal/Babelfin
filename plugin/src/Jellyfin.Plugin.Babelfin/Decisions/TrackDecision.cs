using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.Babelfin.Engine.Selection;

namespace Jellyfin.Plugin.Babelfin.Decisions;

/// <summary>
/// Babelfin's choice for one media source, with the reasons in plain sentences.
/// </summary>
/// <param name="AudioIndex">The audio stream index to use, or null to keep Jellyfin's.</param>
/// <param name="SubtitleIndex">The subtitle stream index to use (-1 = subtitles off), or null to keep Jellyfin's.</param>
/// <param name="Trace">Why, one sentence per step (never a file path).</param>
/// <param name="JellyfinAudioIndex">The audio index Jellyfin itself had chosen.</param>
/// <param name="JellyfinSubtitleIndex">The subtitle index Jellyfin itself had chosen.</param>
/// <param name="Explanation">The one-paragraph explanation for people, or null.</param>
/// <param name="Engine">The engine's structured decision (trace codes, classified tracks, fetch language), or null for a decider without the engine.</param>
/// <param name="SubtitleLeftUnlabelled">The subtitles are left to Jellyfin (<paramref name="SubtitleIndex"/> null) only because full subtitles
/// were wanted and nothing but tracks without a language could fit: never replaced or corrected, but a change during play is remembered.</param>
/// <param name="DeviceFree">The choice without the app's limits (C), present only when the app's limits changed an index; this record is then D.
/// Both always agree on which tracks are left to the video, on the subtitle want and on whether the audio is understood.</param>
public sealed record TrackDecision(
    int? AudioIndex,
    int? SubtitleIndex,
    IReadOnlyList<string> Trace,
    int? JellyfinAudioIndex = null,
    int? JellyfinSubtitleIndex = null,
    string? Explanation = null,
    Decision? Engine = null,
    bool SubtitleLeftUnlabelled = false,
    TrackDecision? DeviceFree = null)
{
    private string? _explanation = Explanation;

    /// <summary>Gets the device-free audio index (C's), or this record's when the app's limits changed nothing.</summary>
    public int? BaseAudioIndex => DeviceFree is { } c ? c.AudioIndex : AudioIndex;

    /// <summary>Gets the device-free subtitle index on the same rule.</summary>
    public int? BaseSubtitleIndex => DeviceFree is { } c ? c.SubtitleIndex : SubtitleIndex;

    /// <summary>Gets a value indicating whether the app's limits changed this decision.</summary>
    public bool DeviceChanged => DeviceFree is not null;

    /// <summary>Gets the explanation, formatted only when a diagnostic consumer asks.</summary>
    public string? Explanation
    {
        get
        {
            var value = Volatile.Read(ref _explanation);
            if (value is null && Engine is not null)
            {
                value = Engine.Explain();
                Interlocked.CompareExchange(ref _explanation, value, null);
            }

            return value;
        }
        init => _explanation = value;
    }
}

internal sealed class DeferredTextTrace : IReadOnlyList<string>
{
    private readonly IReadOnlyList<TraceLine> _lines;
    internal DeferredTextTrace(IReadOnlyList<TraceLine> lines) => _lines = lines;
    public int Count => _lines.Count;
    public string this[int index] => _lines[index].Text;
    public IEnumerator<string> GetEnumerator() => _lines.Select(line => line.Text).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
