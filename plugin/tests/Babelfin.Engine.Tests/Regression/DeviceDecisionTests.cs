using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Web;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using Xunit;
using static Babelfin.Engine.Tests.Selection.Fx;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// The real decider with the app's device profile: when it decides for the app (a PlaybackInfo scope with a profile and a probe that
/// can tell), when it decides exactly as without one, and how a failing probe is reported. The probe is a seam with fixed verdicts.
/// </summary>
[Collection(ProcessGlobalsCollection.Name)]
public sealed class DeviceDecisionTests : IDisposable
{
    private const string Member = "Jellyfin's device-profile helpers";

    private static readonly FieldInfo PluginInstance = typeof(Plugin).GetField("<Instance>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!;

    // Two English tracks: without the app, the eight-channel TrueHD wins on channels; an app that plays only the AAC gets the AAC.
    private static readonly Track[] TwoEnglish = { Audio(1, "eng", codec: "aac", channels: 2), Audio(2, "eng", codec: "truehd", channels: 8) };

    private static readonly ResolvedProfile English = Starter("en").Chain(Lang("en"));

    private readonly LocalStorageTestHost _host = new();
    private readonly DecoratorStats _stats = new();
    private readonly StorageTestLogger<EngineTrackDecider> _log = new();
    private readonly User _user = ApiSafetyHost.Person();
    private readonly Movie _item = new() { Id = Guid.NewGuid(), Name = "Device decision fixture" };
    private readonly List<(DeviceProfile Profile, MediaSourceInfo Source, PlaybackLimits Limits)> _probed = new();
    private Plugin? _plugin;

    public void Dispose() => _host.Dispose();

    [Fact]
    public void TheSwitchOffDecidesAsWithoutAPluginAndNeverProbes()
    {
        var decider = Decider(English, Playable(1));
        using var scope = PlaybackDevice.Open(new DeviceProfile { Name = "app" }, PlaybackLimits.None, _item.Id, null);

        PluginInstance.SetValue(null, null);
        var withoutPlugin = Decide(decider, TwoEnglish)!;
        Assert.Equal(2, withoutPlugin.AudioIndex);

        UsePlugin(preferPlayableTracks: false);
        Same(withoutPlugin, Decide(decider, TwoEnglish));
        Assert.Empty(_probed);
    }

    [Fact]
    public void AProfileWithAPlayableTrackChoosesItAndKeepsTheDeviceFreeChoice()
    {
        UsePlugin(preferPlayableTracks: true);
        var decider = Decider(English, Playable(1));
        var app = new DeviceProfile { Name = "app" };
        var limits = new PlaybackLimits(false, 20_000_000);

        TrackDecision decision;
        using (PlaybackDevice.Open(app, limits, _item.Id, "source"))
        {
            decision = Decide(decider, TwoEnglish)!;
        }

        Assert.Equal(1, decision.AudioIndex);
        Assert.Equal(-1, decision.SubtitleIndex);
        Assert.NotNull(decision.DeviceFree);
        Assert.Equal(2, decision.DeviceFree!.AudioIndex);
        Assert.Equal(2, decision.BaseAudioIndex);
        Assert.Equal(-1, decision.BaseSubtitleIndex);
        Assert.True(decision.DeviceChanged);
        var probed = Assert.Single(_probed);
        Assert.Same(app, probed.Profile);
        Assert.Equal("source", probed.Source.Id);
        Assert.Equal(limits, probed.Limits);
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Debug && e.Message == "[Babelfin] Device decision fixture (source): without the app's limits audio 2, subtitles -1");
    }

