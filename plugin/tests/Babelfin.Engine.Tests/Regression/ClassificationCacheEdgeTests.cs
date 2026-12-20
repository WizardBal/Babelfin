using System;
using System.Collections.Generic;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Babelfin.Engine.Tests.Selection.Fx;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// Parallel-safe edge-case tests for <see cref="ClassifiedTrackCache"/> invalidation under the same sourceId (E3 #14–18).
/// </summary>
public sealed class ClassificationCacheEdgeTests
{
    private static TrackSelector NewSelector() => new EngineServices(null).Selector;

    // #14: Same sourceId + SAME track Count when external .srt is replaced in-place by .ass (different ExternalPath/Codec/Title).
    [Fact]
    public void SameSourceIdAndSameTrackCountReclassifiesWhenExternalSrtReplacedInPlaceByAss()
    {
        var selector = NewSelector();
        var profile = OriginalAudio("en");
        var facts = Item("ja");

        var withSrt = new[]
        {
            Audio(1, "jpn"),
            Sub(2, "eng", title: "English", codec: "subrip", external: true, fileName: ".en.srt") with
            {
                ExternalPath = "/media/Movies/Broly.en.srt",
            },
        };

        var withAss = new[]
        {
            Audio(1, "jpn"),
            Sub(2, "eng", title: "Signs & Songs", codec: "ass", external: true, fileName: ".en.signs.ass") with
            {
                ExternalPath = "/media/Movies/Broly.en.signs.ass",
            },
        };

        Assert.Equal(withSrt.Length, withAss.Length);

        var before = selector.Decide(withSrt, facts, profile, sourceId: "broly-src");
        var after = selector.Decide(withAss, facts, profile, sourceId: "broly-src");

        Assert.NotSame(before.Tracks, after.Tracks);
        Assert.Equal(SubtitleKind.Full, before.Tracks[1].SubtitleKind);
        Assert.Equal(2, before.SubtitleIndex);
        Assert.Equal(SubtitleKind.Partial, after.Tracks[1].SubtitleKind);
        Assert.Null(after.SubtitleIndex);
    }

    // #15: Same sourceId + identical tracks in DIFFERENT order (e.g. external sub moves from end to front) -> cache misses.
    [Fact]
    public void SameSourceIdWithIdenticalTracksInDifferentOrderInvalidatesCache()
    {
        var selector = NewSelector();
        var profile = OriginalAudio("en");
        var facts = Item("ja");

        var audio = Audio(1, "jpn");
        var spanish = Sub(2, "spa", codec: "subrip");
        var englishExternal = Sub(3, "eng", codec: "subrip", external: true, fileName: ".en.srt") with
        {
            ExternalPath = "/media/Movies/Broly.en.srt",
        };

        var originalOrder = new[] { audio, spanish, englishExternal };
        var reorderedSameTracks = new[] { englishExternal, audio, spanish };
        var renumberedToIndexZero = new[]
        {
            englishExternal with { Index = 0 },
            audio with { Index = 2 },
            spanish with { Index = 3 },
        };

        var first = selector.Decide(originalOrder, facts, profile, sourceId: "reorder-src");
        var second = selector.Decide(reorderedSameTracks, facts, profile, sourceId: "reorder-src");
        var third = selector.Decide(renumberedToIndexZero, facts, profile, sourceId: "reorder-src");

        Assert.NotSame(first.Tracks, second.Tracks);
        Assert.NotSame(second.Tracks, third.Tracks);
        Assert.Equal(3, first.SubtitleIndex);
        Assert.Equal(3, second.SubtitleIndex);
        Assert.Equal(0, third.SubtitleIndex);
        Assert.Equal(2, third.AudioIndex);
    }

