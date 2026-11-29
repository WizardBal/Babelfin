namespace Jellyfin.Plugin.Babelfin.Playback;

/// <summary>
/// How the playback code compares stream indices: an audio index is compared as it is, while every negative subtitle index is "off".
/// Shared by <see cref="PlayRecord"/>, <see cref="PlaybackMonitor"/> and the PlaybackInfo filter.
/// </summary>
internal static class TrackIndices
{
    /// <summary>A subtitle index with every negative index, and a missing one, read as "off" (-1).</summary>
    /// <param name="subtitle">The subtitle index, or null.</param>
    /// <returns>The index, or -1 for "off".</returns>
    internal static int Sub(int? subtitle) => subtitle is { } s && s >= 0 ? s : -1;

    /// <summary>A subtitle index with every negative index read as "off" (-1); a missing index stays missing.</summary>
    /// <param name="subtitle">The subtitle index, or null.</param>
    /// <returns>The index, -1 for "off", or null.</returns>
    internal static int? SubOrNull(int? subtitle) => subtitle.HasValue ? Sub(subtitle) : null;

    /// <summary>Whether requested indices differ from a reference choice; only the indices present in the request are compared (a subtitle below 0 is "off").</summary>
    /// <param name="audio">The requested audio index, or null.</param>
    /// <param name="subtitle">The requested subtitle index, or null.</param>
    /// <param name="refAudio">The reference audio index.</param>
    /// <param name="refSubtitle">The reference subtitle index.</param>
    /// <returns>True when they differ.</returns>
    internal static bool Differs(int? audio, int? subtitle, int? refAudio, int? refSubtitle)
        => (audio.HasValue && audio != refAudio) || (subtitle.HasValue && Sub(subtitle) != Sub(refSubtitle));
}
