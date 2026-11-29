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
public sealed class TrackSelector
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
    private sealed class Run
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

        // ---------- audio ----------
        private bool Avoided(ClassifiedTrack a) =>
            (a.AudioKind == AudioKind.Commentary && _p.AvoidCommentary)
            || (a.AudioKind == AudioKind.AudioDescription && !_p.UsesAudioDescription);

        // Which keys an audio comparison uses: all of them; all but the app's limits (the device-free order); or only those before the
        // app's limits (whether the app could decide between two tracks).
        private enum AudioKeys
        {
            All,
            WithoutDevice,
            BeforeDevice,
        }

        private int CompareAudio(ClassifiedTrack x, ClassifiedTrack y) => CompareAudio(x, y, AudioKeys.All);

        private int CompareAudio(ClassifiedTrack x, ClassifiedTrack y, AudioKeys keys)
        {
            int c;
            if (_p.UsesAudioDescription)
            {
                c = (y.AudioKind == AudioKind.AudioDescription).CompareTo(x.AudioKind == AudioKind.AudioDescription);
                if (c != 0)
                {
                    return c;
                }
            }

            foreach (var tieBreak in _p.TieBreaks)
            {
                if (tieBreak == TieBreak.DirectPlayable && keys != AudioKeys.All)
                {
                    if (keys == AudioKeys.BeforeDevice)
                    {
                        return 0;
                    }

                    continue;
                }

                c = tieBreak switch
                {
                    TieBreak.DirectPlayable => _device.CanDirectPlayAudio is { } canPlay ? canPlay(y.Track).CompareTo(canPlay(x.Track)) : 0,
                    TieBreak.MoreChannels => (y.Track.Channels ?? 0).CompareTo(x.Track.Channels ?? 0),
                    TieBreak.Lossless => IsLossless(y.Track).CompareTo(IsLossless(x.Track)),
                    TieBreak.IsOriginalFlag => y.Track.IsOriginal.CompareTo(x.Track.IsOriginal),
                    TieBreak.DefaultFlag => y.Track.IsDefault.CompareTo(x.Track.IsDefault),
                    _ => x.Track.Index.CompareTo(y.Track.Index),
                };
                if (c != 0)
                {
                    return c;
                }
            }

            return x.Track.Index.CompareTo(y.Track.Index);
        }

        // The resolved language (labelled or assumed) by code, because LanguageTable.Match is asymmetric; two unknown languages are the same.
        private bool SameLanguageAndKind(ClassifiedTrack a, ClassifiedTrack b)
        {
            if (a.AudioKind != b.AudioKind)
            {
                return false;
            }

            var la = Lang(a);
            var lb = Lang(b);
            return la is null ? lb is null : lb is not null && string.Equals(la.Code, lb.Code, StringComparison.OrdinalIgnoreCase);
        }

        // The pool's first track without the app's limits.
        private ClassifiedTrack DeviceFreeFirst(IReadOnlyList<ClassifiedTrack> pool)
        {
            if (_device.CanDirectPlayAudio is null || pool.Count < 2)
            {
                return pool[0];
            }

            var first = pool[0];
            for (var i = 1; i < pool.Count; i++)
            {
                if (CompareAudio(pool[i], first, AudioKeys.WithoutDevice) < 0)
                {
                    first = pool[i];
                }
            }

            return first;
        }

        // Pools can span languages (the file default, the fallback) and kinds (commentary that isn't avoided), and the chosen audio decides
        // whether the audio is in My languages and so the subtitles. The app's limits therefore pick only among tracks with the same language
        // and kind as the device-free first track: a selection over the two orders, not a different comparison. Callers read only element 0.
        private List<ClassifiedTrack> OrderAudio(IEnumerable<ClassifiedTrack> pool)
        {
            var all = pool.OrderBy(t => t, Comparer<ClassifiedTrack>.Create(CompareAudio)).ToList();
            if (_device.CanDirectPlayAudio is null || all.Count < 2)
            {
                return all;
            }

            var free = DeviceFreeFirst(all);
            var device = all.First(t => SameLanguageAndKind(t, free));
            if (device.Track.Index == all[0].Track.Index)
            {
                return all;
            }

            var result = new List<ClassifiedTrack>(all.Count) { device };
            result.AddRange(all.Where(t => t.Track.Index != device.Track.Index));
            return result;
        }

        // For the trace only, right after the line that decided the audio from an ordered pool. With the app's limits known: a line when they
        // changed the choice. In a device-free view that checks the app at playback: a line when tracks of the chosen one's language and kind
        // match it on every key before the app's limits, so the app could still decide between them. Codecs are not compared: an app may
        // play only some tracks of one codec (a browser direct-plays only a file's first audio track).
        private void TraceAudioDevice(IReadOnlyList<ClassifiedTrack>? pool, ClassifiedTrack chosen)
        {
            if (pool is null || pool.Count < 2 || !_p.TieBreaks.Contains(TieBreak.DirectPlayable))
            {
                return;
            }

            if (_device.CanDirectPlayAudio is not null)
            {
                if (chosen.Track.Index != _freeAudio!.Track.Index)
                {
                    _rec?.AudioDeviceDecided(chosen.Track.Index, SpokenOf(chosen), _freeAudio.Track.Index);
                }
            }
            else if (_device.NotKnownYet)
            {
                var tied = pool
                    .Where(t => CompareAudio(chosen, t, AudioKeys.BeforeDevice) == 0 && SameLanguageAndKind(t, chosen))
                    .OrderBy(t => t, Comparer<ClassifiedTrack>.Create((x, y) => CompareAudio(x, y, AudioKeys.WithoutDevice)))
                    .ToList();
                if (tied.Count >= 2)
                {
                    _rec?.AudioDeviceUnchecked(chosen.Track.Index, tied.Where(t => t.Track.Index != chosen.Track.Index).Select(t => t.Track.Index).ToList());
                }
            }
        }

        private ClassifiedTrack? ChooseAudio()
        {
            if (_audio.Count == 0)
            {
                _audioLeft = true;
                _rec?.NoAudio();
                return null;
            }

            if (_manual?.Audio is { } remembered)
            {
                var best = _audio
                    .Select(a => (Track: a, Score: remembered.Score(a, _l)))
                    .Where(x => x.Score >= TrackDescriptor.MatchThreshold)
                    .OrderByDescending(x => x.Score)
                    .ThenBy(x => x.Track.Track.Index)
                    .FirstOrDefault();
                if (best.Track is not null)
                {
                    _rec?.AudioManual(best.Track.Track.Index, SpokenOf(best.Track), best.Score);
                    return best.Track;
                }

                _rec?.AudioManualNoMatch();
            }

            for (var n = 0; n < _p.AudioChain.Count; n++)
            {
                var step = _p.AudioChain[n];
                if (step.Kind == AudioStepKind.VideoDefault)
                {
                    // Babelfin sets nothing; what Jellyfin plays still decides whether the audio is understood (for the subtitles).
                    _audioLeft = true;
                    var kept = VideoDefaultAudio();
                    if (kept is null)
                    {
                        _rec?.AudioLeftToVideo();
                        return null;
                    }

                    // FilterVideoAudio clears _audioLeft when it replaced an avoided default with a track in the same language.
                    _rec?.AudioVideoDefault(n + 1, kept.Track.Index, SpokenOf(kept), filtered: !_audioLeft, metadataMissing: MetadataOriginalChoice && _original is null);
                    if (_rec is not null && !_audioLeft)
                    {
                        TraceAudioDevice(_videoDefaultPool, kept);
                    }

                    return kept;
                }

                var candidates = StepCandidates(step, out var why, out var detail);
                if (candidates.Count > 0)
                {
                    var chosen = candidates[0];
                    _freeAudio = DeviceFreeFirst(candidates);
                    _rec?.AudioStepMatched(n + 1, step, detail, chosen.Track.Index, SpokenOf(chosen));
                    if (_rec is not null)
                    {
                        TraceAudioDevice(candidates, chosen);
                    }

                    return chosen;
                }

                _rec?.AudioStepSkipped(n + 1, step, detail, WithLanguageReasons(why));
            }

            var usable = _audio.Where(a => !Avoided(a)).ToList();
            var ordered = OrderAudio(usable.Count > 0 ? usable : _audio);
            var fallback = ordered[0];
            _freeAudio = DeviceFreeFirst(ordered);
            _rec?.AudioFallback(fallback.Track.Index, SpokenOf(fallback), onlyAvoided: usable.Count == 0);
            if (_rec is not null)
            {
                TraceAudioDevice(ordered, fallback);
            }

            return fallback;
        }

        // The track Jellyfin plays when Babelfin sets nothing: its own choice when known, else the file's default flag, else the first track.
        private ClassifiedTrack? VideoDefaultAudio()
        {
            if (_item.JellyfinAudioIndex is int j && _audio.FirstOrDefault(a => a.Track.Index == j) is { } jellyfin)
            {
                return FilterVideoAudio(jellyfin);
            }

            return FilterVideoAudio(_audio.FirstOrDefault(a => a.Track.IsDefault) ?? _audio.OrderBy(a => a.Track.Index).FirstOrDefault());
        }

        private ClassifiedTrack? FilterVideoAudio(ClassifiedTrack? chosen)
        {
            if (chosen is null || !Avoided(chosen) || Lang(chosen) is not { } language)
            {
                return chosen;
            }

            var pool = OrderAudio(_audio.Where(a => !Avoided(a) && Lang(a) is { } tag && _l.Match(language, tag) != MatchQuality.None));
            var replacement = pool.FirstOrDefault();
            if (replacement is not null)
            {
                _audioLeft = false;
                _videoDefaultPool = pool;
                _freeAudio = DeviceFreeFirst(pool);
            }

            return replacement ?? chosen;
        }

        private List<ClassifiedTrack> StepCandidates(AudioStep step, out StepSkip why, out LanguageTag? detail)
        {
            detail = null;
            switch (step.Kind)
            {
                case AudioStepKind.Language:
                    if (string.IsNullOrWhiteSpace(step.Language))
                    {
                        why = new StepSkip(StepSkipKind.NoLanguageSet);
                        return new List<ClassifiedTrack>();
                    }

                    var wanted = _l.Resolve(step.Language);
                    if (wanted is null)
                    {
                        _rec?.UnknownLanguage(LanguageField.AudioSteps, step.Language);
                        why = new StepSkip(StepSkipKind.Unrecognised, Text: step.Language);
                        return new List<ClassifiedTrack>();
                    }

                    return ByLanguage(wanted, step.TitleContains, out why);

                case AudioStepKind.OriginalLanguage:
                    if (_original is null)
                    {
                        why = new StepSkip(MetadataOriginalChoice ? StepSkipKind.MetadataHasNoOriginal : StepSkipKind.OriginalUnknown);
                        return new List<ClassifiedTrack>();
                    }

                    detail = _original;
                    return ByLanguage(_original, step.TitleContains, out why);

                case AudioStepKind.LibraryUsualOriginalLanguage:
                    if (_libraryUsual is null)
                    {
                        why = new StepSkip(StepSkipKind.NoLibraryUsual);
                        return new List<ClassifiedTrack>();
                    }

                    detail = _libraryUsual;
                    return ByLanguage(_libraryUsual, step.TitleContains, out why);

                case AudioStepKind.MyLanguages:
                    if (_understood.Count == 0)
                    {
                        why = new StepSkip(StepSkipKind.MyLanguagesEmpty);
                        return new List<ClassifiedTrack>();
                    }

                    foreach (var u in _understood)
                    {
                        var found = ByLanguage(u, null, out _);
                        if (found.Count > 0)
                        {
                            detail = u;
                            why = default;
                            return found;
                        }
                    }

                    // Each language's own reason is gathered only for the trace (WithLanguageReasons), so this path builds no list.
                    why = new StepSkip(StepSkipKind.NothingInMyLanguages);
                    return new List<ClassifiedTrack>();

                case AudioStepKind.FileDefault:
                    var defaults = _audio.Where(a => a.Track.IsDefault).ToList();
                    if (defaults.Count == 0)
                    {
                        why = new StepSkip(StepSkipKind.NoDefaultFlag);
                        return defaults;
                    }

                    var usableDefaults = defaults.Where(a => !Avoided(a)).ToList();
                    why = usableDefaults.Count == 0 ? new StepSkip(StepSkipKind.DefaultAvoided) : default;
                    return OrderAudio(usableDefaults);

                default:
                    var usable = _audio.Where(a => !Avoided(a)).OrderBy(a => a.Track.Index).Take(1).ToList();
                    why = usable.Count == 0 ? new StepSkip(StepSkipKind.OnlyAvoidedExist) : default;
                    return usable;
            }
        }

        // For the trace only: "nothing in My languages" with the reasons of its first three languages. ByLanguage is pure, so asking
        // again gives the reasons the step saw; the trace-off path never gets here.
        private StepSkip WithLanguageReasons(StepSkip why) => why.Kind == StepSkipKind.NothingInMyLanguages
            ? why with { Parts = _understood.Take(3).Select(LanguageReason).ToArray() }
            : why;

        private StepSkip LanguageReason(LanguageTag language)
        {
            ByLanguage(language, null, out var why);
            return why;
        }

        private List<ClassifiedTrack> ByLanguage(LanguageTag wanted, string? titleContains, out StepSkip why)
        {
            var inLanguage = _audio.Where(a => Lang(a) is { } tag && _l.Match(wanted, tag) != MatchQuality.None).ToList();
            if (inLanguage.Count == 0)
            {
                why = new StepSkip(StepSkipKind.NoTrack, wanted);
                return inLanguage;
            }

            if (!string.IsNullOrEmpty(titleContains))
            {
                inLanguage = inLanguage.Where(a => a.Track.Title?.Contains(titleContains, StringComparison.OrdinalIgnoreCase) == true).ToList();
                if (inLanguage.Count == 0)
                {
                    why = new StepSkip(StepSkipKind.NoTrackTitled, wanted, titleContains);
                    return inLanguage;
                }
            }

            var usable = inLanguage.Where(a => !Avoided(a)).ToList();
            if (usable.Count == 0)
            {
                why = new StepSkip(StepSkipKind.OnlyAvoided, wanted);
                return usable;
            }

            why = default;
            var exact = usable.Where(a => _l.Match(wanted, Lang(a)!) == MatchQuality.Exact).ToList();
            return OrderAudio(exact.Count > 0 ? exact : usable);
        }

        private bool DecideUnderstood(ClassifiedTrack? audio, out Understanding understanding)
        {
            if (audio is null)
            {
                understanding = Understanding.Unknown;
                var u = _p.UnknownAudioCountsAsUnderstood;
                _rec?.AudioUnknown(null, u);
                return u;
            }

            var i = audio.Track.Index;
            var tag = Lang(audio);
            if (tag is null)
            {
                understanding = Understanding.Unknown;
                var u = _p.UnknownAudioCountsAsUnderstood;
                _rec?.AudioUnknown(i, u);
                return u;
            }

            if (_understood.Any(u => _l.Match(u, tag) != MatchQuality.None))
            {
                understanding = Understanding.Understood;
                _rec?.AudioUnderstanding(i, SpokenOf(audio), understood: true);
                return true;
            }

            understanding = Understanding.NotUnderstood;
            _rec?.AudioUnderstanding(i, SpokenOf(audio), understood: false);
            return false;
        }

        // ---------- subtitles ----------
        // Whether Jellyfin already plays this audio, so its subtitle policy already had it as input: its own index is this track, or,
        // when that index may be the track an app played (Jellyfin remembers it for the person), a track of the same language and kind
        // with the same language label. The policy reads only that label, compared as written, so a track whose language is assumed or
        // written another way ("en" for "eng") may have given Jellyfin another subtitle.
        private bool JellyfinAudioInUse(ClassifiedTrack? audio)
        {
            if (audio?.Track.Index == _item.JellyfinAudioIndex)
            {
                return true;
            }

            return _item.JellyfinAudioMayBeAppsTrack && audio is not null
                && _audio.FirstOrDefault(a => a.Track.Index == _item.JellyfinAudioIndex) is { } jellyfin
                && SameLanguageAndKind(jellyfin, audio)
                && string.Equals(jellyfin.Track.Language, audio.Track.Language, StringComparison.OrdinalIgnoreCase);
        }

        private ClassifiedTrack? ChooseSubtitles(bool understood, ClassifiedTrack? audio, Understanding understanding, List<LanguageTag> wantedLanguages, out bool wanted)
        {
            var want = understood ? _p.WhenAudioUnderstood : _p.WhenAudioNotUnderstood;

            // The reason travels as an argument so the explanation names "Always show subtitles" only when that setting decided.
            var reason = understood ? WantReason.UnderstoodSetting : WantReason.NotUnderstoodSetting;
            if (_p.PrefersSdh && want != SubtitleWant.Full)
            {
                want = SubtitleWant.Full;
                reason = WantReason.AlwaysShowSubtitles;
            }

            wanted = want != SubtitleWant.Off && want != SubtitleWant.VideoDefault;
            _rec?.SubtitlesWanted(want, reason, understanding, SpokenOrNone(audio));

            if (_manual is not null && _manual.SubtitlesOff)
            {
                _rec?.SubtitlesManualOff();
                return null;
            }

            if (_manual?.Subtitle is { } remembered)
            {
                var best = _subs
                    .Select(t => (Track: t, Score: remembered.Score(t, _l)))
                    .Where(x => x.Score >= TrackDescriptor.MatchThreshold)
                    .OrderByDescending(x => x.Score)
                    .ThenBy(x => x.Track.Track.Index)
                    .FirstOrDefault();
                if (best.Track is not null)
                {
                    _rec?.SubtitleManual(best.Track, best.Score);
                    return best.Track;
                }

                _rec?.SubtitleManualNoMatch();
            }

            if (wanted || want == SubtitleWant.VideoDefault)
            {
                var burned = ResolveList(_item.BurnedInLanguages, LanguageField.BurnedIn);
                var hit = burned.FirstOrDefault(b => wantedLanguages.Any(w => _l.Match(w, b) != MatchQuality.None));
                if (hit is not null)
                {
                    _rec?.BurnedIn(hit);
                    return null;
                }
            }

            if (want == SubtitleWant.VideoDefault)
            {
                // Only a change of audio changes the input to Jellyfin's subtitle policy.
                // Selecting the audio already in use preserves the person's existing subtitle choice, including Off.
                // Without the person's policy (older callers), leave the existing choice alone.
                // The audio chosen without the app's limits decides: the app changes the audio only within one language, which is all the
                // policy reads, so the subtitles are the same with and without the app.
                var policyAudio = _freeAudio ?? audio;
                if (!_audioLeft && !JellyfinAudioInUse(policyAudio) && _item.JellyfinSubtitleMode is { } mode)
                {
                    var selected = VideoSubtitleSelector.Choose(_tracks, mode, _item.JellyfinSubtitleLanguage, policyAudio?.Track.Language, _item.JellyfinSubtitleLanguages);
                    var native = selected is int index ? _subs.FirstOrDefault(t => t.Track.Index == index) : null;
                    wanted = native is not null;
                    _rec?.SubtitlePolicyRecomputed(native);
                    return native;
                }

                _subtitlesLeft = true;
                _rec?.SubtitlesLeftToVideo(JellyfinShownSubtitle());
                return null;
            }

            if (!wanted)
            {
                // Only audio whose language is in My languages is named: unknown audio that merely counts as understood gets the plain sentence.
                _rec?.SubtitlesOff(understanding, SpokenOrNone(audio));
                return null;
            }

            foreach (var s in _subs.Where(s => s.Language is null
                && !(want == SubtitleWant.PartialOnly && s.Track.IsForced && s.SubtitleKind == SubtitleKind.Partial)))
            {
                _rec?.UnlabelledSubtitleIgnored(s.Track.Index);
            }

            var skipped = new HashSet<int>();
            (ClassifiedTrack Track, int Position, ClassifiedTrack? Displaced)? uncertainForced = null;
            for (var p = 0; p < wantedLanguages.Count; p++)
            {
                var language = wantedLanguages[p];
                var found = BestSubtitle(language, want, skipped, traceSkips: true, out var displaced);
                if (found is not null)
                {
                    // Search every requested language for full/SDH before using uncertain forced metadata.
                    if (want == SubtitleWant.Full && TrackClassifier.HasUncertainForcedCoverage(found))
                    {
                        uncertainForced ??= (found, p, displaced);
                        continue;
                    }

                    _rec?.SubtitleMatched(found, wantedLanguages, p);
                    if (displaced is not null)
                    {
                        _rec?.SubtitleDevice(found, displaced);
                    }

                    return found;
                }

                _rec?.NoUsableLanguage(language);
            }

            if (uncertainForced is { } deferred)
            {
                _rec?.SubtitleMatched(deferred.Track, wantedLanguages, deferred.Position);
                if (deferred.Displaced is not null)
                {
                    _rec?.SubtitleDevice(deferred.Track, deferred.Displaced);
                }

                return deferred.Track;
            }

            if (want == SubtitleWant.PartialOnly)
            {
                var unlabelledForcedTracks = _subs.Where(s => s.Language is null && s.Track.IsForced && s.SubtitleKind == SubtitleKind.Partial
                    && !(_p.Format == FormatPreference.TextOnly && s.Track.Format == SubtitleFormat.Image)).ToList();
                var unlabelledForced = RankUnlabelledForced(unlabelledForcedTracks, withDevice: true).FirstOrDefault();
                if (unlabelledForced is not null)
                {
                    _rec?.SubtitleFallback(unlabelledForced, wantedLanguages, SubtitleFallbackKind.UnlabelledForced);
                    if (_rec is not null && SubtitleDeviceKnown)
                    {
                        // For the trace only: the track the same list ranks first when the app's limits are left out.
                        var without = RankUnlabelledForced(unlabelledForcedTracks, withDevice: false).First();
                        if (without.Track.Index != unlabelledForced.Track.Index)
                        {
                            _rec.SubtitleDevice(unlabelledForced, without);
                        }
                    }

                    return unlabelledForced;
                }
            }

            _rec?.NothingFound(want, wantedLanguages);
            if (want != SubtitleWant.Full)
            {
                return null;
            }

            var fallback = Fallback(wantedLanguages);
            if (fallback is not null)
            {
                return fallback;
            }

            // Full subtitles were wanted and no labelled track fits, but a track of unknown language may be exactly what was wanted:
            // leave the subtitles to Jellyfin (its own default stands) rather than turning them off.
            var unlabelled = _subs.Count(s => s.Language is null);
            if (unlabelled > 0)
            {
                _subtitlesLeft = true;
                _subtitlesLeftUnlabelled = true;
                _rec?.UnlabelledLeftToVideo(unlabelled, wantedLanguages, JellyfinShownSubtitle());
            }

            return null;
        }

        private ClassifiedTrack? Fallback(List<LanguageTag> tried)
        {
            switch (_p.IfNothingMatches)
            {
                case WhenNothingMatches.PartialInMyLanguage:
                    foreach (var r in _reads)
                    {
                        var found = BestSubtitle(r, SubtitleWant.PartialOnly, new HashSet<int>(), traceSkips: false, out var displaced);
                        if (found is not null)
                        {
                            _rec?.SubtitleFallback(found, tried, SubtitleFallbackKind.PartialInReads);
                            if (displaced is not null)
                            {
                                _rec?.SubtitleDevice(found, displaced);
                            }

                            return found;
                        }
                    }

                    break;

                case WhenNothingMatches.FullInAnyBackupLanguage:
                    var backups = new List<LanguageTag>();
                    foreach (var tag in _reads.Concat(_understood))
                    {
                        if (!tried.Concat(backups).Any(t => string.Equals(t.Code, tag.Code, StringComparison.OrdinalIgnoreCase)))
                        {
                            backups.Add(tag);
                        }
                    }

                    (ClassifiedTrack Track, ClassifiedTrack? Displaced)? backupUncertain = null;
                    foreach (var b in backups)
                    {
                        var found = BestSubtitle(b, SubtitleWant.Full, new HashSet<int>(), traceSkips: false, out var displaced);
                        if (found is not null)
                        {
                            // Search every backup language for full/SDH before using uncertain forced metadata.
                            if (TrackClassifier.HasUncertainForcedCoverage(found))
                            {
                                backupUncertain ??= (found, displaced);
                                continue;
                            }

                            _rec?.SubtitleFallback(found, tried, SubtitleFallbackKind.FullInBackup);
                            if (displaced is not null)
                            {
                                _rec?.SubtitleDevice(found, displaced);
                            }

                            return found;
                        }
                    }

                    if (backupUncertain is { } backupDeferred)
                    {
                        _rec?.SubtitleFallback(backupDeferred.Track, tried, SubtitleFallbackKind.FullInBackup);
                        if (backupDeferred.Displaced is not null)
                        {
                            _rec?.SubtitleDevice(backupDeferred.Track, backupDeferred.Displaced);
                        }

                        return backupDeferred.Track;
                    }

                    break;

                default:
                    break;
            }

            return null;
        }

        // The code fixes the reason the trace gives. A track is traced once across the wanted languages; the fallback searches trace no skips.
        private void Skip(string code, ClassifiedTrack track, HashSet<int> skipped, bool traceSkips)
        {
            if (traceSkips && skipped.Add(track.Track.Index))
            {
                _rec?.SubtitleSkipped(code, track);
            }
        }

        // displaced: for the trace only, the track the same list ranks first without the app's limits when they changed the choice.
        private ClassifiedTrack? BestSubtitle(LanguageTag language, SubtitleWant want, HashSet<int> skipped, bool traceSkips, out ClassifiedTrack? displaced)
        {
            displaced = null;
            var eligible = new List<ClassifiedTrack>();
            foreach (var s in _subs)
            {
                if (s.Language is not { } tag || _l.Match(language, tag) == MatchQuality.None)
                {
                    continue;
                }

                if (want == SubtitleWant.Full && s.SubtitleKind == SubtitleKind.Partial && !TrackClassifier.HasUncertainForcedCoverage(s))
                {
                    Skip(TraceCodes.SubsSkippedPartial, s, skipped, traceSkips);
                }
                else if (want == SubtitleWant.PartialOnly && s.SubtitleKind != SubtitleKind.Partial)
                {
                    Skip(TraceCodes.SubsSkippedFull, s, skipped, traceSkips);
                }
                else if (_p.Format == FormatPreference.TextOnly && s.Track.Format == SubtitleFormat.Image)
                {
                    Skip(TraceCodes.SubsSkippedImage, s, skipped, traceSkips);
                }
                else
                {
                    eligible.Add(s);
                }
            }

            // Prefer identified full dialogue to uncertain forced metadata, including generic language matches.
            if (want == SubtitleWant.Full && eligible.Any(s => s.SubtitleKind != SubtitleKind.Partial))
            {
                eligible.RemoveAll(TrackClassifier.HasUncertainForcedCoverage);
            }

            if (want == SubtitleWant.Full && _sdh == Preference.Avoid && eligible.Any(s => s.SubtitleKind == SubtitleKind.Full))
            {
                foreach (var s in eligible.Where(s => s.SubtitleKind == SubtitleKind.Sdh))
                {
                    Skip(TraceCodes.SubsSkippedSdh, s, skipped, traceSkips);
                }

                eligible.RemoveAll(s => s.SubtitleKind == SubtitleKind.Sdh);
            }

            var best = RankSubtitles(eligible, language, withDevice: true).FirstOrDefault();
            if (_rec is not null && best is not null && SubtitleDeviceKnown)
            {
                var without = RankSubtitles(eligible, language, withDevice: false).First();
                if (without.Track.Index != best.Track.Index)
                {
                    displaced = without;
                }
            }

            return best;
        }

        // The app ranks below every stated preference: it decides only between tracks that match them equally.
        private IOrderedEnumerable<ClassifiedTrack> RankSubtitles(IEnumerable<ClassifiedTrack> eligible, LanguageTag language, bool withDevice)
        {
            Func<ClassifiedTrack, int> penalty = withDevice ? DevicePenalty : _ => 0;
            var ordered = eligible.OrderBy(s => _l.Match(language, s.Language!) == MatchQuality.Exact ? 0 : 1);

            // "No preference" for SDH: the format and embedded preferences decide between plain full and SDH; plain first only breaks a tie.
            ordered = _sdh == Preference.Neutral
                ? ordered.ThenBy(s => s.SubtitleKind == SubtitleKind.Partial ? 1 : 0).ThenBy(FormatRank).ThenBy(EmbeddedRank).ThenBy(penalty).ThenBy(KindRank)
                : ordered.ThenBy(KindRank).ThenBy(FormatRank).ThenBy(EmbeddedRank).ThenBy(penalty);
            return ordered
                .ThenBy(s => s.Track.IsDefault ? 0 : 1)
                .ThenBy(s => s.Track.Index);
        }

        // The partial-only fallback to forced tracks with no language tag, with the app below the format and embedded preferences.
        private IOrderedEnumerable<ClassifiedTrack> RankUnlabelledForced(IEnumerable<ClassifiedTrack> tracks, bool withDevice)
        {
            Func<ClassifiedTrack, int> penalty = withDevice ? DevicePenalty : _ => 0;
            return tracks.OrderBy(FormatRank).ThenBy(EmbeddedRank).ThenBy(penalty)
                .ThenBy(s => s.Track.IsDefault ? 0 : 1).ThenBy(s => s.Track.Index);
        }

        // Whether the app's subtitle limits are known at all; only then can they have changed a choice.
        private bool SubtitleDeviceKnown => _device.CanShowSubtitle is not null || !_device.SupportsTextSubtitles || !_device.SupportsImageSubtitles;

        private int DevicePenalty(ClassifiedTrack s) => _device.CanShowSubtitle is { } canShow
            ? (canShow(s.Track) ? 0 : 1)
            : ((s.Track.Format == SubtitleFormat.Image && !_device.SupportsImageSubtitles)
               || (s.Track.Format == SubtitleFormat.Text && !_device.SupportsTextSubtitles) ? 1 : 0);

        private int KindRank(ClassifiedTrack s) => s.SubtitleKind switch
        {
            SubtitleKind.Sdh => _sdh == Preference.Prefer ? 0 : 1,
            SubtitleKind.Full => _sdh == Preference.Prefer ? 1 : 0,
            _ => 2,
        };

        private int FormatRank(ClassifiedTrack s) => _p.Format == FormatPreference.Neutral
            ? 0
            : s.Track.Format switch
            {
                SubtitleFormat.Text => 0,
                SubtitleFormat.Image => 2,
                _ => 1,
            };

        private int EmbeddedRank(ClassifiedTrack s) => _p.Embedded switch
        {
            EmbeddedPreference.PreferEmbedded => s.Track.IsExternal ? 1 : 0,
            EmbeddedPreference.PreferExternal => s.Track.IsExternal ? 0 : 1,
            _ => 0,
        };
    }
}
