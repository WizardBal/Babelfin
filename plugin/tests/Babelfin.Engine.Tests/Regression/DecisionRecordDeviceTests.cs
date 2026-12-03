using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Library;
using MediaBrowser.Model.Dto;
using Xunit;
using static Babelfin.Engine.Tests.Selection.Fx;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// The two choices a decision can carry (the one made for the requesting app and the one made without its limits), how records
/// keep them, and the engine input built from a device probe's verdicts.
/// </summary>
public sealed class DecisionRecordDeviceTests
{
    private static readonly DateTime At = new(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void TheDecisionRecordedWithASourceObjectStaysWithThatObject()
    {
        var stats = new DecoratorStats(() => At);
        var user = Guid.NewGuid();
        var item = Guid.NewGuid();
        var first = new MediaSourceInfo { Id = "source" };
        var second = new MediaSourceInfo { Id = "source" };
        var forFirst = Record(new TrackDecision(1, -1, Array.Empty<string>()));
        var forSecond = Record(new TrackDecision(2, -1, Array.Empty<string>()));

        stats.Record(user, item, "source", forFirst, first);
        stats.Record(user, item, "source", forSecond, second);

        Assert.Same(forFirst, stats.DecisionFor(first));
        Assert.Same(forSecond, stats.DecisionFor(second));
        Assert.Same(forSecond, stats.GetDecision(user, item, "source"));
        Assert.Null(stats.DecisionFor(new MediaSourceInfo { Id = "source" }));

        // A record without a source object leaves the per-object decisions alone; a new one for the same object replaces it.
        var withoutObject = Record(new TrackDecision(3, -1, Array.Empty<string>()));
        stats.Record(user, item, "source", withoutObject);
        Assert.Same(forFirst, stats.DecisionFor(first));
        Assert.Same(withoutObject, stats.GetDecision(user, item, "source"));
        var again = Record(new TrackDecision(4, -1, Array.Empty<string>()));
        stats.Record(user, item, "source", again, first);
        Assert.Same(again, stats.DecisionFor(first));
        Assert.Same(forSecond, stats.DecisionFor(second));
    }

    [Fact]
    public void TheDeviceFreeViewShowsTheChoiceMadeWithoutTheAppsLimits()
    {
        var free = new TrackDecision(2, 3, new[] { "without the app" }, 2, -1);
        var device = new TrackDecision(1, 4, new[] { "for the app" }, 2, -1, DeviceFree: free);
        var record = new DecisionRecord(At, 2, -1, device, DecisionOutcome.Applied, At.AddMinutes(-1), 2, 3);

        var view = record.DeviceFreeView();

        Assert.Same(free, view.Decision);
        Assert.Equal(record with { Decision = free }, view);
        Assert.Equal(At, view.At);
        Assert.Equal(2, view.JellyfinAudioIndex);
        Assert.Equal(-1, view.JellyfinSubtitleIndex);
        Assert.Equal(DecisionOutcome.Applied, view.Outcome);
        Assert.Equal(At.AddMinutes(-1), view.PreviousServedAt);
        Assert.Equal(2, view.PreviousServedAudio);
        Assert.Equal(3, view.PreviousServedSubtitle);
        Assert.Same(device, record.Decision);

        var unchanged = Record(new TrackDecision(2, 3, Array.Empty<string>()));
        Assert.Same(unchanged, unchanged.DeviceFreeView());
        var passedThrough = new DecisionRecord(At, 1, -1, null, DecisionOutcome.PassedThrough);
        Assert.Same(passedThrough, passedThrough.DeviceFreeView());
    }

    [Fact]
    public void BaseIndicesAreTheDeviceFreeOnesWhenTheAppsLimitsChangedTheDecision()
    {
        var free = new TrackDecision(2, 3, Array.Empty<string>());
        var device = new TrackDecision(1, 4, Array.Empty<string>(), DeviceFree: free);
        Assert.Equal(1, device.AudioIndex);
        Assert.Equal(4, device.SubtitleIndex);
        Assert.Equal(2, device.BaseAudioIndex);
        Assert.Equal(3, device.BaseSubtitleIndex);
        Assert.True(device.DeviceChanged);

        var plain = new TrackDecision(1, 4, Array.Empty<string>());
        Assert.Null(plain.DeviceFree);
        Assert.Equal(1, plain.BaseAudioIndex);
        Assert.Equal(4, plain.BaseSubtitleIndex);
        Assert.False(plain.DeviceChanged);

        var left = new TrackDecision(1, null, Array.Empty<string>(), DeviceFree: new TrackDecision(2, null, Array.Empty<string>()));
        Assert.Equal(2, left.BaseAudioIndex);
        Assert.Null(left.BaseSubtitleIndex);
    }

    [Fact]
    public void AddingTheDeviceFreeChoiceKeepsTheAppsExplanation()
    {
        var free = new TrackDecision(2, -1, Array.Empty<string>(), Explanation: "without the app");
        var device = new TrackDecision(1, -1, Array.Empty<string>(), Explanation: "for the app") with { DeviceFree = free };
        Assert.Equal("for the app", device.Explanation);
        Assert.Equal("without the app", device.DeviceFree!.Explanation);
        Assert.Equal(1, device.AudioIndex);
    }

    [Fact]
    public void AProbeWithBothHalvesNeutralGivesNoCapabilities()
    {
        var probe = new DeviceProbe(null, null, new HashSet<int> { 3 }, Array.Empty<Exception>());
        Assert.Null(probe.ToCapabilities());
        Assert.Null(probe.WithoutAudio().ToCapabilities());
    }

    [Fact]
    public void ProbeVerdictsBecomeCapabilitiesKeyedByTheTrackIndex()
    {
        var probe = new DeviceProbe(new HashSet<int> { 1 }, new HashSet<int> { 4 }, new HashSet<int> { 3 }, Array.Empty<Exception>());

        var caps = probe.ToCapabilities();

        Assert.NotNull(caps);
        Assert.NotNull(caps!.CanDirectPlayAudio);
        Assert.NotNull(caps.CanShowSubtitle);
        Assert.True(caps.CanDirectPlayAudio!(Audio(1, "eng", codec: "aac", channels: 2)));
        Assert.True(caps.CanDirectPlayAudio(Audio(1, "jpn", codec: "truehd", channels: 8)));
        Assert.False(caps.CanDirectPlayAudio(Audio(2, "eng", codec: "aac", channels: 2)));
        Assert.True(caps.CanShowSubtitle!(Sub(4, "eng", format: SubtitleFormat.Text, codec: "subrip")));
        Assert.False(caps.CanShowSubtitle(Sub(3, "eng", format: SubtitleFormat.Image, codec: "pgssub")));
        Assert.True(caps.SupportsTextSubtitles);
        Assert.True(caps.SupportsImageSubtitles);
        Assert.False(caps.NotKnownYet);

        var audioOnly = new DeviceProbe(new HashSet<int> { 2 }, null, new HashSet<int>(), Array.Empty<Exception>()).ToCapabilities();
        Assert.NotNull(audioOnly);
        Assert.True(audioOnly!.CanDirectPlayAudio!(Audio(2, "eng")));
        Assert.Null(audioOnly.CanShowSubtitle);

        var subtitlesOnly = new DeviceProbe(null, new HashSet<int> { 5 }, new HashSet<int>(), Array.Empty<Exception>()).ToCapabilities();
        Assert.NotNull(subtitlesOnly);
        Assert.Null(subtitlesOnly!.CanDirectPlayAudio);
        Assert.True(subtitlesOnly.CanShowSubtitle!(Sub(5, "eng")));
        Assert.False(subtitlesOnly.CanShowSubtitle(Sub(6, "eng")));
    }

    [Fact]
    public void WithoutAudioKeepsTheSubtitleHalf()
    {
        var playable = new HashSet<int> { 1 };
        var showable = new HashSet<int> { 4 };
        var burnIn = new HashSet<int> { 3 };
        var failures = new Exception[] { new MissingMethodException("gone") };
        var probe = new DeviceProbe(playable, showable, burnIn, failures);

        var subtitlesOnly = probe.WithoutAudio();

        Assert.Null(subtitlesOnly.PlayableAudio);
        Assert.Same(showable, subtitlesOnly.ShowableSubtitles);
        Assert.Same(burnIn, subtitlesOnly.BurnInSubtitles);
        Assert.Same(failures, subtitlesOnly.Failures);
        Assert.Same(playable, probe.PlayableAudio);

        var caps = subtitlesOnly.ToCapabilities();
        Assert.NotNull(caps);
        Assert.Null(caps!.CanDirectPlayAudio);
        Assert.True(caps.CanShowSubtitle!(Sub(4, "eng")));
        Assert.False(caps.CanShowSubtitle(Sub(3, "eng")));

        var audioOnly = new DeviceProbe(playable, null, burnIn, failures);
        Assert.Null(audioOnly.WithoutAudio().ToCapabilities());
    }

    private static DecisionRecord Record(TrackDecision decision) => new(At, 2, -1, decision, DecisionOutcome.Applied);
}