    [Theory]
    [InlineData("no profile")]
    [InlineData("no verdicts")]
    [InlineData("neutral verdicts")]
    public void WithoutAProfileOrVerdictsTheDecisionIsTheOneWithTheSwitchOff(string kind)
    {
        UsePlugin(preferPlayableTracks: false);
        var decider = Decider(English, kind == "neutral verdicts" ? Verdicts(null) : (_, _, _) => null);
        var switchedOff = Decide(decider, TwoEnglish)!;
        _plugin!.Configuration.PreferPlayableTracks = true;

        TrackDecision? decision;
        using (PlaybackDevice.Open(kind == "no profile" ? null : new DeviceProfile { Name = "app" }, PlaybackLimits.None, _item.Id, null))
        {
            decision = Decide(decider, TwoEnglish);
        }

        Same(switchedOff, decision);
        Assert.Equal(kind == "no profile" ? 0 : 1, _probed.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASubtitleThatMustBeBurnedInLeavesTheAudioDeviceFree(bool subtitleVerdicts)
    {
        UsePlugin(preferPlayableTracks: true);
        var tracks = new[] { Audio(1, "jpn", codec: "aac", channels: 2), Audio(2, "jpn", codec: "truehd", channels: 8), Sub(3, "eng", codec: "subrip") };
        var profile = Starter("en").Chain(Lang("ja"));
        IReadOnlySet<int>? showable = subtitleVerdicts ? new HashSet<int> { 3 } : null;
        var burning = Decider(profile, (_, _, _) => new DeviceProbe(new HashSet<int> { 1 }, showable, new HashSet<int> { 3 }, Array.Empty<Exception>()));
        var showing = Decider(profile, (_, _, _) => new DeviceProbe(new HashSet<int> { 1 }, showable, new HashSet<int>(), Array.Empty<Exception>()));

        TrackDecision burned, shown;
        using (PlaybackDevice.Open(new DeviceProfile { Name = "app" }, PlaybackLimits.None, _item.Id, null))
        {
            burned = Decide(burning, tracks)!;
            shown = Decide(showing, tracks)!;
        }

        // Without a burn-in the app's limits pick the AAC; with the chosen subtitle burned in the file converts anyway.
        Assert.Equal(1, shown.AudioIndex);
        Assert.Equal(3, shown.SubtitleIndex);
        Assert.Equal(2, burned.AudioIndex);
        Assert.Equal(3, burned.SubtitleIndex);
        Assert.Null(burned.DeviceFree);
        Assert.False(burned.DeviceChanged);
    }

    [Theory]
    [InlineData("missing method")]
    [InlineData("type initialization")]
    public void AMissingJellyfinMemberIsOneContractProblemAndOneWarning(string failure)
    {
        UsePlugin(preferPlayableTracks: false);
        Exception thrown = failure == "missing method"
            ? new MissingMethodException("MediaBrowser.Model.Dlna.StreamBuilder", "GetSubtitleProfile")
            : new TypeInitializationException("Jellyfin.Plugin.Babelfin.Decisions.NoTranscoderSupport", new InvalidOperationException("Test failure"));
        var decider = Decider(English, (_, _, _) => throw thrown);
        var switchedOff = Decide(decider, TwoEnglish)!;
        _plugin!.Configuration.PreferPlayableTracks = true;

        using (PlaybackDevice.Open(new DeviceProfile { Name = "app" }, PlaybackLimits.None, _item.Id, null))
        {
            Same(switchedOff, Decide(decider, TwoEnglish));
            Same(switchedOff, Decide(decider, TwoEnglish));
        }

        Assert.Equal(2, _probed.Count);
        Assert.Equal(new[] { ContractProbe.Describe(Member, DeviceCapabilityProbe.Feature) }, _stats.ContractProblems);
        var warning = Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Same(thrown, warning.Error);
        Assert.Equal($"[Babelfin] Jellyfin no longer has {Member}; {DeviceCapabilityProbe.Feature} is off until Babelfin is updated", warning.Message);
    }

    [Fact]
    public void AnyOtherProbeFailureIsOneWarningAndNoContractProblem()
    {
        UsePlugin(preferPlayableTracks: false);
        var thrown = new InvalidOperationException("Test probe failure");
        var decider = Decider(English, (_, _, _) => throw thrown);
        var switchedOff = Decide(decider, TwoEnglish)!;
        _plugin!.Configuration.PreferPlayableTracks = true;

        using (PlaybackDevice.Open(new DeviceProfile { Name = "app" }, PlaybackLimits.None, _item.Id, null))
        {
            Same(switchedOff, Decide(decider, TwoEnglish));
            Same(switchedOff, Decide(decider, TwoEnglish));
        }

        Assert.Equal(2, _probed.Count);
        Assert.Empty(_stats.ContractProblems);
        var warning = Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Same(thrown, warning.Error);
        Assert.Equal("[Babelfin] Couldn't read the app's playback profile; tracks are chosen without it", warning.Message);
    }

    [Fact]
    public void AFailedHalfIsAContractProblemWhileTheOtherHalfStillApplies()
    {
        UsePlugin(preferPlayableTracks: true);
        var failed = new MissingMethodException("MediaBrowser.Model.Dlna.StreamBuilder", "GetSubtitleProfile");
        var decider = Decider(English, (_, _, _) => new DeviceProbe(new HashSet<int> { 1 }, null, new HashSet<int>(), new Exception[] { failed }));

        TrackDecision decision;
        using (PlaybackDevice.Open(new DeviceProfile { Name = "app" }, PlaybackLimits.None, _item.Id, null))
        {
            decision = Decide(decider, TwoEnglish)!;
        }

        Assert.Equal(1, decision.AudioIndex);
        Assert.Equal(2, decision.DeviceFree?.AudioIndex);
        Assert.Equal(new[] { ContractProbe.Describe(Member, DeviceCapabilityProbe.Feature) }, _stats.ContractProblems);
        Assert.Same(failed, Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning).Error);
    }

    [Theory]
    [InlineData("another item")]
    [InlineData("another source")]
    public void AScopeForAnotherItemOrSourceDoesNotApply(string other)
    {
        UsePlugin(preferPlayableTracks: false);
        var decider = Decider(English, Playable(1));
        var switchedOff = Decide(decider, TwoEnglish)!;
        _plugin!.Configuration.PreferPlayableTracks = true;
        var withoutScope = Decide(decider, TwoEnglish)!;

        TrackDecision? alone, nested;
        using (Elsewhere(other))
        {
            alone = Decide(decider, TwoEnglish);
        }

        using (PlaybackDevice.Open(null, PlaybackLimits.None, null, null))
        using (Elsewhere(other))
        {
            nested = Decide(decider, TwoEnglish);
        }

        // Alone, the lookup is a device-free view, as with no scope at all; inside a playback request it is today's decision. The
        // two tracks tie before the app's limits, so only the device-free view notes that the app is checked when playback starts.
        Same(withoutScope, alone);
        Same(switchedOff, nested);
        Assert.Equal(2, alone!.AudioIndex);
        Assert.Contains(alone.Engine!.Trace, l => l.Code == TraceCodes.AudioTieBreakDeviceUnchecked);
        Assert.DoesNotContain(nested!.Engine!.Trace, l => l.Code == TraceCodes.AudioTieBreakDeviceUnchecked);
        Assert.Empty(_probed);
    }

    [Fact]
    public void JellyfinsRememberedAudioMayBeTheAppsTrackOnlyWithTheSwitchOnAndThePersonsRememberSetting()
    {
        // English is understood, so the subtitles are the video's default. Jellyfin's audio (the source's default) is the AAC track an
        // app played; without the app the TrueHD track wins on channels.
        var tracks = TwoEnglish.Append(Sub(3, "eng", codec: "subrip")).ToArray();
        var decider = Decider(English with { WhenAudioUnderstood = SubtitleWant.VideoDefault }, Playable(1));

        UsePlugin(preferPlayableTracks: true);
        _user.RememberAudioSelections = true;
        var view = Decide(decider, tracks)!;
        TrackDecision forApp;
        using (PlaybackDevice.Open(new DeviceProfile { Name = "app" }, PlaybackLimits.None, _item.Id, null))
        {
            forApp = Decide(decider, tracks)!;
        }

        // The switch on and the person's Jellyfin setting to remember audio on: the AAC track there is the English audio already in use,
        // for the device-free view and for both runs inside the app's scope.
        Assert.Equal(2, view.AudioIndex);
        LeftToTheVideo(view);
        Assert.Equal(1, forApp.AudioIndex);
        LeftToTheVideo(forApp);
        Assert.Equal(2, forApp.DeviceFree?.AudioIndex);
        LeftToTheVideo(forApp.DeviceFree!);

        // The person's setting off, the switch off, or no plugin: Jellyfin's policy is recalculated for the TrueHD track, as before.
        _user.RememberAudioSelections = false;
        Recalculated(Decide(decider, tracks));
        _user.RememberAudioSelections = true;
        _plugin!.Configuration.PreferPlayableTracks = false;
        Recalculated(Decide(decider, tracks));
        PluginInstance.SetValue(null, null);
        Recalculated(Decide(decider, tracks));
    }

    private static void LeftToTheVideo(TrackDecision decision)
    {
        Assert.Null(decision.SubtitleIndex);
        Assert.True(decision.Engine!.SubtitlesLeftToVideo);
        var line = Assert.Single(decision.Engine.Trace, l => l.Code == TraceCodes.SubsVideoDefault);
        Assert.False(line.Args?.ContainsKey("recomputed") ?? false);
    }

    private static void Recalculated(TrackDecision? decision)
    {
        Assert.NotNull(decision);
        Assert.Equal(2, decision!.AudioIndex);
        Assert.Equal(-1, decision.SubtitleIndex);
        Assert.False(decision.Engine!.SubtitlesLeftToVideo);
        Assert.Equal("true", Assert.Single(decision.Engine.Trace, l => l.Code == TraceCodes.SubsVideoDefault).Args!["recomputed"]);
    }

    private PlaybackDevice.Scope Elsewhere(string other) => other == "another item"
        ? PlaybackDevice.Open(new DeviceProfile { Name = "app" }, PlaybackLimits.None, Guid.NewGuid(), null)
        : PlaybackDevice.Open(new DeviceProfile { Name = "app" }, PlaybackLimits.None, _item.Id, "another-source");

    private static Func<DeviceProfile, MediaSourceInfo, PlaybackLimits, DeviceProbe?> Playable(params int[] audio)
        => Verdicts(new HashSet<int>(audio));

    private static Func<DeviceProfile, MediaSourceInfo, PlaybackLimits, DeviceProbe?> Verdicts(IReadOnlySet<int>? audio)
        => (_, _, _) => new DeviceProbe(audio, null, new HashSet<int>(), Array.Empty<Exception>());

    private static void Same(TrackDecision expected, TrackDecision? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.AudioIndex, actual!.AudioIndex);
        Assert.Equal(expected.SubtitleIndex, actual.SubtitleIndex);
        Assert.Equal(expected.Trace.ToArray(), actual.Trace.ToArray());
        Assert.Equal(expected.Explanation, actual.Explanation);
        Assert.Null(actual.DeviceFree);
    }

