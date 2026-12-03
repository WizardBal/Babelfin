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
