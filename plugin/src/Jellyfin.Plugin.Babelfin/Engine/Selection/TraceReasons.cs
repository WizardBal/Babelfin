using System.Collections.Generic;
using Jellyfin.Plugin.Babelfin.Engine.Languages;

namespace Jellyfin.Plugin.Babelfin.Engine.Selection;

// Typed facts the selector hands to TraceRecorder instead of English words. All are structs or enums, so the selector can
// compute them on the trace-off path without allocating; TraceText phrases them.

/// <summary>What the trace calls an audio track's language: its label or the language assumed for it.</summary>
/// <param name="Language">The track's language after the unlabelled-audio assumption; null = unknown.</param>
/// <param name="Assumed">Whether <paramref name="Language"/> was assumed rather than labelled.</param>
internal readonly record struct Spoken(LanguageTag? Language, bool Assumed);

/// <summary>The profile or item field an unrecognised language string came from.</summary>
internal enum LanguageField
{
    /// <summary>My languages (the understood list).</summary>
    MyLanguages,

    /// <summary>Languages for subtitles (the reads list).</summary>
    LanguagesForSubtitles,

    /// <summary>The person's own subtitle languages.</summary>
    SubtitleLanguages,

    /// <summary>The item's burned-in languages.</summary>
    BurnedIn,

    /// <summary>The language of a Language audio step.</summary>
    AudioSteps,

    /// <summary>The title's original language from metadata.</summary>
    OriginalLanguage,

    /// <summary>The library's usual original language.</summary>
    LibraryUsualOriginalLanguage,

    /// <summary>The server's language for audio tracks with no language.</summary>
    UnlabelledAudioLanguage,
}

/// <summary>Why an audio track with no language stays unknown.</summary>
internal enum UnlabelledReason
{
    /// <summary>The rule takes the original language, and it is unknown.</summary>
    OriginalUnknown,

    /// <summary>The rule takes the library's usual original language, and there is none.</summary>
    NoLibraryUsual,

    /// <summary>The rule takes a specific language, and none (or none recognised) is set.</summary>
    NoSpecificLanguage,

    /// <summary>The rule applies only to the file's only usable audio track, and this isn't it.</summary>
    NotOnlyTrack,

    /// <summary>The rule leaves audio tracks with no language unknown.</summary>
    RuleLeavesUnknown,
}

/// <summary>Why an audio step matched no track.</summary>
internal enum StepSkipKind
{
    /// <summary>The step didn't skip (it matched).</summary>
    None,

    /// <summary>A Language step has no language.</summary>
    NoLanguageSet,

    /// <summary>A Language step's language isn't recognised (<see cref="StepSkip.Text"/> is the raw string).</summary>
    Unrecognised,

    /// <summary>The metadata-only original choice found no original language in the title's metadata.</summary>
    MetadataHasNoOriginal,

    /// <summary>The original language is unknown.</summary>
    OriginalUnknown,

    /// <summary>The library has no usual original language.</summary>
    NoLibraryUsual,

    /// <summary>My languages is empty.</summary>
    MyLanguagesEmpty,

    /// <summary>No audio track in <see cref="StepSkip.Language"/>.</summary>
    NoTrack,

    /// <summary>No audio track in <see cref="StepSkip.Language"/> whose title contains <see cref="StepSkip.Text"/>.</summary>
    NoTrackTitled,

    /// <summary>The only tracks in <see cref="StepSkip.Language"/> are avoided (commentary or audio description).</summary>
    OnlyAvoided,

    /// <summary>No audio track is flagged default.</summary>
    NoDefaultFlag,

    /// <summary>The default track is avoided.</summary>
    DefaultAvoided,

    /// <summary>Only avoided tracks exist.</summary>
    OnlyAvoidedExist,

    /// <summary>No language in My languages has a usable track; <see cref="StepSkip.Parts"/> holds each language's own reason when traced.</summary>
    NothingInMyLanguages,
}

/// <summary>Why an audio step matched no track, with the values its sentence names.</summary>
/// <param name="Kind">The reason.</param>
/// <param name="Language">The language the step looked for, for the per-language reasons.</param>
/// <param name="Text">The raw step language or title text the reason quotes.</param>
/// <param name="Parts">For <see cref="StepSkipKind.NothingInMyLanguages"/>: the reasons of the first languages, built only for the trace.</param>
internal readonly record struct StepSkip(StepSkipKind Kind, LanguageTag? Language = null, string? Text = null, IReadOnlyList<StepSkip>? Parts = null);

/// <summary>Which setting decided the wanted subtitles.</summary>
internal enum WantReason
{
    /// <summary>The setting for audio in My languages.</summary>
    UnderstoodSetting,

    /// <summary>The setting for audio outside My languages.</summary>
    NotUnderstoodSetting,

    /// <summary>Always show subtitles turned "off" or "partial only" into full.</summary>
    AlwaysShowSubtitles,
}

/// <summary>Whether the chosen audio's language is in My languages.</summary>
internal enum Understanding
{
    /// <summary>Its language is in My languages.</summary>
    Understood,

    /// <summary>Its language is outside My languages.</summary>
    NotUnderstood,

    /// <summary>There is no audio, or its language is unknown.</summary>
    Unknown,
}

/// <summary>Which "if nothing matches" fallback found the subtitle track.</summary>
internal enum SubtitleFallbackKind
{
    /// <summary>A forced track with no language tag, for partial-only subtitles.</summary>
    UnlabelledForced,

    /// <summary>Partial subtitles in Languages for subtitles.</summary>
    PartialInReads,

    /// <summary>Full subtitles in a backup language.</summary>
    FullInBackup,
}
