using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Languages;

namespace Jellyfin.Plugin.Babelfin.Engine.Selection;

public sealed partial class TrackSelector
{
    private sealed partial class Run
    {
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

    }
}
