using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Playback;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

// A rescan during a play (an external subtitle added) renumbers the source's streams, while the app keeps the numbering it
// started with: a settled change is described as the play numbered the streams, not as the rescanned source does.
public sealed partial class PlaybackBoundaryAdversarialTests
{
    // English and Japanese audio at 1 and 2, English and Japanese subtitles at 3 and 4; Jellyfin plays 2/3.
    private static MediaSourceInfo NumberedSource() => new()
    {
        Id = "oracle-source", DefaultAudioStreamIndex = 2, DefaultSubtitleStreamIndex = 3,
        MediaStreams = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
            new() { Index = 1, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2 },
            new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "srt", Title = "Full dialogue" },
            new() { Index = 4, Type = MediaStreamType.Subtitle, Language = "jpn", Codec = "srt", Title = "Full dialogue" },
        },
    };

    // The same file after a rescan found an external Spanish subtitle: Jellyfin puts it first and shifts every embedded stream,
    // so 4 is now the English subtitle.
    private static MediaSourceInfo RenumberedSource() => new()
    {
        Id = "oracle-source", DefaultAudioStreamIndex = 3, DefaultSubtitleStreamIndex = 4,
        MediaStreams = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
            new() { Index = 1, Type = MediaStreamType.Subtitle, Language = "spa", Codec = "srt", IsExternal = true, Path = "/media/Show/Episode.spa.srt" },
            new() { Index = 2, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2 },
            new() { Index = 3, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            new() { Index = 4, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "srt", Title = "Full dialogue" },
            new() { Index = 5, Type = MediaStreamType.Subtitle, Language = "jpn", Codec = "srt", Title = "Full dialogue" },
        },
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARescanThatRenumbersTheStreamsBeforeAChangeSettlesRemembersTheTrackThePersonPicked(bool playbackInfo)
    {
        using var h = new Harness { NewSource = NumberedSource, Choice = new TrackDecision(2, 3, Array.Empty<string>()) };
        if (playbackInfo) await h.Request(h.First);
        h.Report(h.First, 2, 3);
        Assert.NotNull(h.Registry.Get(h.Session.Id)!.Streams);

        h.Now = T0.AddSeconds(60);
        h.Report(h.First, 2, 4);
        Assert.Empty(h.Store.TryGet(h.User.Id)!.Overrides);

        // The library rescan lands before the change settles; the app keeps reporting its old numbering.
        h.NewSource = RenumberedSource;
        h.Settle(h.First, 2, 4);

        var memory = Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!;
        Assert.False(memory.SubtitlesOff);
        Assert.Equal("ja", memory.Subtitle!.Language);
        Assert.Null(memory.Audio);
    }

    [Fact]
    public async Task WithoutARescanTheRememberedTrackIsWhatTheSourceDescribes()
    {
        // The flow of AChangeStillSelectedOneSettlePeriodLaterIsRemembered: French audio at 5 is remembered.
        using var h = new Harness();
        await h.Request(h.First);
        h.Report(h.First, 2, 4);
        Assert.NotNull(h.Registry.Get(h.Session.Id)!.Streams);
        h.Now = T0.AddSeconds(60);
        h.Report(h.First, 5, 4);
        h.Settle(h.First, 5, 4);

        var stored = Assert.Single(h.Store.TryGet(h.User.Id)!.Overrides).Manual!.Audio!;
        var expected = RememberedTrack.From(TrackComparer.Describe(Source(), 5, TrackType.Audio)!);
        Assert.Equal("fr", stored.Language);
        Assert.Equal(
            (expected.Language, expected.Variety, expected.Kind, expected.Title, expected.Codec, expected.Channels),
            (stored.Language, stored.Variety, stored.Kind, stored.Title, stored.Codec, stored.Channels));
    }

    [Fact]
    public void ASnapshotDescribesEveryTrackExactlyAsTheSourceDoes()
    {
        var sources = new[] { Source(), NumberedSource(), RenumberedSource(), UntaggedSource(true) };
        sources[2].Path = "/media/Show/Episode.mkv";
        foreach (var source in sources)
        {
            var streams = PlayStreams.Of(source)!;
            Assert.Equal(PlayStreams.FingerprintOf(source), streams.Fingerprint);
            foreach (var type in new[] { TrackType.Audio, TrackType.Subtitle })
            {
                foreach (var index in new int?[] { null, -1, 0, 1, 2, 3, 4, 5, 6 })
                {
                    Assert.Equal(TrackComparer.Describe(source, index, type), streams.Describe(index, type));
                }
            }
        }

        Assert.NotEqual(PlayStreams.FingerprintOf(NumberedSource()), PlayStreams.FingerprintOf(RenumberedSource()));
        Assert.Null(PlayStreams.Of(null));
    }

    [Fact]
    public void TheSnapshotIsImmutableClearedByResetPlayAndNotTiedToItsCopies()
    {
        var source = NumberedSource();
        var streams = PlayStreams.Of(source)!;
        // A change to the source after the snapshot does not reach it.
        source.MediaStreams[4].Language = "spa";
        Assert.Equal("ja", streams.Describe(4, TrackType.Subtitle)!.Language);
        Assert.Equal(4, streams.Count);

        // Nothing in a snapshot can change once it is taken.
        var type = typeof(PlayStreams);
        Assert.All(type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic), f => Assert.True(f.IsInitOnly, f.Name));
        Assert.All(type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic), p => Assert.Null(p.SetMethod));

        var record = new PlayRecord { SessionId = "s", MediaSourceId = source.Id, Streams = streams, Playing = true };
        var copy = record.Clone();
        Assert.Same(streams, copy.Streams);
        copy.Streams = null;
        copy.ResetPlay();
        Assert.Same(streams, record.Streams);

        record.ResetPlay();
        Assert.Null(record.Streams);
        Assert.Null(record.MediaSourceId);
    }

    [Fact]
    public async Task ANewPlayTakesItsOwnSnapshot()
    {
        using var h = new Harness { NewSource = NumberedSource, Choice = new TrackDecision(2, 3, Array.Empty<string>()) };
        await h.Request(h.First);
        h.Report(h.First, 2, 3);
        var first = h.Registry.Get(h.Session.Id)!.Streams!;
        h.Now = T0.AddMinutes(1);
        h.Stop(h.First);
        Assert.Null(h.Registry.Get(h.Session.Id)!.Streams);

        h.NewSource = RenumberedSource;
        h.Now = T0.AddMinutes(2);
        await h.Request(h.First);
        var second = h.Registry.Get(h.Session.Id)!.Streams!;
        Assert.NotEqual(first.Fingerprint, second.Fingerprint);
        Assert.Equal(PlayStreams.FingerprintOf(RenumberedSource()), second.Fingerprint);
    }
}
