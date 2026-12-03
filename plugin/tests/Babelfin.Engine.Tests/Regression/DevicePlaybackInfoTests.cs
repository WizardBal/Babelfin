using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin;
using Jellyfin.Plugin.Babelfin.Admin;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Playback;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Web;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Babelfin.Engine.Tests.Selection.Fx;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// A PlaybackInfo request carrying the app's device profile: the filter, the action it wraps, compatibility mode, correction after
/// start and the device-free views. The decider answers 1 (the track this app can play) when a device profile applies to the source it
/// decides and the request allows direct play, and 2 (the choice without the app's limits) otherwise.
/// </summary>
[Collection(ProcessGlobalsCollection.Name)]
public sealed class DevicePlaybackInfoTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc);
    private const string RewriteEnding = ", a track this app can play without converting";
    private readonly LocalStorageTestHost _host = new();
    private Plugin? _plugin;

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task AnIndexlessRequestWithAProfileRegistersAndPlaysTheAppsTrack()
    {
        var fixture = Create();
        // The test method never sees a value the filter set in its own async flow, so the end of the request is checked by work
        // the action started, which shares the action's context, once the filter has returned.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? started = null;
        fixture.InsideAction = () => started = Task.Run(async () =>
        {
            await release.Task;
            return PlaybackDevice.TryGet(fixture.Item.Id, "source", out _, out _);
        });

        await fixture.Request(new Ask());
        release.SetResult();

        var play = fixture.Registry.Get("session")!;
        Assert.Equal(1, play.ExpectedAudio);
        Assert.Equal(1, play.ChoiceAudio);
        Assert.Equal(new[] { ("source", (int?)1) }, fixture.ActionSaw);
        Assert.False(await started!);
    }

    [Fact]
    public async Task ARequestNamingTheDeviceFreeTrackIsRewrittenToTheAppsTrack()
    {
        var fixture = Create();

        var context = await fixture.Request(new Ask(Audio: 2));

        Assert.Equal(1, context.ActionArguments["audioStreamIndex"]);
        Assert.Equal(1, Dto(context).AudioStreamIndex);
        var play = fixture.Registry.Get("session")!;
        Assert.False(play.Trusted);
        Assert.False(play.ManualChanged);
        Assert.Equal(1, play.ExpectedAudio);
        Assert.DoesNotContain(fixture.Activity.Entries, e => e.Kind == ActivityKinds.ManualTrusted);
        Assert.Equal(new[] { ("source", (int?)1) }, fixture.ActionSaw);
        var line = Assert.Single(fixture.Log.Entries, e => e.Message.EndsWith(RewriteEnding, StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.StartsWith("[Babelfin] PlaybackInfo for Episode from Jellyfin Web (ReplaceOnAutoplay): audio 2→1, subs ", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATrustedAppNamingTheAppsTrackIsKeptAsItIs()
    {
        var fixture = Create();

        var context = await fixture.Request(new Ask(Client: "Swiftfin", Audio: 1));

        Assert.False(context.ActionArguments.ContainsKey("audioStreamIndex"));
        Assert.Equal(1, Dto(context).AudioStreamIndex);
        var play = fixture.Registry.Get("session-Swiftfin")!;
        Assert.Equal(1, play.ExpectedAudio);
        Assert.False(play.Trusted);
        Assert.False(play.ManualChanged);
        Assert.Empty(fixture.Activity.Entries);
        Assert.Empty(fixture.Store.TryGet(fixture.User.Id)!.Overrides);
        Assert.DoesNotContain(fixture.Log.Entries, e => e.Message.EndsWith(RewriteEnding, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARepeatDuringPlayNamingTheDeviceFreeTrackIsAHeldManualChange()
    {
        var fixture = Create();
        await fixture.Request(new Ask());
        fixture.Report(1, null);

        var context = await fixture.Request(new Ask(Audio: 2));

        var play = fixture.Registry.Get("session")!;
        Assert.True(play.ManualChanged);
        Assert.True(play.ManualAudioChanged);
        Assert.Equal(2, play.ExpectedAudio);
        Assert.NotNull(play.PendingAudio);
        Assert.Empty(fixture.Store.TryGet(fixture.User.Id)!.Overrides);
        Assert.False(context.ActionArguments.ContainsKey("audioStreamIndex"));
        Assert.Contains(fixture.Log.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("a manual choice during play", StringComparison.Ordinal));
    }

    [Fact]
    public async Task APickerChangeToTheAppsTrackIsARememberedManualChoice()
    {
        var fixture = Create();
        fixture.ServeAt(T0.AddSeconds(-20));

        var context = await fixture.Request(new Ask(Audio: 1));

        var remembered = Assert.Single(fixture.Store.TryGet(fixture.User.Id)!.Overrides);
        Assert.Equal("aac", remembered.Manual!.Audio!.Codec);
        Assert.Null(remembered.Manual.Subtitle);
        Assert.True(fixture.Registry.Get("session")!.ManualChanged);
        Assert.False(context.ActionArguments.ContainsKey("audioStreamIndex"));
    }

    [Fact]
    public async Task ARepeatOfTheAppsTrackAnEarlierResponseGaveIsNotAPick()
    {
        var fixture = Create();
        fixture.ServeAt(T0.AddSeconds(-20));
        await fixture.Request(new Ask());
        Assert.False(fixture.Registry.Get("session")!.Playing);

        var context = await fixture.Request(new Ask(Audio: 1));

        var play = fixture.Registry.Get("session")!;
        Assert.Equal(1, play.ExpectedAudio);
        Assert.False(play.ManualChanged);
        Assert.False(play.Trusted);
        Assert.Empty(fixture.Store.TryGet(fixture.User.Id)!.Overrides);
        Assert.Empty(fixture.Activity.Entries);
        Assert.False(context.ActionArguments.ContainsKey("audioStreamIndex"));
    }

    [Fact]
    public async Task ARepeatOfTheAppsTrackNextToAChangedSubtitleRemembersOnlyTheSubtitle()
    {
        var fixture = Create();
        fixture.ServeAt(T0.AddSeconds(-20));
        await fixture.Request(new Ask());

        await fixture.Request(new Ask(Audio: 1, Subtitle: 4));

        var remembered = Assert.Single(fixture.Store.TryGet(fixture.User.Id)!.Overrides);
        Assert.Null(remembered.Manual!.Audio);
        Assert.Equal("en", remembered.Manual.Subtitle!.Language);
        var play = fixture.Registry.Get("session")!;
        Assert.True(play.ManualChanged);
        Assert.False(play.ManualAudioChanged);
        Assert.True(play.ManualSubtitleChanged);
    }

    [Fact]
    public async Task ARequestNamingNeitherChoiceHasTheOutcomeItHasWithTheSwitchOff()
    {
        var on = Create();
        var withDevice = await on.Request(new Ask(Audio: 3));
        var off = Create();
        off.Config.PreferPlayableTracks = false;
        var without = await off.Request(new Ask(Audio: 3));

        Assert.Equal(Arguments(without), Arguments(withDevice));
        Assert.Equal(3, Dto(withDevice).AudioStreamIndex);
        var playOn = on.Registry.Get("session")!;
        var playOff = off.Registry.Get("session")!;
        Assert.True(playOn.Trusted);
        Assert.Equal(playOff.Trusted, playOn.Trusted);
        Assert.Equal(playOff.ExpectedAudio, playOn.ExpectedAudio);
        Assert.Equal(off.Log.Entries.Select(e => (e.Level, e.Message)), on.Log.Entries.Select(e => (e.Level, e.Message)));
        var entryOn = Assert.Single(on.Activity.Entries);
        var entryOff = Assert.Single(off.Activity.Entries);
        Assert.Equal(ActivityKinds.ManualTrusted, entryOn.Kind);
        Assert.Equal(entryOff.Kind, entryOn.Kind);
        Assert.Equal("3", entryOn.Details!["AudioIndex"]);
        Assert.Equal("1", entryOn.Details["BabelfinAudioIndex"]);
        Assert.Equal("2", entryOff.Details!["BabelfinAudioIndex"]);
    }

    [Fact]
    public async Task AKeptRequestWithARewrittenStreamIsLoggedAndEnteredAsTheTracksTheAppWasSent()
    {
        var fixture = Create();

        // The audio names the choice without the app's limits (rewritten); the subtitle differs from both choices (kept).
        var context = await fixture.Request(new Ask(Client: "Swiftfin", Audio: 2, Subtitle: 4));

        Assert.Equal(1, context.ActionArguments["audioStreamIndex"]);
        Assert.Equal(1, Dto(context).AudioStreamIndex);
        Assert.Equal(4, Dto(context).SubtitleStreamIndex);
        var play = fixture.Registry.Get("session-Swiftfin")!;
        Assert.True(play.Trusted);
        Assert.Equal(1, play.ExpectedAudio);
        Assert.Equal(4, play.ExpectedSubtitle);
        var entry = Assert.Single(fixture.Activity.Entries);
        Assert.Equal(ActivityKinds.ManualTrusted, entry.Kind);
        Assert.Equal("1", entry.Details!["AudioIndex"]);
        Assert.Equal("4", entry.Details["SubtitleIndex"]);
        Assert.Equal("1", entry.Details["BabelfinAudioIndex"]);
        Assert.Equal("-1", entry.Details["BabelfinSubtitleIndex"]);
        var messages = fixture.Log.Entries.Where(e => e.Level == LogLevel.Information).Select(e => e.Message).ToList();
        var kept = Assert.Single(messages, m => m.EndsWith(" is kept", StringComparison.Ordinal));
        Assert.StartsWith("[Babelfin] PlaybackInfo for Episode from Swiftfin (", kept, StringComparison.Ordinal);
        Assert.EndsWith("): the app's own choice 1/4 is kept", kept, StringComparison.Ordinal);
        var rewrite = Assert.Single(messages, m => m.EndsWith(RewriteEnding, StringComparison.Ordinal));
        Assert.EndsWith("audio 2→1, subs 4→4" + RewriteEnding, rewrite, StringComparison.Ordinal);
        Assert.True(messages.IndexOf(kept) < messages.IndexOf(rewrite));
    }

    [Fact]
    public async Task AProfileTheAppRegisteredIsUsedWhenTheRequestSendsNone()
    {
        var fixture = Create();
        fixture.HasDeviceManager = true;
        fixture.Registered = new DeviceProfile { Name = "Registered app" };

        await fixture.Request(new Ask(Profile: false));

        var play = fixture.Registry.Get("session")!;
        Assert.Equal(1, play.ExpectedAudio);
        Assert.Equal(1, play.ChoiceAudio);
        Assert.Equal(new[] { ("source", (int?)1) }, fixture.ActionSaw);
        Assert.Equal(new[] { "device" }, fixture.RegisteredDeviceIds);
        Assert.Contains(fixture.Decisions, d => d.InAction && ReferenceEquals(d.Profile, fixture.Registered));
    }

    [Theory]
    [InlineData("null profile")]
    [InlineData("no profile property")]
    [InlineData("profile that throws")]
    public async Task WithoutAnyProfileEverythingIsAsWithTheSwitchOff(string body)
    {
        var on = Create();
        var withSwitch = await Scenario(on, body);
        var off = Create();
        off.Config.PreferPlayableTracks = false;
        var withoutSwitch = await Scenario(off, body);

        Assert.Equal(withoutSwitch, withSwitch);
        Assert.Empty(off.RegisteredDeviceIds);

        // With the switch on, the device manager was asked for each request unless reading the body failed first.
        Assert.Equal(body == "profile that throws" ? 0 : 4, on.RegisteredDeviceIds.Count);
    }

    [Fact]
    public async Task WorkStartedInsideTheActionSeesNoProfileOnceTheRequestIsOver()
    {
        var fixture = Create();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(bool Applies, DeviceProfile? Profile)>? started = null;
        var duringAction = false;
        fixture.InsideAction = () =>
        {
            duringAction = PlaybackDevice.TryGet(fixture.Item.Id, "source", out var profile, out _) && profile is not null;
            started = Task.Run(async () =>
            {
                await release.Task;
                return (PlaybackDevice.TryGet(fixture.Item.Id, "source", out var later, out _), later);
            });
        };

        await fixture.Request(new Ask());
        release.SetResult();
        var after = await started!;

        Assert.True(duringAction);
        Assert.False(after.Applies);
        Assert.Null(after.Profile);
    }

    [Fact]
    public async Task CompatibilityModeWritesTheDeviceFreeChoiceForAnIndexlessRequest()
    {
        var fixture = Create();
        fixture.UseCompatibilityMode();

        await fixture.Request(new Ask());

        Assert.Equal(((int?)2, (int?)-1), await fixture.SingleWrite());
        Assert.Equal(1, fixture.Registry.Get("session")!.ExpectedAudio);
    }

    [Fact]
    public async Task CompatibilityModeWritesAPickedAppsTrackAsPicked()
    {
        var fixture = Create();
        fixture.UseCompatibilityMode();
        fixture.ServeAt(T0.AddSeconds(-20));

        await fixture.Request(new Ask(Audio: 1, Subtitle: 4));

        Assert.True(fixture.Registry.Get("session")!.ManualChanged);
        Assert.Equal(((int?)1, (int?)4), await fixture.SingleWrite());
    }

    [Fact]
    public async Task CompatibilityModeWritesATrustedAppsTrackAsNamed()
    {
        var fixture = Create();
        fixture.UseCompatibilityMode();

        await fixture.Request(new Ask(Client: "Swiftfin", Audio: 1));

        Assert.Equal(((int?)1, (int?)-1), await fixture.SingleWrite());
    }

    [Fact]
    public async Task CompatibilityModeWritesTheDeviceFreeTrackARewrittenRequestNamed()
    {
        var fixture = Create();
        fixture.UseCompatibilityMode();
        fixture.ServeAt(T0.AddSeconds(-20));

        var context = await fixture.Request(new Ask(Audio: 2));

        Assert.Equal(1, context.ActionArguments["audioStreamIndex"]);
        Assert.Equal(((int?)2, (int?)-1), await fixture.SingleWrite());
    }

    [Fact]
    public async Task AReplacedRequestPlaysTheAppsTrackAndCompatibilityModeWritesTheDeviceFreeOne()
    {
        var fixture = Create();
        fixture.UseCompatibilityMode();

        var context = await fixture.Request(new Ask(Client: "Android TV", Audio: 3));

        Assert.Equal(1, context.ActionArguments["audioStreamIndex"]);
        Assert.Equal(1, Dto(context).AudioStreamIndex);
        Assert.Equal(1, fixture.Registry.Get("session-Android TV")!.ExpectedAudio);
        Assert.Equal(((int?)2, (int?)-1), await fixture.SingleWrite());
    }

    [Fact]
    public async Task WithTwoSourcesAndNoSourceIdTheActionKeepsTheProfileForKnownDevicesAndDropsItWithoutOne()
    {
        var fixture = Create();
        fixture.StaticSources = () => new[] { "source-a", "source-b" };
        fixture.PlaybackSources = fixture.StaticSources;

        await fixture.Request(new Ask());

        Assert.Equal(new[] { ("source-a", (int?)1), ("source-b", (int?)1) }, fixture.ActionSaw);
        Assert.Contains(fixture.Decisions, d => d.InAction && d.SourceId == "source-a" && d.Profile is not null);
        Assert.Contains(fixture.Decisions, d => d.InAction && d.SourceId == "source-b" && d.Profile is not null);

        var anonymous = Create();
        anonymous.StaticSources = () => new[] { "source-a", "source-b" };
        anonymous.PlaybackSources = anonymous.StaticSources;
        await anonymous.Request(new Ask(Identity: false));

        Assert.Equal(new[] { ("source-a", (int?)2), ("source-b", (int?)2) }, anonymous.ActionSaw);
    }

    [Fact]
    public async Task PartialReplacementWithOmittedMediaSourceIdStillPopulatesMediaSourceId()
    {
        var fixture = Create();
        fixture.Config.FindAppMode("Jellyfin Web")!.Mode = AppModeKind.ReplaceUnlessManual;
        await fixture.Request(new Ask());

        // Simulate a concurrent manual subtitle revision between ReadRequest and Register: audio is accepted, subtitle is rejected.
        fixture.StaticSources = () =>
        {
            fixture.Registry.UpdateExisting("session", r => r.ManualSubtitleRevision++);
            return new[] { "source" };
        };

        var context = await fixture.Request(new Ask(MediaSourceId: null, Audio: 3, Subtitle: 3));

        // Audio was replaced while subtitle was rejected; MediaSourceId must still be set so StreamBuilder accepts AudioStreamIndex.
        Assert.Equal("source", context.ActionArguments["mediaSourceId"]);
        Assert.Equal("source", Dto(context).MediaSourceId);
        Assert.Equal(1, context.ActionArguments["audioStreamIndex"]);
        Assert.Equal(1, Dto(context).AudioStreamIndex);
        Assert.False(context.ActionArguments.ContainsKey("subtitleStreamIndex"));
    }

    [Fact]
    public async Task UnregisteredMultiVersionPlayOnDeviceAudioDetectsManualSwitchToBaseAudio()
    {
        var fixture = Create();
        fixture.StaticSources = () => new[] { "source-a", "source-b" };
        fixture.PlaybackSources = fixture.StaticSources;

        // Multi-version PlaybackInfo omits MediaSourceId: action decides source-a with DeviceAudio = 1 (BaseAudio = 2).
        await fixture.Request(new Ask());

        // Play starts on source-a with DeviceAudio = 1 (unregistered play resolved from cached decision).
        fixture.Report(1, -1, "source-a");
        var started = fixture.Registry.Get("session")!;
        Assert.Equal(1, started.ExpectedAudio);
        Assert.Equal(2, started.ChoiceAudio);
        Assert.False(started.Trusted);

        // After the startup window, switching by hand from 1 -> 2 (BaseAudio) is detected as manual.
        fixture.Advance(TimeSpan.FromSeconds(30));
        fixture.Report(2, -1, "source-a");
        var switched = fixture.Registry.Get("session")!;
        Assert.True(switched.ManualAudioChanged);
        Assert.Equal(2, switched.ExpectedAudio);
    }

    [Fact]
    public async Task FindSessionPrefersExactUserOverEarlierAnonymousSession()
    {
        var fixture = Create();
        fixture.IncludeAnonymousSessionFirst = true;

        await fixture.Request(new Ask());

        Assert.NotNull(fixture.Registry.Get("session"));
        Assert.Null(fixture.Registry.Get("session-anon"));
    }

    [Fact]
    public async Task TheScopeIsNarrowedToTheOnlyStaticSource()
    {
        var fixture = Create();
        fixture.PlaybackSources = () => new[] { "source", "added" };

        await fixture.Request(new Ask());

        Assert.Equal(new[] { ("source", (int?)1), ("added", (int?)2) }, fixture.ActionSaw);
        var added = Assert.Single(fixture.Decisions, d => d.InAction && d.SourceId == "added");
        Assert.True(added.Applies);
        Assert.Null(added.Profile);
    }

    [Fact]
    public async Task AnotherSourceOfTheItemIsDecidedAsToday()
    {
        var fixture = Create();
        fixture.StaticSources = () => new[] { "source-a", "source-b" };
        fixture.PlaybackSources = fixture.StaticSources;

        await fixture.Request(new Ask(MediaSourceId: "source-a"));

        Assert.Equal(new[] { ("source-a", (int?)1), ("source-b", (int?)2) }, fixture.ActionSaw);
        var other = Assert.Single(fixture.Decisions, d => d.InAction && d.SourceId == "source-b");
        Assert.True(other.Applies);
        Assert.Null(other.Profile);
        Assert.Contains(fixture.Decisions, d => d.InAction && d.SourceId == "source-a" && d.Profile is not null);
    }

    [Fact]
    public async Task WithTheSwitchOffNoProfileIsReadOrUsed()
    {
        var fixture = Create();
        fixture.Config.PreferPlayableTracks = false;
        fixture.HasDeviceManager = true;
        fixture.Registered = new DeviceProfile { Name = "Registered app" };

        await fixture.Request(new Ask(Profile: false));
        Assert.Empty(fixture.RegisteredDeviceIds);
        Assert.Equal(new[] { ("source", (int?)2) }, fixture.ActionSaw);

        await fixture.Request(new Ask());
        Assert.Empty(fixture.RegisteredDeviceIds);
        Assert.Equal(new[] { ("source", (int?)2) }, fixture.ActionSaw);
        Assert.All(fixture.Decisions, d => Assert.False(d.Applies));
    }

    [Fact]
    public async Task ADryRunRegistersNothingAndLogsBothChoices()
    {
        var fixture = Create();
        fixture.Config.DryRun = true;

        await fixture.Request(new Ask());
        await fixture.Request(new Ask(Audio: 2));

        Assert.Null(fixture.Registry.Get("session"));
        var lines = fixture.Log.Entries.Where(e => e.Level == LogLevel.Information && e.Message.StartsWith("[Babelfin] Dry run: PlaybackInfo", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, lines.Count);
        Assert.All(lines, line => Assert.Contains("Babelfin 1/-1 for this app (2/-1 without its limits) → would Trust", line.Message, StringComparison.Ordinal));
        Assert.EndsWith("would Trust, mediaSourceId source", lines[0].Message, StringComparison.Ordinal);
        Assert.EndsWith("would Trust, asking for the tracks this app can play, mediaSourceId source", lines[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APrePlaySubtitlePickNamingTheDeviceFreeAudioRewritesTheAudioAndRemembersOnlyTheSubtitle()
    {
        var fixture = Create();
        fixture.ServeAt(T0.AddSeconds(-20));

        var context = await fixture.Request(new Ask(Audio: 2, Subtitle: 4));

        Assert.Equal(1, context.ActionArguments["audioStreamIndex"]);
        Assert.Equal(1, Dto(context).AudioStreamIndex);
        Assert.Equal(4, Dto(context).SubtitleStreamIndex);
        Assert.False(context.ActionArguments.ContainsKey("subtitleStreamIndex"));
        var remembered = Assert.Single(fixture.Store.TryGet(fixture.User.Id)!.Overrides);
        Assert.Null(remembered.Manual!.Audio);
        Assert.Equal("en", remembered.Manual.Subtitle!.Language);
        var play = fixture.Registry.Get("session")!;
        Assert.Equal(1, play.ExpectedAudio);
        Assert.Equal(4, play.ExpectedSubtitle);
        Assert.False(play.ManualAudioChanged);
        Assert.True(play.ManualSubtitleChanged);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task CorrectionAfterStartSendsTheAppsTrack(int firstReported, bool corrected)
    {
        var fixture = Create();
        fixture.Config.CorrectAfterStart = CorrectAfterStartMode.On;
        await fixture.Request(new Ask());

        fixture.Report(firstReported, null);

        if (corrected)
        {
            var sent = Assert.Single(fixture.Commands);
            Assert.Equal(GeneralCommandType.SetAudioStreamIndex, sent.Name);
            Assert.Equal("1", sent.Arguments["Index"]);
        }
        else
        {
            Assert.Empty(fixture.Commands);
        }
    }

    [Fact]
    public void APlayThatSkippedTheFilterExpectsWhicheverChoiceItReports()
    {
        // An index-less first report: the audio, where the two choices differ, has no expected track, so nothing is corrected.
        var indexless = Create();
        indexless.Config.CorrectAfterStart = CorrectAfterStartMode.On;
        indexless.CacheTheAppsDecision();
        indexless.Report(null, null);
        var play = indexless.Registry.Get("session")!;
        Assert.True(play.HasExpected);
        Assert.Null(play.ExpectedAudio);
        Assert.Equal(2, play.ChoiceAudio);
        Assert.False(play.Trusted);
        indexless.Report(1, null);
        Assert.Empty(indexless.Commands);

        foreach (var first in new[] { 2, 1 })
        {
            var fixture = Create();
            fixture.Config.CorrectAfterStart = CorrectAfterStartMode.On;
            fixture.CacheTheAppsDecision();
            fixture.Report(first, null);
            var reported = fixture.Registry.Get("session")!;
            Assert.Equal(first, reported.ExpectedAudio);
            Assert.Equal(2, reported.ChoiceAudio);
            Assert.False(reported.Trusted);
            Assert.Empty(fixture.Commands);
        }
    }

    [Fact]
    public async Task WhereOnlyTheSubtitlesDifferAnIndexlessRequestPlaysTheAppsSubtitleAndCompatibilityModeWritesTheOtherOne()
    {
        var fixture = Create();
        fixture.SubtitlesDiffer = true;
        fixture.UseCompatibilityMode();

        await fixture.Request(new Ask());

        var play = fixture.Registry.Get("session")!;
        Assert.Equal(4, play.ExpectedSubtitle);
        Assert.Equal(4, play.ChoiceSubtitle);
        Assert.Equal(2, play.ExpectedAudio);
        Assert.Equal(new[] { ("source", (int?)4) }, fixture.ActionSawSubtitles);
        Assert.Equal(((int?)2, (int?)5), await fixture.SingleWrite());
    }

    [Fact]
    public async Task ARequestNamingTheDeviceFreeSubtitleIsRewrittenToTheAppsSubtitle()
    {
        var fixture = Create();
        fixture.SubtitlesDiffer = true;
        fixture.UseCompatibilityMode();

        var context = await fixture.Request(new Ask(Subtitle: 5));

        Assert.Equal(4, context.ActionArguments["subtitleStreamIndex"]);
        Assert.Equal(4, Dto(context).SubtitleStreamIndex);
        Assert.False(context.ActionArguments.ContainsKey("audioStreamIndex"));
        Assert.Null(Dto(context).AudioStreamIndex);
        var play = fixture.Registry.Get("session")!;
        Assert.Equal(4, play.ExpectedSubtitle);
        Assert.False(play.Trusted);
        Assert.False(play.ManualChanged);
        Assert.Empty(fixture.Activity.Entries);
        Assert.Equal(new[] { ("source", (int?)4) }, fixture.ActionSawSubtitles);
        var line = Assert.Single(fixture.Log.Entries, e => e.Message.EndsWith(RewriteEnding, StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.EndsWith("subs 5→4" + RewriteEnding, line.Message, StringComparison.Ordinal);
        Assert.Equal(((int?)2, (int?)5), await fixture.SingleWrite());
    }

    [Fact]
    public async Task ARepeatOfTheAppsSubtitleAnEarlierResponseGaveIsNotAPick()
    {
        var fixture = Create();
        fixture.SubtitlesDiffer = true;
        fixture.ServeAt(T0.AddSeconds(-20));
        await fixture.Request(new Ask());
        var first = fixture.Registry.Get("session")!;
        Assert.False(first.Playing);
        Assert.Equal(4, first.ExpectedSubtitle);

        var context = await fixture.Request(new Ask(Subtitle: 4));

        var play = fixture.Registry.Get("session")!;
        Assert.Equal(4, play.ExpectedSubtitle);
        Assert.False(play.ManualChanged);
        Assert.False(play.Trusted);
        Assert.Empty(fixture.Store.TryGet(fixture.User.Id)!.Overrides);
        Assert.Empty(fixture.Activity.Entries);
        Assert.False(context.ActionArguments.ContainsKey("subtitleStreamIndex"));
        Assert.Equal(4, Dto(context).SubtitleStreamIndex);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARetryWithoutDirectPlayNamingTheAppsTrackBeforeThePlayStartsIsNotAPick(bool compatibility)
    {
        // jellyfin-web, after the browser failed to play the track it was given, asks again without direct play before its start report
        // reached the server. That request's own choice is the one without the app's limits; the play still expects the app's track.
        var fixture = Create();
        if (compatibility) fixture.UseCompatibilityMode();
        fixture.ServeAt(T0.AddSeconds(-20));
        await fixture.Request(new Ask());
        var first = fixture.Registry.Get("session")!;
        Assert.False(first.Playing);
        Assert.Equal(1, first.ExpectedAudio);
        Assert.True(first.ExpectedAudioForApp);
        Assert.False(first.ExpectedSubtitleForApp);

        var context = await fixture.Request(new Ask(Audio: 1, BodyDirectPlay: false));

        Assert.Equal(new[] { ("source", (int?)2) }, fixture.ActionSaw);
        var play = fixture.Registry.Get("session")!;
        Assert.Equal(1, play.ExpectedAudio);
        Assert.False(play.Trusted);
        Assert.False(play.ManualChanged);
        Assert.False(play.ManualAudioChanged);
        Assert.Empty(fixture.Store.TryGet(fixture.User.Id)!.Overrides);
        Assert.Empty(fixture.Activity.Entries);
        Assert.False(context.ActionArguments.ContainsKey("audioStreamIndex"));
        Assert.Equal(1, Dto(context).AudioStreamIndex);
        Assert.DoesNotContain(fixture.Log.Entries, e => e.Message.Contains("a manual choice", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Log.Entries, e => e.Message.EndsWith(" is kept", StringComparison.Ordinal));
        if (compatibility)
        {
            // Both requests write the choice without the app's limits; the app's track is never written as a pick by hand.
            Assert.True(SpinWait.SpinUntil(() => fixture.Writes.Count >= 2, TimeSpan.FromSeconds(10)));
            await Task.Yield();
            Assert.Equal(new[] { ((int?)2, (int?)-1), ((int?)2, (int?)-1) }, fixture.Writes.ToArray());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARetryWithoutDirectPlayNamingTheAppsSubtitleBeforeThePlayStartsIsNotAPick(bool compatibility)
    {
        var fixture = Create();
        fixture.SubtitlesDiffer = true;
        if (compatibility) fixture.UseCompatibilityMode();
        fixture.ServeAt(T0.AddSeconds(-20));
        await fixture.Request(new Ask());
        var first = fixture.Registry.Get("session")!;
        Assert.False(first.Playing);
        Assert.Equal(4, first.ExpectedSubtitle);
        Assert.True(first.ExpectedSubtitleForApp);
        Assert.False(first.ExpectedAudioForApp);

        var context = await fixture.Request(new Ask(Subtitle: 4, BodyDirectPlay: false));

        Assert.Equal(new[] { ("source", (int?)5) }, fixture.ActionSawSubtitles);
        var play = fixture.Registry.Get("session")!;
        Assert.Equal(4, play.ExpectedSubtitle);
        Assert.Equal(2, play.ExpectedAudio);
        Assert.False(play.Trusted);
        Assert.False(play.ManualChanged);
        Assert.False(play.ManualSubtitleChanged);
        Assert.Empty(fixture.Store.TryGet(fixture.User.Id)!.Overrides);
        Assert.Empty(fixture.Activity.Entries);
        Assert.False(context.ActionArguments.ContainsKey("subtitleStreamIndex"));
        Assert.Equal(4, Dto(context).SubtitleStreamIndex);
        Assert.DoesNotContain(fixture.Log.Entries, e => e.Message.Contains("a manual choice", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Log.Entries, e => e.Message.EndsWith(" is kept", StringComparison.Ordinal));
        if (compatibility)
        {
            Assert.True(SpinWait.SpinUntil(() => fixture.Writes.Count >= 2, TimeSpan.FromSeconds(10)));
            await Task.Yield();
            Assert.Equal(new[] { ((int?)2, (int?)5), ((int?)2, (int?)5) }, fixture.Writes.ToArray());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThePlaysMarkOfTheAppsTrackEndsWhenThePlayIsReset(bool subtitles)
    {
        // A stop before the play started resets it: the mark goes with it, before any other request registers on the session.
        var fixture = Create();
        fixture.SubtitlesDiffer = subtitles;
        await fixture.Request(new Ask());
        var first = fixture.Registry.Get("session")!;
        Assert.True(subtitles ? first.ExpectedSubtitleForApp : first.ExpectedAudioForApp);

        fixture.Stop();

        var stopped = fixture.Registry.Get("session")!;
        Assert.Equal(fixture.Item.Id, stopped.LastStoppedItemId);
        Assert.False(stopped.HasExpected);
        Assert.False(stopped.ExpectedAudioForApp);
        Assert.False(stopped.ExpectedSubtitleForApp);
    }

    [Fact]
    public async Task ThePlaysMarkOfTheAppsTrackEndsWithANewPlayOfAnotherItem()
    {
        // The new play's registration writes its own mark: this guards that registration; the reset alone is checked above.
        var fixture = Create();
        await fixture.Request(new Ask());
        Assert.True(fixture.Registry.Get("session")!.ExpectedAudioForApp);

        await fixture.Request(new Ask(Profile: false, NextItem: true));

        var play = fixture.Registry.Get("session")!;
        Assert.Equal(fixture.Next.Id, play.ItemId);
        Assert.Equal(2, play.ExpectedAudio);
        Assert.Equal(2, play.ChoiceAudio);
        Assert.False(play.ExpectedAudioForApp);
        Assert.False(play.ExpectedSubtitleForApp);
    }

    [Theory]
    [InlineData(AppModeKind.ReplaceOnAutoplay)]
    [InlineData(AppModeKind.Trust)]
    public async Task ARetryWithoutDirectPlayForTheNextItemPreparedDuringPlayIsNotAPick(AppModeKind mode)
    {
        // jellyfin-web asks for the next item's PlaybackInfo while the previous item still plays, so that play waits apart from the
        // session until its start report. After the previous item's stop, and before that start report reached the server, the browser
        // that failed to play the track it was given asks again without direct play.
        var fixture = Create();
        fixture.Config.FindAppMode("Jellyfin Web")!.Mode = mode;
        await fixture.Request(new Ask());
        fixture.Report(1, null);
        await fixture.Request(new Ask(NextItem: true));
        Assert.Equal(fixture.Item.Id, fixture.Registry.Get("session")!.ItemId);
        var prepared = fixture.Registry.GetPending("device", "Jellyfin Web", fixture.Next.Id)!;
        Assert.Equal(1, prepared.ExpectedAudio);
        Assert.True(prepared.ExpectedAudioForApp);
        fixture.Stop();

        var context = await fixture.Request(new Ask(Audio: 1, BodyDirectPlay: false, NextItem: true));

        Assert.False(context.ActionArguments.ContainsKey("audioStreamIndex"));
        Assert.Equal(1, Dto(context).AudioStreamIndex);
        var play = fixture.Registry.Get("session")!;
        Assert.Equal(fixture.Next.Id, play.ItemId);
        Assert.Equal(1, play.ExpectedAudio);
        Assert.False(play.Trusted);
        Assert.False(play.ManualChanged);
        Assert.Empty(fixture.Store.TryGet(fixture.User.Id)!.Overrides);
        Assert.DoesNotContain(fixture.Activity.Entries, e => e.Kind == ActivityKinds.ManualTrusted);
        Assert.DoesNotContain(fixture.Log.Entries, e => e.Message.Contains("a manual choice", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Log.Entries, e => e.Message.EndsWith(" is kept", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AReplacementNextToARepeatOfTheAppsTrackKeepsThatTrack()
    {
        // An app replaced unless changed by hand: before the play starts, a retry without direct play repeats the app's track and names
        // a subtitle that is neither of Babelfin's choices, so the request is replaced. Only the subtitle is; the audio stays the track
        // the play was given.
        var fixture = Create();
        fixture.Config.FindAppMode("Jellyfin Web")!.Mode = AppModeKind.ReplaceUnlessManual;
        await fixture.Request(new Ask());
        Assert.True(fixture.Registry.Get("session")!.ExpectedAudioForApp);

        var context = await fixture.Request(new Ask(Audio: 1, Subtitle: 4, BodyDirectPlay: false));

        Assert.False(context.ActionArguments.ContainsKey("audioStreamIndex"));
        Assert.Equal(1, Dto(context).AudioStreamIndex);
        Assert.Equal(-1, context.ActionArguments["subtitleStreamIndex"]);
        Assert.Equal(-1, Dto(context).SubtitleStreamIndex);
        var play = fixture.Registry.Get("session")!;
        Assert.Equal(1, play.ExpectedAudio);
        Assert.Equal(-1, play.ExpectedSubtitle);
        Assert.False(play.Trusted);
        Assert.False(play.ManualChanged);
        Assert.Contains(fixture.Log.Entries, e => e.Message
            == "[Babelfin] PlaybackInfo for Episode from Jellyfin Web (ReplaceUnlessManual): audio 1→1, subs 4→-1, mediaSourceId source");
    }

    [Fact]
    public async Task WithoutAnyProfileThePlayIsNeverMarkedAndARepeatIsJudgedAsWithTheSwitchOff()
    {
        // An index-less request, then (before any start report) one naming the track that is not Babelfin's choice, after the picker
        // showed the choice: a pre-play pick by hand, remembered, with the switch on as with it off.
        async Task<string> Run(Fixture fixture)
        {
            fixture.UseCompatibilityMode();
            fixture.ServeAt(T0.AddSeconds(-20));
            await fixture.Request(new Ask(Profile: false));
            var first = fixture.Registry.Get("session")!;
            Assert.False(first.ExpectedAudioForApp);
            Assert.False(first.ExpectedSubtitleForApp);

            var context = await fixture.Request(new Ask(Audio: 1, Profile: false, BodyDirectPlay: false));

            var play = fixture.Registry.Get("session")!;
            Assert.False(play.ExpectedAudioForApp);
            Assert.False(play.ExpectedSubtitleForApp);
            Assert.True(SpinWait.SpinUntil(() => fixture.Writes.Count >= 2, TimeSpan.FromSeconds(10)));
            await Task.Yield();
            return string.Join("\n", new[]
            {
                $"{play.ExpectedAudio}/{play.ExpectedSubtitle} choice {play.ChoiceAudio}/{play.ChoiceSubtitle} trusted {play.Trusted} manual {play.ManualChanged}",
                string.Join(", ", Arguments(context)),
                string.Join(", ", fixture.Activity.Entries.Select(e => $"{e.Kind} {e.Text}")),
                string.Join(", ", fixture.Store.TryGet(fixture.User.Id)!.Overrides.Select(o => $"{o.Manual?.Audio?.Codec}/{o.Manual?.Subtitle?.Language}")),
                string.Join(", ", fixture.Writes.OrderBy(w => w.Audio).ThenBy(w => w.Subtitle)),
                string.Join("\n", fixture.Log.Entries.Select(e => $"{e.Level} {e.Message}")),
            });
        }

        var on = Create();
        var withSwitch = await Run(on);
        var off = Create();
        off.Config.PreferPlayableTracks = false;
        var withoutSwitch = await Run(off);

        Assert.Equal(withoutSwitch, withSwitch);
        var play = on.Registry.Get("session")!;
        Assert.True(play.ManualChanged);
        Assert.Equal(1, play.ExpectedAudio);
        Assert.Equal("aac", Assert.Single(on.Store.TryGet(on.User.Id)!.Overrides).Manual!.Audio!.Codec);
    }

    [Fact]
    public void APlayThatSkippedTheFilterExpectsWhicheverSubtitleItReports()
    {
        // An index-less first report: the subtitle, where the two choices differ, has no expected track; the audio, the same in
        // both, is expected as chosen.
        var indexless = Create();
        indexless.SubtitlesDiffer = true;
        indexless.Config.CorrectAfterStart = CorrectAfterStartMode.On;
        indexless.CacheTheAppsDecision();
        indexless.Report(null, null);
        var play = indexless.Registry.Get("session")!;
        Assert.True(play.HasExpected);
        Assert.Null(play.ExpectedSubtitle);
        Assert.Equal(5, play.ChoiceSubtitle);
        Assert.Equal(2, play.ExpectedAudio);
        Assert.False(play.Trusted);
        indexless.Report(2, 4);
        Assert.Empty(indexless.Commands);

        // Either choice reported first is expected as reported; a subtitle that is neither is the app's own, trusted.
        foreach (var (first, trusted) in new[] { (5, false), (4, false), (-1, true) })
        {
            var fixture = Create();
            fixture.SubtitlesDiffer = true;
            fixture.Config.CorrectAfterStart = CorrectAfterStartMode.On;
            fixture.CacheTheAppsDecision();
            fixture.Report(2, first);
            var reported = fixture.Registry.Get("session")!;
            Assert.Equal(first, reported.ExpectedSubtitle);
            Assert.Equal(5, reported.ChoiceSubtitle);
            Assert.Equal(2, reported.ExpectedAudio);
            Assert.Equal(trusted, reported.Trusted);
            Assert.Empty(fixture.Commands);
        }
    }

    [Fact]
    public void TheDeviceFreeViewsShowTheChoiceWithoutTheAppsLimits()
    {
        var fixture = Create();
        var tracks = new[] { Audio(1, "eng", codec: "aac", channels: 2), Audio(2, "eng", codec: "truehd", channels: 8) };
        var profile = Starter("en").Chain(Lang("en"));
        var selector = EngineServices.Current.Selector;
        var withoutApp = selector.Decide(tracks, ItemFacts.None, profile);
        var forApp = selector.Decide(tracks, ItemFacts.None, profile, new DeviceCapabilities(CanDirectPlayAudio: t => t.Index == 1));
        Assert.Equal(2, withoutApp.AudioIndex);
        Assert.Equal(1, forApp.AudioIndex);
        var free = new TrackDecision(2, -1, new[] { "Without the app." }, 2, -1, "The choice without the app's limits.", withoutApp);
        var aware = new TrackDecision(1, -1, new[] { "For the app." }, 2, -1, "The choice for the app.", forApp, DeviceFree: free);
        fixture.Stats.Record(fixture.User.Id, fixture.Item.Id, "source", new DecisionRecord(T0, 2, -1, aware, DecisionOutcome.Applied));
        var sources = CallProxy.Create<IMediaSourceManager>((method, _) =>
            method.Name == nameof(IMediaSourceManager.GetStaticMediaSources) ? new[] { Source("source") } : null).Proxy;
        var controller = new BabelfinController(fixture.Library, fixture.Users, sources, fixture.Stats, new HostSettings(), new ConfigurationBuilder().Build(), fixture.Store, new FakeLibraryFacts())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimsHelper.UserIdClaim, fixture.User.Id.ToString()) }, "test")),
                },
            },
        };

        var explained = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(controller.Explain(fixture.Item.Id, null)).Value)[0];
        Assert.Equal(2, explained.GetProperty("babelfinAudioIndex").GetInt32());
        Assert.Equal("The choice without the app's limits.", explained.GetProperty("explanation").GetString());
        Assert.Equal("Without the app.", explained.GetProperty("trace")[0].GetString());

        var chip = Assert.Single(Assert.IsType<ChoiceDto[]>(Assert.IsType<OkObjectResult>(controller.Choice(fixture.Item.Id)).Value));
        Assert.Equal(2, chip.AudioIndex);
        Assert.Equal("The choice without the app's limits.", chip.Explanation);

        // The episode's own original language keeps the walk from looking up its series through Jellyfin's static library
        // manager, which no fixture here sets.
        fixture.Item.OriginalLanguage = "en";
        using var simulator = new Simulator(fixture.Library, fixture.Users, sources, fixture.Stats, NullLogger<Simulator>.Instance);
        Assert.True(simulator.TryStart(fixture.User, fixture.Item, null, out var job));
        Assert.True(SpinWait.SpinUntil(() => job.Done, TimeSpan.FromSeconds(10)));
        Assert.Equal(0, job.Errors);
        var row = Assert.Single(job.Rows);
        Assert.Equal(2, row.AudioIndex);
        Assert.Equal("The choice without the app's limits.", row.Explanation);

        // The cache still holds the decision made for the app.
        Assert.Same(aware, fixture.Stats.GetDecision(fixture.User.Id, fixture.Item.Id, "source")!.Decision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheFilterIsBuiltWithAndWithoutADeviceManager(bool registered)
    {
        var fixture = Create();
        fixture.Registered = new DeviceProfile { Name = "Registered app" };
        var services = new ServiceCollection()
            .AddSingleton(fixture.Users)
            .AddSingleton(fixture.Library)
            .AddSingleton(fixture.Manager)
            .AddSingleton(fixture.Stats)
            .AddSingleton(fixture.Registry)
            .AddSingleton(fixture.Recorder)
            .AddSingleton(fixture.Sessions)
            .AddSingleton<IActivityLog>(fixture.Activity)
            .AddSingleton(fixture.Compatibility)
            .AddSingleton<ILogger<PlaybackInfoFilter>>(fixture.Log);
        if (registered)
        {
            services.AddSingleton(fixture.DeviceManager);
        }

        using var provider = services.BuildServiceProvider();
        var filter = ActivatorUtilities.CreateInstance<PlaybackInfoFilter>(provider);
        fixture.NewFilter = () => filter;

        await fixture.Request(new Ask(Profile: false));

        Assert.Equal(registered ? new[] { "device" } : Array.Empty<string>(), fixture.RegisteredDeviceIds);
        Assert.Equal(new[] { ("source", (int?)(registered ? 1 : 2)) }, fixture.ActionSaw);
    }

    [Fact]
    public async Task WithoutASessionOrDeviceIdTheActionDecidesWithoutTheProfile()
    {
        var fixture = Create();

        await fixture.Request(new Ask(Identity: false));

        Assert.Equal(new[] { ("source", (int?)2) }, fixture.ActionSaw);
        Assert.Null(fixture.Registry.Get("session"));
        Assert.Null(fixture.Registry.GetPending(null, "Jellyfin Web", fixture.Item.Id));
        Assert.Contains(fixture.Decisions, d => !d.InAction && d.Profile is not null);
    }

    [Fact]
    public async Task AFailureAfterThePlayWasRegisteredKeepsTheAppsTrackForTheActionAndStillEndsWithTheRequest()
    {
        var fixture = Create();
        fixture.ServeAt(T0.AddSeconds(-20));
        fixture.FailRecorder = true;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? started = null;
        fixture.InsideAction = () => started = Task.Run(async () =>
        {
            await release.Task;
            return PlaybackDevice.TryGet(fixture.Item.Id, "source", out var profile, out _) && profile is not null;
        });

        await fixture.Request(new Ask(Audio: 1));
        release.SetResult();

        Assert.Equal(1, fixture.Registry.Get("session")!.ExpectedAudio);
        Assert.Equal(new[] { ("source", (int?)1) }, fixture.ActionSaw);
        Assert.Contains(fixture.Log.Entries, e => e.Level == LogLevel.Error && e.Message == "[Babelfin] Couldn't handle a PlaybackInfo request; the app's request is used unchanged");
        Assert.False(await started!);
    }

    [Fact]
    public async Task TheRequestsLimitsReachTheProbe()
    {
        var fixture = Create();
        var seen = new List<PlaybackLimits>();
        fixture.Engine = new EngineTrackDecider(fixture.Resolver, NullLogger<EngineTrackDecider>.Instance, null, fixture.Stats)
        {
            Probe = (_, _, limits) =>
            {
                lock (seen)
                {
                    seen.Add(limits);
                }

                return null;
            },
        };

        await fixture.Request(new Ask(BodyDirectPlay: false, BodyBitrate: 8_000_000));
        Assert.NotEmpty(seen);
        Assert.All(seen, limits => Assert.Equal(new PlaybackLimits(true, 8_000_000), limits));

        seen.Clear();
        await fixture.Request(new Ask(BodyBitrate: 8_000_000, QueryBitrate: 3_000_000));
        Assert.NotEmpty(seen);
        Assert.All(seen, limits => Assert.Equal(new PlaybackLimits(false, 3_000_000), limits));
    }

    // Four requests with compatibility mode on (a trusted app's own track, a replaced one, an index-less one, then one naming
    // Babelfin's choice), described in full: registry, arguments, what the action saw, activity, compatibility writes and the
    // filter's log lines.
    private static async Task<string> Scenario(Fixture fixture, string body)
    {
        fixture.UseCompatibilityMode();
        fixture.HasDeviceManager = true;
        Ask Request(string client, int? audio) => body switch
        {
            "no profile property" => new Ask(Client: client, Audio: audio, Body: new BodyWithoutProfile()),
            "profile that throws" => new Ask(Client: client, Audio: audio, Body: new BodyWithBrokenProfile()),
            _ => new Ask(Client: client, Audio: audio, Profile: false),
        };

        var saw = new List<string>();
        async Task<ActionExecutingContext> Send(string client, int? audio)
        {
            var context = await fixture.Request(Request(client, audio));
            saw.Add(string.Join(" ", fixture.ActionSaw));
            return context;
        }

        var trusted = await Send("Jellyfin Web", 3);
        var replaced = await Send("Android TV", 3);
        var indexless = await Send("Swiftfin", null);
        var named = await Send("Swiftfin", 2);
        Assert.True(SpinWait.SpinUntil(() => fixture.Writes.Count >= 4, TimeSpan.FromSeconds(10)));

        string Play(string session) => fixture.Registry.Get(session) is { } p
            ? $"{p.HasExpected} {p.ExpectedAudio}/{p.ExpectedSubtitle} choice {p.ChoiceAudio}/{p.ChoiceSubtitle} trusted {p.Trusted} manual {p.ManualChanged}"
            : "none";
        return string.Join("\n", new[]
        {
            Play("session"),
            Play("session-Android TV"),
            Play("session-Swiftfin"),
            string.Join(", ", Arguments(trusted)),
            string.Join(", ", Arguments(replaced)),
            string.Join(", ", Arguments(indexless)),
            string.Join(", ", Arguments(named)),
            string.Join(" | ", saw),
            string.Join(", ", fixture.Activity.Entries.Select(e => $"{e.Kind} {e.Text} {string.Join(";", (e.Details ?? new Dictionary<string, string>()).OrderBy(p => p.Key, StringComparer.Ordinal))}")),
            string.Join(", ", fixture.Writes.OrderBy(w => w.Audio).ThenBy(w => w.Subtitle)),
            string.Join("\n", fixture.Log.Entries.Select(e => $"{e.Level} {e.Message}")),
        });
    }

    private static Body Dto(ActionExecutingContext context) => Assert.IsType<Body>(context.ActionArguments["playbackInfoDto"]);

    private static IEnumerable<string> Arguments(ActionExecutingContext context)
        => context.ActionArguments.Where(a => a.Key != "playbackInfoDto").OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => $"{a.Key}={a.Value}")
            .Concat(context.ActionArguments["playbackInfoDto"] is Body dto ? new[] { $"dto={dto.AudioStreamIndex}/{dto.SubtitleStreamIndex}/{dto.MediaSourceId}" } : Array.Empty<string>());

    private Fixture Create()
    {
        _plugin ??= _host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion });
        PlaybackInfoFilter.ResetForTests();
        return new Fixture(_plugin);
    }

    private static MediaSourceInfo Source(string id) => Source(id, false);

    // With imageSubtitle, a second English subtitle track (5, an image format) follows the text one (4).
    private static MediaSourceInfo Source(string id, bool imageSubtitle)
    {
        var streams = new List<MediaStream>
        {
            new() { Index = 1, Type = MediaStreamType.Audio, Language = "eng", Title = "Stereo", Codec = "aac", Channels = 2 },
            new() { Index = 2, Type = MediaStreamType.Audio, Language = "eng", Title = "Surround", Codec = "truehd", Channels = 8, IsDefault = true },
            new() { Index = 3, Type = MediaStreamType.Audio, Language = "jpn", Title = "日本語", Codec = "aac", Channels = 2 },
            new() { Index = 4, Type = MediaStreamType.Subtitle, Language = "eng", Title = "English", Codec = "subrip" },
        };
        if (imageSubtitle)
        {
            streams.Add(new MediaStream { Index = 5, Type = MediaStreamType.Subtitle, Language = "eng", Title = "English (image)", Codec = "PGSSUB" });
        }

        return new MediaSourceInfo { Id = id, DefaultAudioStreamIndex = 2, DefaultSubtitleStreamIndex = -1, MediaStreams = streams };
    }

    /// <summary>One PlaybackInfo request. Indices go into the body (as jellyfin-web sends them), or into the action's arguments
    /// with another body type.</summary>
    private sealed record Ask(
        string Client = "Jellyfin Web",
        int? Audio = null,
        int? Subtitle = null,
        bool Profile = true,
        string? MediaSourceId = null,
        bool Identity = true,
        object? Body = null,
        int? BodyBitrate = null,
        bool? BodyDirectPlay = null,
        int? QueryBitrate = null,
        bool NextItem = false);

    /// <summary>One decision the decider made: for which source, whether a scope applied and with which profile, and whether inside the action.</summary>
    private sealed record Decided(string SourceId, bool Applies, DeviceProfile? Profile, bool InAction);

    /// <summary>Shaped like Jellyfin's PlaybackInfoDto, as far as Babelfin reads it.</summary>
    public sealed class Body
    {
        public Guid? UserId { get; set; }

        public int? AudioStreamIndex { get; set; }

        public int? SubtitleStreamIndex { get; set; }

        public string? MediaSourceId { get; set; }

        public DeviceProfile? DeviceProfile { get; set; }

        public int? MaxStreamingBitrate { get; set; }

        public bool? EnableDirectPlay { get; set; }
    }

    /// <summary>A body without the device profile property.</summary>
    public sealed class BodyWithoutProfile
    {
        public Guid? UserId { get; set; }

        public int? AudioStreamIndex { get; set; }

        public int? SubtitleStreamIndex { get; set; }

        public string? MediaSourceId { get; set; }
    }

    /// <summary>A body whose device profile can't be read.</summary>
    public sealed class BodyWithBrokenProfile
    {
        public Guid? UserId { get; set; }

        public int? AudioStreamIndex { get; set; }

        public int? SubtitleStreamIndex { get; set; }

        public string? MediaSourceId { get; set; }

        public DeviceProfile? DeviceProfile => throw new InvalidOperationException("Test body failure");
    }

    private sealed class Fixture
    {
        internal readonly Plugin Plugin;
        internal readonly User User = new("Device playback test", "Default", "Default") { Id = Ids.Person };
        internal readonly Episode Item = new() { Id = Ids.Item, Name = "Episode", SeriesId = Ids.Series, SeasonId = Ids.Season, SeriesName = "Test show" };
        internal readonly Episode Next = new() { Id = new Guid("12121212-1212-1212-1212-121212121212"), Name = "Next episode", SeriesId = Ids.Series, SeasonId = Ids.Season, SeriesName = "Test show" };
        internal readonly FakePersonStore Store = new();
        internal readonly PlayRegistry Registry;
        internal readonly DecoratorStats Stats;
        internal readonly IMediaSourceManager Manager;
        internal readonly ListActivityLog Activity = new();
        internal readonly TrackChangeRecorder Recorder;
        internal readonly IProfileResolver Resolver;
        internal readonly IUserManager Users;
        internal readonly ILibraryManager Library;
        internal readonly ISessionManager Sessions;
        internal readonly ICompatibilityWriter Compatibility;
        internal readonly IDeviceManager DeviceManager;
        internal readonly StorageTestLogger<PlaybackInfoFilter> Log = new();
        internal readonly ConcurrentQueue<(int? Audio, int? Subtitle)> Writes = new();
        internal readonly List<GeneralCommand> Commands = new();
        internal readonly List<Decided> Decisions = new();
        internal readonly List<(string Id, int? Audio)> ActionSaw = new();
        internal readonly List<(string Id, int? Subtitle)> ActionSawSubtitles = new();
        internal readonly List<string?> RegisteredDeviceIds = new();
        internal readonly DeviceProfile Profile = new() { Name = "Test app" };
        internal DeviceProfile? Registered;
        internal bool HasDeviceManager;
        internal bool SubtitlesDiffer;
        internal bool FailRecorder;
        internal ITrackDecider? Engine;
        internal Func<PlaybackInfoFilter>? NewFilter;
        internal Action? InsideAction;
        internal Func<string[]> StaticSources = () => new[] { "source" };
        internal Func<string[]>? PlaybackSources;
        private static readonly string[] SessionClients = { "Jellyfin Web", "Swiftfin", "Android TV" };
        private readonly PlaybackMonitor _monitor;
        private DateTime _now = T0;
        private volatile bool _inAction;

        internal Fixture(Plugin plugin)
        {
            Plugin = plugin;
            Stats = new DecoratorStats(() => _now);
            Registry = new PlayRegistry(() => _now);
            var person = Ctx.Person(new[] { "en" }, new[] { "en" });
            person.Everyday.Memory = MemoryScope.RestOfShow;
            Store.Save(person);
            Resolver = CallProxy.Create<IProfileResolver>((method, _) => method.Name == "Resolve"
                ? FailRecorder ? throw new InvalidOperationException("Test resolver failure") : Ctx.Resolve(Store.TryGet(User.Id)!, Config, Ctx.Episode())
                : null).Proxy;
            Recorder = new TrackChangeRecorder(Resolver, Store, Activity, new RecorderLogger(this));
            var inner = CallProxy.Create<IMediaSourceManager>((method, _) => method.Name switch
            {
                nameof(IMediaSourceManager.GetStaticMediaSources) => StaticSources().Select(id => Source(id, SubtitlesDiffer)).ToList(),
                nameof(IMediaSourceManager.GetPlaybackMediaSources) => Task.FromResult<IReadOnlyList<MediaSourceInfo>>((PlaybackSources ?? StaticSources)().Select(id => Source(id, SubtitlesDiffer)).ToList()),
                _ => null,
            }).Proxy;
            var decider = CallProxy.Create<ITrackDecider>((method, args) =>
            {
                var item = (BaseItem)args[0]!;
                var source = (MediaSourceInfo)args[1]!;
                if (Engine is not null)
                {
                    return Engine.Decide(item, source, (User)args[2]!);
                }

                var applies = PlaybackDevice.TryGet(item.Id, source.Id, out var profile, out var limits);
                lock (Decisions)
                {
                    Decisions.Add(new Decided(source.Id, applies, profile, _inAction));
                }

                // A request without direct play leaves the probe nothing to tell: the choice without the app's limits.
                var (free, forApp) = Answers();
                return profile is null || limits.DirectPlayDisabled ? free : forApp;
            }).Proxy;
            Manager = BabelfinMediaSourceProxy.Create(inner, decider, Stats, NullLogger.Instance);
            Users = CallProxy.Create<IUserManager>((method, _) => method.Name == nameof(IUserManager.GetUserById) ? User : null).Proxy;
            Library = CallProxy.Create<ILibraryManager>((method, args) => method.Name == nameof(ILibraryManager.GetItemById)
                ? (args.Length > 0 && args[0] is Guid id && id == Next.Id ? Next : Item)
                : null).Proxy;
            Sessions = CallProxy.Create<ISessionManager>((method, args) =>
            {
                if (method.Name == "get_Sessions")
                {
                    var list = SessionClients.Select(client => new SessionInfo(null!, NullLogger.Instance)
                    {
                        Id = client == "Jellyfin Web" ? "session" : "session-" + client, DeviceId = "device", Client = client, UserId = User.Id,
                    }).ToList();
                    if (IncludeAnonymousSessionFirst)
                    {
                        list.Insert(0, new SessionInfo(null!, NullLogger.Instance)
                        {
                            Id = "session-anon", DeviceId = "device", Client = "Jellyfin Web", UserId = Guid.Empty,
                        });
                    }

                    return list.ToArray();
                }

                if (method.Name == nameof(ISessionManager.SendGeneralCommand))
                {
                    lock (Commands)
                    {
                        Commands.Add((GeneralCommand)args[2]!);
                    }
                }

                return null;
            }).Proxy;
            Compatibility = CallProxy.Create<ICompatibilityWriter>((method, args) =>
            {
                if (method.Name == nameof(ICompatibilityWriter.WriteAsync)) Writes.Enqueue(((int?)args[2], (int?)args[3]));
                return null;
            }).Proxy;
            DeviceManager = CallProxy.Create<IDeviceManager>((method, args) =>
            {
                if (method.Name != nameof(IDeviceManager.GetCapabilities))
                {
                    return null;
                }

                lock (RegisteredDeviceIds)
                {
                    RegisteredDeviceIds.Add((string?)args[0]);
                }

                return Registered is null ? new ClientCapabilities() : new ClientCapabilities { DeviceProfile = Registered };
            }).Proxy;
            _monitor = new PlaybackMonitor(Sessions, Registry, Recorder, Manager, Users, Library, Activity, NullLogger<PlaybackMonitor>.Instance, Stats);
        }

        internal bool IncludeAnonymousSessionFirst;

        internal PluginConfiguration Config => Plugin.Configuration;

        internal void Advance(TimeSpan delta) => _now += delta;

        internal void UseCompatibilityMode()
        {
            Config.CompatibilityMode = true;
            User.RememberAudioSelections = true;
            User.RememberSubtitleSelections = true;
        }

        internal async Task<(int? Audio, int? Subtitle)> SingleWrite()
        {
            Assert.True(SpinWait.SpinUntil(() => !Writes.IsEmpty, TimeSpan.FromSeconds(10)));
            await Task.Yield();
            return Assert.Single(Writes);
        }

        // What an item page fetched (outside any PlaybackInfo request): the choice without the app's limits.
        internal void ServeAt(DateTime time)
        {
            _now = time;
            var source = Assert.Single(Manager.GetStaticMediaSources(Item, true, User));
            Stats.RecordResponse(User.Id, source, "device", "Jellyfin Web");
            _now = T0;
        }

        // The decider's two answers. Without the app's limits audio 2, with them audio 1, subtitles off in both; with SubtitlesDiffer,
        // audio 2 in both, and the image subtitle 5 without the app's limits, the text subtitle 4 with them.
        internal (TrackDecision Free, TrackDecision ForApp) Answers()
        {
            if (SubtitlesDiffer)
            {
                var image = new TrackDecision(2, 5, Array.Empty<string>(), 2, -1);
                return (image, new TrackDecision(2, 4, Array.Empty<string>(), 2, -1, DeviceFree: image));
            }

            var free = new TrackDecision(2, -1, Array.Empty<string>(), 2, -1);
            return (free, new TrackDecision(1, -1, Array.Empty<string>(), 2, -1, DeviceFree: free));
        }

        // The decision cache holds a choice made for an app's limits, with the one without them.
        internal void CacheTheAppsDecision()
            => Stats.Record(User.Id, Item.Id, "source", new DecisionRecord(T0, 2, -1, Answers().ForApp, DecisionOutcome.Applied));

        internal void Report(int? audio, int? subtitle, string sourceId = "source")
        {
            var session = new SessionInfo(null!, NullLogger.Instance)
            {
                Id = "session", DeviceId = "device", Client = "Jellyfin Web", UserId = User.Id,
                PlayState = new PlayerStateInfo { AudioStreamIndex = audio, SubtitleStreamIndex = subtitle, MediaSourceId = sourceId },
            };
            typeof(PlaybackMonitor).GetMethod("HandleReport", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(_monitor, new object?[] { new PlaybackProgressEventArgs { Session = session, Item = Item, MediaSourceId = sourceId } });
        }

        // Jellyfin's stop for the first item on the web session, as the monitor receives it.
        internal void Stop()
        {
            var session = new SessionInfo(null!, NullLogger.Instance) { Id = "session", DeviceId = "device", Client = "Jellyfin Web", UserId = User.Id };
            typeof(PlaybackMonitor).GetMethod("OnPlaybackStopped", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(_monitor, new object?[] { null, new PlaybackStopEventArgs { Session = session, Item = Item } });
        }

        internal async Task<ActionExecutingContext> Request(Ask ask)
        {
            lock (Decisions)
            {
                Decisions.Clear();
            }

            ActionSaw.Clear();
            ActionSawSubtitles.Clear();
            var claims = new List<Claim> { new(ClaimsHelper.UserIdClaim, User.Id.ToString()), new(ClaimsHelper.ClientClaim, ask.Client) };
            if (ask.Identity)
            {
                claims.Add(new Claim(ClaimsHelper.DeviceIdClaim, "device"));
            }

            var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
            var action = new ActionContext(http, new RouteData(), new ControllerActionDescriptor { ControllerName = "MediaInfo", ActionName = "GetPostedPlaybackInfo" }, new ModelStateDictionary());
            var item = ask.NextItem ? Next : Item;
            var args = new Dictionary<string, object?> { ["itemId"] = item.Id };
            if (ask.Body is null)
            {
                args["playbackInfoDto"] = new Body
                {
                    AudioStreamIndex = ask.Audio, SubtitleStreamIndex = ask.Subtitle, MediaSourceId = ask.MediaSourceId,
                    DeviceProfile = ask.Profile ? Profile : null, MaxStreamingBitrate = ask.BodyBitrate, EnableDirectPlay = ask.BodyDirectPlay,
                };
            }
            else
            {
                args["playbackInfoDto"] = ask.Body;
                if (ask.Audio.HasValue) args["audioStreamIndex"] = ask.Audio.Value;
                if (ask.Subtitle.HasValue) args["subtitleStreamIndex"] = ask.Subtitle.Value;
                if (ask.MediaSourceId is not null) args["mediaSourceId"] = ask.MediaSourceId;
            }

            if (ask.QueryBitrate.HasValue) args["maxStreamingBitrate"] = ask.QueryBitrate.Value;
            var context = new ActionExecutingContext(action, new List<IFilterMetadata>(), args, new object());
            var filter = (NewFilter ?? (() => new PlaybackInfoFilter(Users, Library, Manager, Stats, Registry, Recorder, Sessions, Activity, Compatibility, Log, HasDeviceManager ? DeviceManager : null)))();
            await filter.OnActionExecutionAsync(context, async () =>
            {
                // The action runs after an await, as Jellyfin's does: the request's scopes must still reach it.
                await Task.Yield();
                _inAction = true;
                try
                {
                    var sources = await Manager.GetPlaybackMediaSources(item, User, true, true, CancellationToken.None);
                    ActionSaw.AddRange(sources.Select(s => (s.Id, s.DefaultAudioStreamIndex)));
                    ActionSawSubtitles.AddRange(sources.Select(s => (s.Id, s.DefaultSubtitleStreamIndex)));
                    InsideAction?.Invoke();
                }
                finally
                {
                    _inAction = false;
                }

                return new ActionExecutedContext(action, new List<IFilterMetadata>(), new object());
            });
            return context;
        }
    }

    /// <summary>The recorder's logger: with <see cref="Fixture.FailRecorder"/> its error log throws, so the recorder's failure escapes.</summary>
    private sealed class RecorderLogger(Fixture fixture) : ILogger<TrackChangeRecorder>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (fixture.FailRecorder && logLevel == LogLevel.Error)
            {
                throw new InvalidOperationException("Test recorder failure", exception);
            }
        }
    }
}