    private void UsePlugin(bool preferPlayableTracks)
        => _plugin = _host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion, PreferPlayableTracks = preferPlayableTracks });

    private EngineTrackDecider Decider(ResolvedProfile profile, Func<DeviceProfile, MediaSourceInfo, PlaybackLimits, DeviceProbe?> probe)
    {
        var resolved = Ctx.Resolve(Ctx.Person(), null, Ctx.Movie(original: "ja")) with { Profile = profile };
        var resolver = CallProxy.Create<IProfileResolver>((method, _) => method.Name == "Resolve" ? resolved : null).Proxy;
        return new EngineTrackDecider(resolver, _log, null, _stats)
        {
            Probe = (device, source, limits) =>
            {
                lock (_probed)
                {
                    _probed.Add((device, source, limits));
                }

                return probe(device, source, limits);
            },
        };
    }

    private TrackDecision? Decide(EngineTrackDecider decider, IReadOnlyList<Track> tracks)
    {
        var source = new MediaSourceInfo
        {
            Id = "source", Path = @"C:\media\device-decision.mkv", DefaultAudioStreamIndex = 1, DefaultSubtitleStreamIndex = -1,
            MediaStreams = tracks.Select(t => new MediaStream
            {
                Index = t.Index, Language = t.Language, Title = t.Title, Codec = t.Codec, Channels = t.Channels,
                Type = t.Type == TrackType.Audio ? MediaStreamType.Audio : MediaStreamType.Subtitle,
                IsDefault = t.IsDefault, IsForced = t.IsForced,
            }).ToList(),
        };
        return decider.Decide(_item, source, _user);
    }
}
