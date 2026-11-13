using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using MusicTrack = MediaBrowser.Controller.Entities.Audio.Audio;

namespace Babelfin.Engine.Tests.Regression;

// How Jellyfin delivers playback events: queued start, stop and session-end handlers, automatic progress replays,
// reused session ids, and theme media on item pages.
public sealed partial class PlaybackBoundaryAdversarialTests
{
    [Theory]
    [InlineData(false)] // stop of A lands while B (switching -> pending) is in its source lookup
    [InlineData(true)]  // A already stopped; jellyfin-web's second stop of A lands during B's lookup
    public async Task StopForPreviousItemDuringNextItemLookupStillReplaces(bool firstStopAlreadyHandled)
    {
        using var h = new Harness();
        await h.Request(h.First);
        h.Report(h.First, 2, 4);
        h.Now = T0.AddSeconds(30);
        if (firstStopAlreadyHandled) h.Stop(h.First);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var claimed = 0;
        h.OnSourceLookup = () =>
        {
            if (Interlocked.Exchange(ref claimed, 1) != 0) return;
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        };
        var next = Task.Run(() => h.Request(h.Second, audio: 1, subtitle: -1));
        try { Assert.True(entered.Wait(TimeSpan.FromSeconds(10))); h.Stop(h.First); }
        finally { release.Set(); }
        var request = await next;
        Assert.Equal(2, request.ActionArguments["audioStreamIndex"]);
        Assert.Equal(4, request.ActionArguments["subtitleStreamIndex"]);
    }

    [Fact]
    public async Task DuplicateStopKeepsTheIdleEntrysPlayId()
    {
        using var h = new Harness();
        await h.Request(h.First);
        h.Report(h.First, 2, 4);
        h.Now = T0.AddSeconds(30);
        h.Stop(h.First);
        var idle = h.Registry.Get(h.Session.Id)!;
        h.Stop(h.First);
        var after = h.Registry.Get(h.Session.Id)!;
        Assert.Equal(idle.PlayId, after.PlayId);
        Assert.Equal(h.First.Id, after.LastStoppedItemId);
        Assert.Equal(T0.AddSeconds(30), after.LastStoppedAt);
    }

    [Fact]
    public async Task AutomatedReplayAfterARepeatChangeDoesNotDropIt()
    {
        using var h = new Harness();
        await h.Request(h.First);
        h.Report(h.First, 2, 4);
        h.Now = T0.AddSeconds(60);
        var change = await h.Request(h.First, audio: 5);                   // the app's in-play change (stream restart)
        Assert.Equal(5, change.ActionArguments["audioStreamIndex"]);
        h.Now = T0.AddSeconds(61);
        h.Tick();                                                          // Jellyfin replays the pre-change report (2/4)
        var during = h.Registry.Get(h.Session.Id)!;
        Assert.Equal(5, during.ExpectedAudio);
        Assert.NotNull(during.PendingAudio);
        Assert.Equal(T0.AddSeconds(61), during.LastProgressAt);
        h.Now = T0.AddSeconds(71);
        h.Report(h.First, 5, 4);                                           // the first real report after the restart
        Assert.Equal("fr", Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!.Audio!.Language);
        h.Now = T0.AddSeconds(75);
        h.Stop(h.First);
        Assert.Single(h.Activity.Entries, e => e.Kind == ActivityKinds.OverrideCreated);
        Assert.Equal("fr", Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!.Audio!.Language);
    }

    [Fact]
    public async Task AutomatedReplayAfterTheStopDoesNotRecreateThePlay()
    {
        using var h = new Harness();
        await h.Request(h.First);
        h.Report(h.First, 2, 4);
        h.Now = T0.AddSeconds(30);
        h.Stop(h.First);
        var stopped = h.Registry.Get(h.Session.Id)!;
        h.Now = T0.AddSeconds(31);
        h.Tick();
        var after = h.Registry.Get(h.Session.Id)!;
        Assert.False(after.Playing);
        Assert.False(after.HasExpected);
        Assert.Equal(stopped.PlayId, after.PlayId);
    }

