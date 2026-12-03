using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Languages;

namespace Jellyfin.Plugin.Babelfin.Engine.Selection;

/// <summary>
/// Decides an audio track and a subtitle track (or none) together, with an explanation trace.
/// Pure and deterministic: no I/O, no shared mutable state; safe to share between threads. Input order doesn't matter (tracks are
/// processed by stream index).
/// </summary>
/// <remarks>
/// Selection behavior:
/// <list type="bullet">
/// <item>An unlabelled audio track is assumed per <see cref="ResolvedProfile.UnlabelledAudio"/> before any step runs; the assumption is used for
/// matching steps and for "understood", and the trace and explanation say "assumed".</item>
/// <item><see cref="ResolvedProfile.PrefersSdh"/> upgrades both "off" and "partial only" to "full", because SDH is a full transcript.</item>
/// <item>A remembered manual change matches only tracks in the same language (<see cref="TrackDescriptor.Score"/>); otherwise the chain decides,
/// with an "audio.manual.nomatch" / "subs.manual.nomatch" trace line.</item>
/// <item>Avoided audio (commentary; audio description unless the person uses it) is excluded from every step, including the file default and first track.
/// The fallback after all steps uses the tie-breaks over the remaining tracks, then over avoided ones.</item>
/// <item>The app's limits (<see cref="TieBreak.DirectPlayable"/>) choose only among audio tracks with the same language and kind as the choice
/// made without them, so whether the audio is in My languages, the subtitles wanted and what is left to the video never depend on the app.
/// Jellyfin's subtitle policy for a changed audio track is recalculated from the choice made without the app's limits. When Jellyfin's audio
/// index may be the track an app played (<see cref="ItemFacts.JellyfinAudioMayBeAppsTrack"/>), a track there of the same language and kind as
/// that choice, labelled alike, counts as the audio already in use, so the subtitles stay the video's.</item>
/// <item>Subtitles are ranked within a language by: exact before generic language match, kind (per the SDH preference), text/image preference,
/// embedded/external preference, whether the app can show the track without burning it in, default flag, lowest index. The default flag therefore
/// never lifts a partial track over a full one, and the app never outranks a stated preference. With the SDH preference at "No preference" the
/// kind step only puts partial after full and SDH; plain full before SDH then comes after the text/image and embedded/external preferences and
/// the app (a text SDH track beats an image full track when text is preferred), before the default flag. A forced track with no language tag,
/// the partial-only fallback, is ranked by text/image, embedded/external, the app, default flag and lowest index.</item>
/// <item>Burned-in languages are compared against every wanted subtitle language; any match means no subtitle track is picked.</item>
/// <item>A remembered manual subtitle choice is honoured even when the profile would have subtitles off; a remembered off choice stays off.</item>
/// <item>"If nothing matches" fallbacks apply only when full subtitles were wanted; a partial-only want that finds nothing shows nothing.</item>
/// <item>Generic forced metadata can satisfy a full request when no identified full-dialogue track exists in any requested language.
/// Explicit signs, songs or foreign-parts-only content remains partial.</item>
/// </list>
/// </remarks>
public sealed partial class TrackSelector
{
    private static readonly string[] LosslessCodecs = { "flac", "alac", "truehd", "mlp", "dts-hd ma", "dts-hd_ma", "dtshd_ma" };

    private readonly LanguageTable _languages;
    private readonly TrackClassifier _classifier;
    private readonly ClassifiedTrackCache _classified = new();

    /// <summary>Initializes a new instance of the <see cref="TrackSelector"/> class.</summary>
    /// <param name="languages">The language table.</param>
    /// <param name="classifier">The track classifier.</param>
    public TrackSelector(LanguageTable languages, TrackClassifier classifier)
    {
        ArgumentNullException.ThrowIfNull(languages);
        ArgumentNullException.ThrowIfNull(classifier);
        _languages = languages;
        _classifier = classifier;
    }

