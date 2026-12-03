using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using MediaBrowser.Model.Globalization;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Web;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Decisions;

/// <summary>
/// The real track decider: resolves the person's profile for the item (cached), maps the
/// source's streams and asks the selection engine. Returns null (Jellyfin's choice stands) when Babelfin is off on the server or for the person.
/// A subtitle index of -1 means "subtitles off"; a null audio index (no audio tracks) keeps Jellyfin's. Subtitles left to the video keep
/// Jellyfin's subtitle index too, including when full subtitles were wanted, no labelled track matched and some tracks have no language.
/// </summary>
/// <remarks>
/// Inside a PlaybackInfo request whose app sent (or registered) a device profile, and with the server's PreferPlayableTracks on, the
/// engine also learns which tracks that app can play without converting; the decision is then the one for the app, carrying the
/// device-free one in <see cref="TrackDecision.DeviceFree"/> when the two differ. Without a profile, with a probe that cannot tell, or
/// with the switch off, the decision is exactly the device-free one.
/// </remarks>
public sealed class EngineTrackDecider : ITrackDecider
{
    private const string ProbeMember = "Jellyfin's device-profile helpers";

    private readonly IProfileResolver _resolver;
    private readonly ILocalizationManager? _localization;
    private readonly ILogger<EngineTrackDecider> _logger;
    private readonly DecoratorStats? _stats;

    // Not static: the decider is a singleton on the server, and each test builds its own.
    private int _probeFailureWarned;

    /// <summary>Initializes a new instance of the <see cref="EngineTrackDecider"/> class.</summary>
    /// <param name="resolver">The profile resolver.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="localization">Jellyfin's localization (subtitle language spellings), or null.</param>
    /// <param name="stats">Babelfin's counters (receives a missing device-profile member as a contract problem), or null.</param>
    public EngineTrackDecider(IProfileResolver resolver, ILogger<EngineTrackDecider> logger, ILocalizationManager? localization = null, DecoratorStats? stats = null)
    {
        _localization = localization;
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _stats = stats;
    }

    /// <summary>Gets the capability probe (a seam for tests; the server uses <see cref="DeviceCapabilityProbe.Probe"/>).</summary>
    internal Func<DeviceProfile, MediaSourceInfo, PlaybackLimits, DeviceProbe?> Probe { get; init; } = DeviceCapabilityProbe.Probe;

    // Same normalization as Jellyfin 12.2 MediaSourceManager: region names stay exact;
    // otherwise every three-letter spelling is passed to the native subtitle policy.
    internal IReadOnlyList<string> NormalizeSubtitleLanguages(string? language)
    {
        if (string.IsNullOrEmpty(language)) return Array.Empty<string>();
        var culture = _localization?.FindLanguageInfo(language);
        return culture is null ? new[] { language }
            : culture.Name.Contains('-', StringComparison.OrdinalIgnoreCase) ? new[] { culture.Name } : culture.ThreeLetterISOLanguageNames;
    }

    /// <inheritdoc />
    public TrackDecision? Decide(BaseItem item, MediaSourceInfo source, User user)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(user);
        if (Plugin.Instance?.Configuration is { Enabled: false })
        {
            return null;
        }

        var result = _resolver.Resolve(user, item);
        if (!result.PersonEnabled)
        {
            return null;
        }

        var config = Plugin.Instance?.Configuration;
        var tracks = StreamMapper.Map(source.MediaStreams, source.Path);

        // With the switch on, Jellyfin's own remembered audio (when the person keeps it) may be the track an app played; every run below
        // gets the same facts, so every view of this person agrees.
        var facts = new ItemFacts(
            result.Context.OriginalLanguage,
            result.LibraryUsualOriginalLanguage,
            result.BurnedInLanguages,
            result.Context.Kind == ContentKind.Episode,
            source.DefaultAudioStreamIndex,
            source.DefaultSubtitleStreamIndex,
            user.SubtitleMode.ToString(),
            user.SubtitleLanguagePreference,
            NormalizeSubtitleLanguages(user.SubtitleLanguagePreference),
            config is { PreferPlayableTracks: true } && user.RememberAudioSelections);

        if (config is not { PreferPlayableTracks: true })
        {
            // No plugin instance (tests) or the switch off: exactly today.
            return Today(tracks, facts, result, source, item, null);
        }

        if (!PlaybackDevice.TryGet(item.Id, source.Id, out var profile, out var limits))
        {
            // A device-free view (item pages, lists, Check a title, Explain): the app is checked when playback starts.
            return Today(tracks, facts, result, source, item, DeviceCapabilities.NotKnown);
        }

        var probe = profile is null ? null : SafeProbe(profile, source, limits);
        var caps = probe?.ToCapabilities();
        if (caps is null)
        {
            // A playback request without a profile, a probe that cannot tell, or a probe failure: exactly today.
            return Today(tracks, facts, result, source, item, null);
        }

        var selector = EngineServices.Current.Selector;
        var aware = selector.Decide(tracks, facts, result.Profile, caps, result.Manual, includeTrace: false, sourceId: source.Id);