    // #16: Same sourceId when external subtitle is REMOVED (Count 3 -> 2) -> cache misses and drops stale track.
    [Fact]
    public void SameSourceIdWhenExternalSubtitleRemovedInvalidatesAndDropsStaleTrack()
    {
        var selector = NewSelector();
        var profile = OriginalAudio("en");
        var facts = Item("ja");

        var withExternal = new[]
        {
            Audio(1, "jpn"),
            Sub(2, "spa", codec: "subrip"),
            Sub(3, "eng", codec: "subrip", external: true, fileName: ".eng.srt") with
            {
                ExternalPath = "/media/Movies/Broly.eng.srt",
            },
        };
        var withoutExternal = new[]
        {
            Audio(1, "jpn"),
            Sub(2, "spa", codec: "subrip"),
        };

        var before = selector.Decide(withExternal, facts, profile, sourceId: "remove-src");
        var after = selector.Decide(withoutExternal, facts, profile, sourceId: "remove-src");

        Assert.NotSame(before.Tracks, after.Tracks);
        Assert.Equal(3, before.Tracks.Count);
        Assert.Equal(3, before.SubtitleIndex);
        Assert.Equal(2, after.Tracks.Count);
        Assert.Null(after.SubtitleIndex);
        Assert.DoesNotContain(after.Tracks, t => t.Track.Index == 3);
    }

    // #17: sourceId == null vs "" with differing track lists -> no cross-source collision.
    [Fact]
    public void NullAndEmptySourceIdWithDifferingTrackListsNeverCollide()
    {
        var selector = NewSelector();
        var profile = OriginalAudio("en");
        var facts = Item("ja");

        var englishTracks = new[] { Audio(1, "jpn"), Sub(2, "eng", codec: "subrip") };
        var frenchTracks = new[] { Audio(1, "jpn"), Sub(2, "fra", codec: "subrip") };

        var withNull = selector.Decide(englishTracks, facts, profile, sourceId: null);
        var withEmpty = selector.Decide(frenchTracks, facts, profile, sourceId: string.Empty);
        var withNullAgain = selector.Decide(englishTracks, facts, profile, sourceId: null);

        Assert.NotSame(withNull.Tracks, withEmpty.Tracks);
        Assert.Equal(2, withNull.SubtitleIndex);
        Assert.Null(withEmpty.SubtitleIndex);
        Assert.Equal("fr", withEmpty.Tracks[1].Language!.Code);
        Assert.Equal(2, withNullAgain.SubtitleIndex);
        Assert.Equal("en", withNullAgain.Tracks[1].Language!.Code);
    }

    // #18: In-place mutation of MediaSourceInfo.MediaStreams between two EngineTrackDecider.Decide calls -> immediate reclassification.
    [Fact]
    public void InPlaceMutationOfMediaSourceStreamsTriggersImmediateReclassificationThroughEngineTrackDecider()
    {
        var resolved = Ctx.Resolve(Ctx.Person(), null, Ctx.Movie(original: "ja")) with
        {
            Profile = OriginalAudio("en"),
        };
        var resolver = CallProxy.Create<IProfileResolver>((m, _) => m.Name == "Resolve" ? resolved : null).Proxy;
        var decider = new EngineTrackDecider(resolver, NullLogger<EngineTrackDecider>.Instance);
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Dragon Ball Super: Broly" };
        var user = ApiSafetyHost.Person();

        var mutableStreams = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
            new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
        };
        var source = new MediaSourceInfo
        {
            Id = "in-place-mutation-source",
            Path = "/media/Movies/Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = mutableStreams,
        };

        var first = decider.Decide(movie, source, user)!;
        Assert.Equal(1, first.AudioIndex);
        Assert.Equal(-1, first.SubtitleIndex);

        // Mutate the exact same List<MediaStream> instance in-place with zero sleep/TTL wait.
        mutableStreams.Add(new MediaStream
        {
            Index = 2,
            Type = MediaStreamType.Subtitle,
            Language = "eng",
            Codec = "subrip",
            IsExternal = true,
            Path = "/media/Movies/Broly.eng.srt",
        });

        var second = decider.Decide(movie, source, user)!;
        Assert.NotSame(first.Engine!.Tracks, second.Engine!.Tracks);
        Assert.Equal(1, second.AudioIndex);
        Assert.Equal(2, second.SubtitleIndex);
    }
}