    /// <summary>Decides audio and subtitles for one media source.</summary>
    /// <param name="tracks">The source's audio and subtitle tracks (other types are ignored by the classifier's caller).</param>
    /// <param name="item">Facts about the item.</param>
    /// <param name="profile">The person's resolved profile.</param>
    /// <param name="device">The app's capabilities, or null when unknown (everything supported).</param>
    /// <param name="manual">A remembered manual change, or null.</param>
    /// <returns>The decision with its trace.</returns>
    public Decision Decide(IReadOnlyList<Track> tracks, ItemFacts item, ResolvedProfile profile, DeviceCapabilities? device = null, ManualOverride? manual = null, bool includeTrace = true, string? sourceId = null)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(profile);
        var classified = _classified.Get(tracks, sourceId, _classifier);
        if (!includeTrace)
        {
            // The later diagnostic run must describe the same inputs even if a caller edits its collections.
            profile = profile with
            {
                Understood = profile.Understood.ToArray(),
                Reads = profile.Reads.ToArray(),
                AudioChain = profile.AudioChain.ToArray(),
                TieBreaks = profile.TieBreaks.ToArray(),
                SubtitleLanguages = profile.SubtitleLanguages.ToArray(),
                FieldSources = profile.FieldSources is null ? null : new Dictionary<string, string>(profile.FieldSources),
            };
            item = item with { BurnedInLanguages = item.BurnedInLanguages.ToArray(), JellyfinSubtitleLanguages = item.JellyfinSubtitleLanguages?.ToArray() };
        }
        var capabilities = device ?? new DeviceCapabilities();
        var decision = new Run(_languages, classified, item, profile, capabilities, manual, includeTrace).Execute();
        return includeTrace ? decision : decision with
        {
            Trace = new DeferredTrace(() => new Run(_languages, classified, item, profile, capabilities, manual, true).Execute().Trace),
        };
    }

    private static bool IsLossless(Track track) =>
        track.IsLossless
        || (track.Codec is { } codec
            && (LosslessCodecs.Any(c => string.Equals(c, codec.Trim(), StringComparison.OrdinalIgnoreCase))
                || codec.Trim().StartsWith("pcm", StringComparison.OrdinalIgnoreCase)));

    /// <summary>The state of one <see cref="Decide"/> call.</summary>
    /// <remarks>
    /// The trace is written through a <see cref="TraceRecorder"/> that is null when the trace isn't captured. Every trace call is
    /// <c>_rec?.X(...)</c>, so on that path its arguments are never evaluated: no argument may have a side effect or be needed by the logic.
    /// Work done only to describe the app's limits runs under <c>_rec is not null</c>; the device-free audio it compares with is logic and is
    /// worked out on both paths, so the deferred trace describes the same decision.
    /// </remarks>
    private sealed partial class Run
    {
        private readonly LanguageTable _l;
        private readonly IReadOnlyList<ClassifiedTrack> _tracks;
        private readonly TraceRecorder? _rec;
        private readonly List<ClassifiedTrack> _audio;
        private readonly List<ClassifiedTrack> _subs;
        private readonly ItemFacts _item;
        private readonly ResolvedProfile _p;
        private readonly DeviceCapabilities _device;
        private readonly ManualOverride? _manual;
        private readonly Dictionary<int, LanguageTag> _audioLang = new();
        private readonly HashSet<int> _assumed = new();
        private readonly Preference _sdh;
        private List<LanguageTag> _understood = new();
        private List<LanguageTag> _reads = new();
        private LanguageTag? _original;
        private LanguageTag? _libraryUsual;
        private bool _audioLeft;
        private bool _subtitlesLeft;
        private bool _subtitlesLeftUnlabelled;

        // The audio chosen without the app's limits, from the same pool as the chosen one: the subtitles follow it, so the app's limits
        // never change them through the audio. Equal to the chosen audio when the app's audio limits are unknown.
        private ClassifiedTrack? _freeAudio;

        // The ordered same-language pool that replaced an avoided video default, for the trace.
        private List<ClassifiedTrack>? _videoDefaultPool;

        public Run(LanguageTable languages, IReadOnlyList<ClassifiedTrack> tracks, ItemFacts item, ResolvedProfile profile, DeviceCapabilities device, ManualOverride? manual, bool captureTrace)
        {
            _l = languages;
            _tracks = tracks;
            _audio = tracks.Where(t => t.Track.Type == TrackType.Audio).ToList();
            _subs = tracks.Where(t => t.Track.Type == TrackType.Subtitle).ToList();
            _item = item;
            _p = profile;
            _device = device;
            _manual = manual;
            _rec = captureTrace ? new TraceRecorder(languages, profile) : null;
            _sdh = profile.PrefersSdh ? Preference.Prefer : profile.Sdh;
            foreach (var a in _audio)
            {
                if (a.Language is not null)
                {
                    _audioLang[a.Track.Index] = a.Language;
                }
            }
        }

        public Decision Execute()
        {
            _understood = ResolveList(_p.Understood, LanguageField.MyLanguages);
            _reads = ResolveList(_p.Reads, LanguageField.LanguagesForSubtitles);
            var subLangs = _p.SubtitleLanguages.Count > 0 ? ResolveList(_p.SubtitleLanguages, LanguageField.SubtitleLanguages) : _reads;
            if (subLangs.Count == 0)
            {
                subLangs = _reads;
            }

            _libraryUsual = ResolveItem(_item.LibraryUsualOriginalLanguage, LanguageField.LibraryUsualOriginalLanguage);
            ResolveOriginal();
            AssumeUnlabelled();

            var audio = ChooseAudio();
            _freeAudio ??= audio;
            var understood = DecideUnderstood(audio, out var understanding);
            var sub = ChooseSubtitles(understood, audio, understanding, subLangs, out var wanted);

            // Left to the video: the indices say what Jellyfin plays (for the chip and the admin tools); the flags say Babelfin sets nothing.
            var subtitleIndex = _subtitlesLeft
                ? (_item.JellyfinSubtitleIndex is int js && js >= 0 && _subs.Any(t => t.Track.Index == js) ? js : null)
                : sub?.Track.Index;
            return new Decision(
                audio?.Track.Index,
                subtitleIndex,
                wanted,
                understood,
                _tracks,
                _rec?.ToArray() ?? Array.Empty<TraceLine>(),
                _audioLeft,
                _subtitlesLeft,
                _subtitlesLeftUnlabelled);
        }

        // ---------- helpers ----------
        private LanguageTag? Lang(ClassifiedTrack audio) => _audioLang.TryGetValue(audio.Track.Index, out var tag) ? tag : null;

        // An audio track's language for the trace: the label, or the assumption made for it (which never changes once AssumeUnlabelled ran).
        private Spoken SpokenOf(ClassifiedTrack audio) => new(Lang(audio), _assumed.Contains(audio.Track.Index));

        private Spoken? SpokenOrNone(ClassifiedTrack? audio) => audio is null ? null : SpokenOf(audio);

        // The subtitle track Jellyfin shows when Babelfin leaves the subtitles to it; only the trace names it.
        private ClassifiedTrack? JellyfinShownSubtitle() =>
            _item.JellyfinSubtitleIndex is int js && js >= 0 ? _subs.FirstOrDefault(t => t.Track.Index == js) : null;

        private List<LanguageTag> ResolveList(IReadOnlyList<string>? raw, LanguageField field)
        {
            var result = new List<LanguageTag>();
            if (raw is null)
            {
                return result;
            }

            foreach (var value in raw)
            {
                var tag = _l.Resolve(value);
                if (tag is null)
                {
                    _rec?.UnknownLanguage(field, value);
                    continue;
                }

                if (!result.Any(t => string.Equals(t.Code, tag.Code, StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add(tag);
                }
            }

            return result;
        }

        private LanguageTag? ResolveItem(string? raw, LanguageField field, bool metadata = false)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var tag = metadata ? _l.ResolveMetadataOriginalLanguage(raw) : _l.Resolve(raw);
            if (tag is null)
            {
                _rec?.UnknownLanguage(field, raw);
            }

            return tag;
        }

        // ---------- original language and unlabelled audio ----------
        // The table's original-language choice is metadata-only. Older multi-step chains retain their historical flag fallback.
        private bool MetadataOriginalChoice => _p.AudioChain.Count == 2
            && _p.AudioChain[0].Kind == AudioStepKind.OriginalLanguage
            && _p.AudioChain[1].Kind == AudioStepKind.VideoDefault
            && string.IsNullOrEmpty(_p.AudioChain[0].TitleContains);
        private void ResolveOriginal()
        {
            var meta = ResolveItem(_item.OriginalLanguage, LanguageField.OriginalLanguage, metadata: true);
            var flagged = MetadataOriginalChoice ? null : _audio.FirstOrDefault(a => a.Track.IsOriginal && a.Language is not null);
            var flag = flagged?.Language;
            var fromFlag = MetadataOriginalChoice || _p.OriginalSource == OriginalLanguageSource.MetadataThenFlag
                ? meta is null
                : flag is not null;
            _original = fromFlag ? flag : meta;

            if (_original is not null)
            {
                // A flag-sourced original names the flagged track (its index is the line's track index); metadata names none.
                _rec?.OriginalKnown(_original, fromFlag ? flagged?.Track.Index : null);
            }
        }

        private void AssumeUnlabelled()
        {
            var usableCount = _audio.Count(a => !Avoided(a));
            foreach (var a in _audio.Where(a => a.Language is null))
            {
                LanguageTag? assumed;
                UnlabelledReason unknownWhy; // Why the track stays unknown when nothing is assumed; an assumption is explained by the rule.
                switch (_p.UnlabelledAudio)
                {
                    case UnlabelledAudioRule.OriginalLanguage:
                        assumed = _original;
                        unknownWhy = UnlabelledReason.OriginalUnknown;
                        break;
                    case UnlabelledAudioRule.LibraryUsualOriginalLanguage:
                        assumed = _libraryUsual;
                        unknownWhy = UnlabelledReason.NoLibraryUsual;
                        break;
                    case UnlabelledAudioRule.SpecificLanguage:
                        // Resolved per track, so an unrecognised language is traced once per unlabelled track.
                        assumed = ResolveItem(_p.UnlabelledAudioLanguage, LanguageField.UnlabelledAudioLanguage);
                        unknownWhy = UnlabelledReason.NoSpecificLanguage;
                        break;
                    case UnlabelledAudioRule.OriginalWhenOnlyTrack:
                        assumed = usableCount == 1 && !Avoided(a) ? _original : null;
                        unknownWhy = usableCount != 1 || Avoided(a) ? UnlabelledReason.NotOnlyTrack : UnlabelledReason.OriginalUnknown;
                        break;
                    default:
                        assumed = null;
                        unknownWhy = UnlabelledReason.RuleLeavesUnknown;
                        break;
                }

                var index = a.Track.Index;
                if (assumed is not null)
                {
                    _audioLang[index] = assumed;
                    _assumed.Add(index);
                    _rec?.UnlabelledAssumed(index, assumed, _p.UnlabelledAudio);
                }
                else
                {
                    _rec?.UnlabelledUnknown(index, unknownWhy);
                }
            }
        }

    }
}