    [Fact]
    public async Task AutomatedReplayAfterACorrectionEchoDoesNotRememberTheOriginalTrack()
    {
        using var h = new Harness();
        h.Config.CorrectAfterStart = CorrectAfterStartMode.Auto;
        h.Session.Capabilities = new ClientCapabilities { SupportedCommands = new[] { GeneralCommandType.SetAudioStreamIndex, GeneralCommandType.SetSubtitleStreamIndex } };
        await h.Request(h.First);                 // prepares 2/4
        h.Report(h.First, 1, 4);                  // start on Jellyfin's audio 1 -> SetAudioStreamIndex 2
        h.Now = T0.AddSeconds(6);
        await h.Request(h.First, audio: 2);       // the app applies the command by restarting its stream
        for (var s = 7; s <= 18; s++) { h.Now = T0.AddSeconds(s); h.Tick(); }
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);
    }

    [Fact]
    public void LateSessionEndForAReconnectedSessionKeepsTheNewPlay()
    {
        using var h = new Harness();
        var old = new SessionInfo(null!, NullLogger.Instance) { Id = h.Session.Id, UserId = h.User.Id, DeviceId = h.Session.DeviceId, Client = h.Session.Client };
        h.Report(h.Second, 2, 4);     // the reconnected session (same id) already plays
        h.EndSession(old);            // the queued SessionEnded for the old SessionInfo runs late
        var play = h.Registry.Get(h.Session.Id);
        Assert.NotNull(play);
        Assert.True(play!.Playing);
        Assert.Equal(h.Second.Id, play.ItemId);
    }

    [Fact]
    public async Task SessionEndSettlesAHeldChangeAndRemovesTheEntry()
    {
        using var h = new Harness();
        await h.Request(h.First);
        h.Report(h.First, 2, 4);
        h.Now = T0.AddSeconds(60);
        h.Report(h.First, 5, 4);      // held
        h.Now = T0.AddSeconds(71);
        h.Tick();                     // still playing: the last report's time moves on, nothing settles yet
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);
        h.Now = T0.AddSeconds(90);
        h.End();
        Assert.Null(h.Registry.Get(h.Session.Id));
        Assert.Equal("fr", Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!.Audio!.Language);
    }

    [Fact]
    public async Task QueuedSessionEndIsHandledOnAnotherThreadAndDrains()
    {
        using var h = new Harness();
        await h.Request(h.First);
        await h.QueueStart(h.First, 2, 4);
        Assert.True(h.Registry.Get(h.Session.Id)!.Playing);
        h.Now = T0.AddSeconds(30);
        _ = h.QueueStop(h.First);
        await h.Drain();
        Assert.False(h.Registry.Get(h.Session.Id)!.Playing);
        _ = h.QueueEnd();
        await h.Drain();
        Assert.Null(h.Registry.Get(h.Session.Id));
    }

    [Fact]
    public void FailureRememberingThePreviousPlayDoesNotDisableTheNextOne()
    {
        using var h = new Harness();
        h.Report(h.First, 2, 4);
        h.Now = T0.AddSeconds(60); h.Report(h.First, 5, 4);            // held change on First
        h.Now = T0.AddSeconds(75);
        h.Stats.Record(h.User.Id, h.Second.Id, h.SourceId, new DecisionRecord(h.Now, 1, -1, new TrackDecision(2, 4, Array.Empty<string>()), DecisionOutcome.Applied));
        h.SourceLookupFails = true;
        try { h.Report(h.Second, 2, 4); }                               // First's change settles; its lookup throws
        finally { h.SourceLookupFails = false; }
        var play = h.Registry.Get(h.Session.Id)!;
        Assert.Equal(h.Second.Id, play.ItemId);
        Assert.True(play.HasExpected);
        Assert.Equal(2, play.ExpectedAudio);
        Assert.Equal(4, play.ExpectedSubtitle);
    }

    [Theory]
    [InlineData("theme-song", false)]
    [InlineData("theme-video", false)]
    [InlineData("music", false)]
    [InlineData("episode", true)]
    public async Task OnlyAStoppedVideoMakesTheNextRequestAutoplay(string kind, bool autoplay)
    {
        using var h = new Harness();
        BaseItem stopped = kind switch
        {
            "theme-song" => new MusicTrack { Id = Guid.NewGuid(), Name = "Theme song", ExtraType = ExtraType.ThemeSong },
            "theme-video" => new Video { Id = Guid.NewGuid(), Name = "Theme video", ExtraType = ExtraType.ThemeVideo },
            "music" => new MusicTrack { Id = Guid.NewGuid(), Name = "Song" },
            _ => h.First,
        };
        h.Now = T0.AddSeconds(20);
        h.StopItem(stopped);
        h.Now = T0.AddSeconds(21);
        var request = await h.Request(h.Second, audio: 1, subtitle: 4);   // differs from Babelfin's 2/4
        Assert.Equal(autoplay ? 2 : 1, request.ActionArguments["audioStreamIndex"]);
        var entry = h.Registry.Get(h.Session.Id)!;
        if (autoplay) Assert.Equal(h.First.Id, entry.LastStoppedItemId);
        else Assert.Null(entry.LastStoppedItemId);
    }

    [Fact]
    public void ThemeVideosAreNotPlaysBabelfinChoosesFor()
    {
        Assert.False(BabelfinMediaSourceManager.CanChooseTracks(new Video { ExtraType = ExtraType.ThemeVideo }));
        Assert.True(BabelfinMediaSourceManager.CanChooseTracks(new Video()));
        Assert.True(BabelfinMediaSourceManager.CanChooseTracks(new Video { ExtraType = ExtraType.Trailer }));
    }
}
