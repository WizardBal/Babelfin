using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

// Full subtitles wanted and only tracks without a language could fit: the subtitles are left to Jellyfin (never replaced or
// corrected), but a change during play is remembered and honoured on the next episode.
public sealed partial class PlaybackBoundaryAdversarialTests
{
    // Japanese audio, two subtitle tracks without a language; Jellyfin itself shows the first one.
    private static MediaSourceInfo UntaggedSource(bool englishAudio = false)
    {
        var streams = new List<MediaStream>
        {
            new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            new() { Index = 2, Type = MediaStreamType.Subtitle, Codec = "ass", Title = "Signs & Songs", IsForced = true },
            new() { Index = 3, Type = MediaStreamType.Subtitle, Codec = "ass", Title = "Dialogue" },
        };
        if (englishAudio) streams.Add(new() { Index = 4, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2 });
        return new MediaSourceInfo { Id = "oracle-source", DefaultAudioStreamIndex = 1, DefaultSubtitleStreamIndex = 2, MediaStreams = streams };
    }

    private static Harness UntaggedHarness(bool englishAudio = false)
    {
        var h = new Harness { NewSource = () => UntaggedSource(englishAudio) };
        var person = h.Store.TryGet(h.User.Id)!;
        person.Everyday.WhenAudioNotUnderstood = SubtitleWant.Full;
        h.Store.Save(person);
        // What the engine decides for UntaggedSource: Japanese audio, subtitles left to Jellyfin (#2) because only untagged tracks fit.
        h.Choice = new TrackDecision(1, null, Array.Empty<string>(), 1, 2, SubtitleLeftUnlabelled: true);
        return h;
    }

    // The next episode of the show, with the same untagged tracks, as the engine decides it from the person's memory.
    private static Decision NextEpisode(Harness h)
    {
        var resolved = Ctx.Resolve(h.Store.TryGet(h.User.Id)!, h.Config, Ctx.Episode(name: "Episode 2"));
        var tracks = StreamMapper.Map(UntaggedSource().MediaStreams, null);
        return Babelfin.Engine.Tests.Selection.Fx.Selector.Decide(tracks, new ItemFacts(null, null, Array.Empty<string>(), true, 1, 2), resolved.Profile, null, resolved.Manual);
    }

    [Fact]
    public void FullSubtitlesWithOnlyUntaggedTracksAreLeftToJellyfinAsUnlabelled()
    {
        using var h = UntaggedHarness();
        var decision = NextEpisode(h);
        Assert.Equal(1, decision.AudioIndex);
        Assert.True(decision.SubtitlesLeftToVideo);
        Assert.True(decision.SubtitlesLeftUnlabelled);
    }

    [Fact]
    public async Task UntaggedSubtitlesLeftToJellyfinAreNeitherReplacedNorCorrected()
    {
        using var h = UntaggedHarness(englishAudio: true);
        h.Config.FindAppMode("Boundary Oracle")!.Mode = AppModeKind.ReplaceUnlessManual;
        h.Config.CorrectAfterStart = CorrectAfterStartMode.On;

        // The app asks for English audio and the second untagged track: the audio is replaced, the subtitles are not.
        var request = await h.Request(h.First, 4, 3);
        Assert.Equal(1, request.ActionArguments["audioStreamIndex"]);
        Assert.Equal(3, request.ActionArguments["subtitleStreamIndex"]);
        var play = h.Registry.Get(h.Session.Id)!;
        Assert.Equal(2, play.ChoiceSubtitle);
        Assert.Equal(2, play.ExpectedSubtitle);

        h.Report(h.First, 1, 3);
        h.Now = T0.AddSeconds(2);
        h.Report(h.First, 1, 3);
        Assert.Empty(h.Commands);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);
    }

    [Fact]
    public async Task APickOfTheOtherUntaggedTrackDuringPlayIsRememberedForTheNextEpisode()
    {
        using var h = UntaggedHarness();
        h.Config.CorrectAfterStart = CorrectAfterStartMode.On;
        await h.Request(h.First);
        h.Report(h.First, 1, 2);
        h.Now = T0.AddSeconds(60);
        h.Report(h.First, 1, 3);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);
        h.Settle(h.First, 1, 3);

        var memory = Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!;
        Assert.False(memory.SubtitlesOff);
        Assert.NotNull(memory.Subtitle);
        Assert.Empty(h.Commands);

        var next = NextEpisode(h);
        Assert.Equal(3, next.SubtitleIndex);
        Assert.False(next.SubtitlesLeftToVideo);
    }

    [Fact]
    public async Task TurningUntaggedSubtitlesOffDuringPlayIsRememberedAsOff()
    {
        using var h = UntaggedHarness();
        await h.Request(h.First);
        h.Report(h.First, 1, 2);
        h.Now = T0.AddSeconds(60);
        h.Report(h.First, 1, -1);
        h.Settle(h.First, 1, -1);

        var memory = Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!;
        Assert.True(memory.SubtitlesOff);
        var next = NextEpisode(h);
        Assert.Null(next.SubtitleIndex);
        Assert.False(next.SubtitlesLeftToVideo);
    }

    // No PlaybackInfo from the app: the monitor takes Jellyfin's default as the choice, never trusts or corrects the subtitles.
    [Fact]
    public void WithoutPlaybackInfoTheMonitorStillRemembersAndNeverCorrectsUntaggedSubtitles()
    {
        using var h = UntaggedHarness();
        h.Config.CorrectAfterStart = CorrectAfterStartMode.On;
        h.Report(h.First, 1, 3);
        var play = h.Registry.Get(h.Session.Id)!;
        Assert.Equal(2, play.ChoiceSubtitle);
        Assert.False(play.Trusted);
        Assert.Empty(h.Commands);

        h.Now = T0.AddSeconds(60);
        h.Report(h.First, 1, -1);
        h.Settle(h.First, 1, -1);
        Assert.True(Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!.SubtitlesOff);
        Assert.Empty(h.Commands);
    }
}