        // A subtitle that must be burned in makes the whole file convert: the audio choice cannot avoid it.
        if (caps.CanDirectPlayAudio is not null && aware.SubtitleIndex is int s && s >= 0 && probe!.BurnInSubtitles.Contains(s))
        {
            caps = probe.WithoutAudio().ToCapabilities();
            if (caps is null)
            {
                return Today(tracks, facts, result, source, item, null);
            }

            aware = selector.Decide(tracks, facts, result.Profile, caps, result.Manual, includeTrace: false, sourceId: source.Id);
        }

        var free = selector.Decide(tracks, facts, result.Profile, DeviceCapabilities.NotKnown, result.Manual, includeTrace: false, sourceId: source.Id);
        if (aware.AudioLeftToVideo != free.AudioLeftToVideo
            || aware.SubtitlesLeftToVideo != free.SubtitlesLeftToVideo
            || aware.SubtitlesLeftUnlabelled != free.SubtitlesLeftUnlabelled
            || aware.SubtitlesWanted != free.SubtitlesWanted
            || aware.AudioUnderstood != free.AudioUnderstood)
        {
            // Never expected: the engine keeps the app's limits to tracks of the device-free choice's language and kind.
            _logger.LogDebug("[Babelfin] {Item} ({SourceId}): the app's limits changed more than a track; choosing without them", item.Name, source.Id);
            return Today(tracks, facts, result, source, item, null);
        }

        // Both tracks left to the video does not depend on the app (checked just above).
        if (aware.AudioLeftToVideo && aware.SubtitlesLeftToVideo)
        {
            return null;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "[Babelfin] {Item} ({SourceId}): audio {Audio}, subtitles {Subtitle}",
                item.Name,
                source.Id,
                aware.AudioIndex,
                aware.SubtitleIndex ?? -1);
        }

        var d = Build(aware, source);
        var c = Build(free, source);
        if (d.AudioIndex == c.AudioIndex && d.SubtitleIndex == c.SubtitleIndex)
        {
            return d;
        }

        _logger.LogDebug(
            "[Babelfin] {Item} ({SourceId}): without the app's limits audio {FreeAudio}, subtitles {FreeSubtitle}",
            item.Name,
            source.Id,
            c.AudioIndex,
            c.SubtitleIndex ?? -1);
        return d with { DeviceFree = c };
    }

    // The single engine run every decision without a usable device profile takes.
    private TrackDecision? Today(IReadOnlyList<Track> tracks, ItemFacts facts, ResolvedProfileResult result, MediaSourceInfo source, BaseItem item, DeviceCapabilities? input)
    {
        var decision = EngineServices.Current.Selector.Decide(tracks, facts, result.Profile, device: input, result.Manual, includeTrace: false, sourceId: source.Id);

        // Both tracks left to the video: Babelfin has nothing to say, so Jellyfin's behaviour stands everywhere (no chip, no replacing,
        // no correction after start).
        if (decision.AudioLeftToVideo && decision.SubtitlesLeftToVideo)
        {
            return null;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "[Babelfin] {Item} ({SourceId}): audio {Audio}, subtitles {Subtitle}",
                item.Name,
                source.Id,
                decision.AudioIndex,
                decision.SubtitleIndex ?? -1);
        }

        return Build(decision, source);
    }

    // A track left to the video is "not set" (null): the media source keeps Jellyfin's index for it.
    private static TrackDecision Build(Decision decision, MediaSourceInfo source)
        => new TrackDecision(
            decision.AudioLeftToVideo ? null : decision.AudioIndex,
            decision.SubtitlesLeftToVideo ? null : decision.SubtitleIndex ?? -1,
            new DeferredTextTrace(decision.Trace),
            source.DefaultAudioStreamIndex,
            source.DefaultSubtitleStreamIndex,
            null, // The TrackDecision getter builds the explanation only for diagnostics.
            decision,
            decision.SubtitlesLeftToVideo && decision.SubtitlesLeftUnlabelled);

    // The probe binds Jellyfin's device-profile members when it is compiled; kept apart so a member a later Jellyfin removed throws
    // at this call's try instead of failing the decision.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private DeviceProbe? SafeProbe(DeviceProfile profile, MediaSourceInfo source, PlaybackLimits limits)
    {
        DeviceProbe? probe;
        try
        {
            probe = Probe(profile, source, limits);
        }
        catch (Exception ex)
        {
            Report(ex);
            return null;
        }

        if (probe?.Failures is { } failures)
        {
            foreach (var failure in failures)
            {
                Report(failure);
            }
        }

        return probe;
    }

    // A missing Jellyfin member is a contract problem, listed and logged once (the listing is the once-guard, as for the startup
    // probe); any other failure is logged once per decider.
    private void Report(Exception ex)
    {
        if (ex is MissingMethodException or MissingMemberException or TypeLoadException or TypeInitializationException)
        {
            var added = _stats?.AddContractProblem(ContractProbe.Describe(ProbeMember, DeviceCapabilityProbe.Feature));
            if (added == true || (_stats is null && Interlocked.Exchange(ref _probeFailureWarned, 1) == 0))
            {
                _logger.LogWarning(ex, "[Babelfin] Jellyfin no longer has {Member}; {Feature} is off until Babelfin is updated", ProbeMember, DeviceCapabilityProbe.Feature);
            }

            return;
        }

        if (Interlocked.Exchange(ref _probeFailureWarned, 1) == 0)
        {
            _logger.LogWarning(ex, "[Babelfin] Couldn't read the app's playback profile; tracks are chosen without it");
        }
    }
}
