using System;
using System.Text.Json;

namespace Jellyfin.Plugin.Babelfin.Settings;

/// <summary>Explicit override saves supersede memory only for the audio or subtitle settings that changed.</summary>
internal static class OverrideEdits
{
    /// <summary>Copies memory, clearing only the track choices superseded by changed explicit settings.</summary>
    internal static ManualMemory? AfterSettingsChange(SettingsLayer? previous, SettingsLayer next, ManualMemory? memory)
    {
        if (memory is null)
        {
            return null;
        }

        previous ??= new SettingsLayer();
        var copy = memory.Clone();
        if (!Same(previous.AudioChain, next.AudioChain)
            || previous.ForeignTitles != next.ForeignTitles
            || previous.UsesAudioDescription != next.UsesAudioDescription
            || previous.AvoidCommentary != next.AvoidCommentary
            || !Same(previous.TieBreaks, next.TieBreaks)
            || previous.UnlabelledAudio != next.UnlabelledAudio
            || !string.Equals(previous.UnlabelledAudioLanguage, next.UnlabelledAudioLanguage, StringComparison.OrdinalIgnoreCase)
            || previous.OriginalSource != next.OriginalSource)
        {
            copy.Audio = null;
        }

        if (previous.WhenAudioUnderstood != next.WhenAudioUnderstood
            || previous.WhenAudioNotUnderstood != next.WhenAudioNotUnderstood
            || previous.UnknownAudioCountsAsUnderstood != next.UnknownAudioCountsAsUnderstood
            || !Same(previous.SubtitleLanguages, next.SubtitleLanguages)
            || previous.PrefersSdh != next.PrefersSdh
            || previous.Sdh != next.Sdh
            || previous.Format != next.Format
            || previous.Embedded != next.Embedded
            || previous.IfNothingMatches != next.IfNothingMatches)
        {
            copy.Subtitle = null;
            copy.SubtitlesOff = false;
        }

        return copy.Audio is null && copy.Subtitle is null && !copy.SubtitlesOff ? null : copy;
    }

    private static bool Same<T>(T before, T after)
        => string.Equals(JsonSerializer.Serialize(before, BabelfinJson.Options), JsonSerializer.Serialize(after, BabelfinJson.Options), StringComparison.Ordinal);
}
