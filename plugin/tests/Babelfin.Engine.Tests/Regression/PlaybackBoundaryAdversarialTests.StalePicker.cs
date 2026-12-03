using System;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Library;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

// jellyfin-web fetches the item right before every PlaybackInfo, so the newest serve shows Babelfin's current choice, never
// what the item page's dropdowns showed. A request is compared with the picker serve: the serve before such a fetch.
public sealed partial class PlaybackBoundaryAdversarialTests
{
    // One served response for the item (an item page, or the app's fetch right before PlaybackInfo) showing this audio index.
    private static void Serve(Harness h, int audio)
    {
        var source = Source();
        source.DefaultAudioStreamIndex = audio;
        h.Stats.Record(h.User.Id, h.First.Id, source.Id, new DecisionRecord(h.Now, 1, -1, new TrackDecision(audio, 4, Array.Empty<string>()), DecisionOutcome.Applied), source);
        h.Stats.RecordResponse(h.User.Id, source, h.Session.DeviceId, h.Session.Client);
    }

    private static int PrePlayManualLogs(Harness h) => h.Logs.Count(l => l.Message.Contains("trusted and remembered", StringComparison.Ordinal));

    [Fact]
    public async Task StaleRestoredPickerDoesNotOverwriteAnInPlayChange()
    {
        using var h = new Harness();
        h.Config.FindAppMode("Boundary Oracle")!.RememberPrePlayChoices = true;
        Serve(h, 2);                                   // the item page: Japanese
        h.Now = T0.AddSeconds(30); Serve(h, 2);        // jellyfin-web's fetch right before PlaybackInfo
        h.Now = T0.AddSeconds(31);
        await h.Request(h.First, 2, 4);                // Play with the page's dropdowns
        h.Report(h.First, 2, 4);
        h.Now = T0.AddMinutes(2);
        await h.Request(h.First, 5, 4);                // French during play
        h.Report(h.First, 5, 4);
        h.Settle(h.First, 5, 4);
        var remembered = Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!;
        Assert.Equal("fr", remembered.Audio!.Language);
        var rememberedAt = remembered.At;
        h.Stop(h.First);

        // The item page is restored from cache (still Japanese); Resume fetches the item again, then asks for the old index.
        h.Now = T0.AddMinutes(5); Serve(h, 5);
        h.Now = T0.AddMinutes(5).AddSeconds(1);
        await h.Request(h.First, 2, 4);

        var after = Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!;
        Assert.Equal("fr", after.Audio!.Language);
        Assert.Equal(rememberedAt, after.At);
        Assert.False(h.Registry.Get(h.Session.Id)!.ManualChanged);
        Assert.Equal(0, PrePlayManualLogs(h));
    }

    [Fact]
    public async Task AFastClickWithOnlyThePreFetchIsNoPickerEvidence()
    {
        using var h = new Harness();
        h.Config.FindAppMode("Boundary Oracle")!.RememberPrePlayChoices = true;
        Serve(h, 2);
        h.Now = T0.AddSeconds(2);
        var request = await h.Request(h.First, 5, 4);

        Assert.Equal(5, request.ActionArguments["audioStreamIndex"]);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);
        Assert.False(h.Registry.Get(h.Session.Id)!.ManualChanged);
        Assert.Equal(0, PrePlayManualLogs(h));
    }

    [Fact]
    public async Task AFastClickAfterAnEarlierServeOfThePageIsRemembered()
    {
        using var h = new Harness();
        h.Config.FindAppMode("Boundary Oracle")!.RememberPrePlayChoices = true;
        h.Now = T0.AddMinutes(-10); Serve(h, 2);       // the item page, inside the served window
        h.Now = T0; Serve(h, 2);                       // the fetch right before PlaybackInfo
        h.Now = T0.AddSeconds(2);
        await h.Request(h.First, 5, 4);

        Assert.Equal("fr", Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!.Audio!.Language);
        Assert.True(h.Registry.Get(h.Session.Id)!.ManualChanged);
    }

    [Fact]
    public async Task ADeliberatePickerChangeIsRemembered()
    {
        using var h = new Harness();
        h.Config.FindAppMode("Boundary Oracle")!.RememberPrePlayChoices = true;
        Serve(h, 2);                                   // the item page at T
        h.Now = T0.AddSeconds(30); Serve(h, 2);        // the fetch right before PlaybackInfo
        h.Now = T0.AddSeconds(31);
        var request = await h.Request(h.First, 5, 4);  // French picked on the page

        Assert.Equal(5, request.ActionArguments["audioStreamIndex"]);
        Assert.Equal("fr", Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!.Audio!.Language);
        Assert.True(h.Registry.Get(h.Session.Id)!.ManualChanged);
        Assert.Equal(1, PrePlayManualLogs(h));
    }

    [Fact]
    public void ThePickerServeIsTheServeBeforeAFetchRightBeforeTheRequest()
    {
        var window = T0.AddMinutes(-30);
        var request = T0.AddMinutes(1);
        var old = new DecisionRecord(request - PlaybackInfoFilter.PickerUseTime, 2, 4, null, DecisionOutcome.PassedThrough, T0, 1, 3);
        Assert.Same(old, PlaybackInfoFilter.PickerServe(old, request, window));
        Assert.Null(PlaybackInfoFilter.PickerServe(null, request, window));

        var fetch = new DecisionRecord(request.AddSeconds(-1), 2, 4, null, DecisionOutcome.PassedThrough, T0, 1, 3);
        var picker = PlaybackInfoFilter.PickerServe(fetch, request, window)!;
        Assert.Equal((T0, (int?)1, (int?)3), (picker.At, picker.JellyfinAudioIndex, picker.JellyfinSubtitleIndex));
        Assert.Null(picker.PreviousServedAt);

        Assert.Null(PlaybackInfoFilter.PickerServe(fetch with { PreviousServedAt = null }, request, window));
        Assert.Null(PlaybackInfoFilter.PickerServe(fetch with { PreviousServedAt = window.AddSeconds(-1) }, request, window));
    }

    [Fact]
    public void AServedRecordKeepsThePreviousServesIndices()
    {
        using var h = new Harness();
        Serve(h, 2);
        h.Now = T0.AddSeconds(30); Serve(h, 5);
        var served = h.Stats.GetServed(h.User.Id, h.First.Id, h.SourceId, h.Session.DeviceId, h.Session.Client)!;
        Assert.Equal(((int?)5, (DateTime?)T0, (int?)2, (int?)4),(served.JellyfinAudioIndex, served.PreviousServedAt, served.PreviousServedAudio, served.PreviousServedSubtitle));
    }
}
