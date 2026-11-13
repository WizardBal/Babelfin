using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Web;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using JellyfinUser = Jellyfin.Database.Implementations.Entities.User;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>The global result filter notes served media sources without re-running lazily evaluated responses.</summary>
public sealed class ResponseRecordingTests
{
    private static readonly DateTime T0 = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid User = Guid.NewGuid();
    private static readonly Guid Item = Guid.NewGuid();

    public static TheoryData<string> DeferredShapes() => new() { "array select", "list select", "range select", "iterator", "envelope items" };

    // Jellyfin's GetSpecialFeatures and GetLocalTrailers return a deferred .Select(...) of DTO builds; MVC has already serialised it.
    [Theory]
    [MemberData(nameof(DeferredShapes))]
    public void ADeferredSequenceIsNeverEnumerated(string shape)
    {
        var (stats, source) = Create();
        var calls = 0;
        var value = Deferred(shape, source, () => calls++);

        stats.RecordResponse(User, value, "device", "Jellyfin Web");

        Assert.Equal(0, calls);
        Assert.Null(stats.GetServed(User, Item, source.Id, "device", "Jellyfin Web"));
    }

    [Theory]
    [MemberData(nameof(DeferredShapes))]
    public async Task TheGlobalResultFilterDoesNotRebuildADeferredResponse(string shape)
    {
        var (stats, source) = Create();
        var calls = 0;
        var value = Deferred(shape, source, () => calls++);

        await RunFilter(stats, new OkObjectResult(value));

        Assert.Equal(0, calls);
        Assert.Null(stats.GetServed(User, Item, source.Id, "device", "Jellyfin Web"));
    }

    [Theory]
    [InlineData("array")]
    [InlineData("list")]
    [InlineData("read-only list")]
    [InlineData("single")]
    public void MaterialisedMediaSourcesAreStillServed(string shape)
    {
        var (stats, source) = Create();
        object value = shape switch
        {
            "array" => new[] { source },
            "list" => new List<MediaSourceInfo> { source },
            "read-only list" => new List<MediaSourceInfo> { source }.AsReadOnly(),
            _ => source,
        };

        stats.RecordResponse(User, value, "device", "Jellyfin Web");

        Assert.NotNull(stats.GetServed(User, Item, source.Id, "device", "Jellyfin Web"));
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("item")]
    [InlineData("query result")]
    [InlineData("dto list")]
    public async Task ResponseEnvelopesAreStillServedThroughTheFilter(string shape)
    {
        var (stats, source) = Create();
        object value = shape switch
        {
            "anonymous" => new { MediaSources = new[] { source } },
            "item" => new BaseItemDto { MediaSources = new[] { source } },
            "query result" => new QueryResult<BaseItemDto> { Items = new[] { new BaseItemDto { MediaSources = new[] { source } } }, TotalRecordCount = 1 },
            _ => new List<BaseItemDto> { new() { MediaSources = new[] { source } } },
        };

        await RunFilter(stats, new OkObjectResult(value));

        Assert.NotNull(stats.GetServed(User, Item, source.Id, "device", "Jellyfin Web"));
    }

    // Jellyfin's MediaInfoHelper.GetPlaybackInfo returns JSON clones of the media sources (DefaultAudioIndexSource copied back by
    // position), never the decorator's instances, so a PlaybackInfo response is never recorded as served: only item responses are.
    [Fact]
    public async Task PlaybackInfoResponsesHoldJsonClonesAndAreNotServed()
    {
        var (stats, source) = Create();
        var sources = new[] { source };
        var clones = JsonSerializer.Deserialize<MediaSourceInfo[]>(JsonSerializer.SerializeToUtf8Bytes(sources))!;
        for (var i = 0; i < sources.Length; i++)
        {
            clones[i].DefaultAudioIndexSource = sources[i].DefaultAudioIndexSource;
        }

        await RunFilter(stats, new OkObjectResult(new PlaybackInfoResponse { MediaSources = clones }));
        Assert.Null(stats.GetServed(User, Item, source.Id, "device", "Jellyfin Web"));

        await RunFilter(stats, new OkObjectResult(new BaseItemDto { MediaSources = sources }));
        Assert.NotNull(stats.GetServed(User, Item, source.Id, "device", "Jellyfin Web"));
    }

    // The same split for sources that came out of the wrapper itself. An item response holds the very instances GetStaticMediaSources
    // returned (Jellyfin's DtoService copies the references); a PlaybackInfo response holds MediaInfoHelper's JSON clones of what
    // GetPlaybackMediaSources returned. Only the first is noted as served, with the indices the wrapper wrote.
    [Fact]
    public async Task ItemResponsesFromGetStaticMediaSourcesAreServedButClonedPlaybackInfoIsNot()
    {
        var stats = new DecoratorStats(() => T0);
        var person = new JellyfinUser("Recorder", "Default", "Default") { Id = User };
        var item = new Episode { Id = Item, Name = "Recorded episode" };
        var manager = WrappedManager(stats);

        var playback = await manager.GetPlaybackMediaSources(item, person, true, true, CancellationToken.None);
        var clones = JsonSerializer.Deserialize<MediaSourceInfo[]>(JsonSerializer.SerializeToUtf8Bytes(playback.ToArray()))!;
        for (var i = 0; i < clones.Length; i++)
        {
            clones[i].DefaultAudioIndexSource = playback[i].DefaultAudioIndexSource;
        }

        await RunFilter(stats, new OkObjectResult(new PlaybackInfoResponse { MediaSources = clones }));
        Assert.Equal(2, Assert.Single(clones).DefaultAudioStreamIndex);
        // The wrapper did decide for this source: the response is unserved only because it holds clones.
        Assert.NotNull(stats.GetDecision(User, Item, "source"));
        Assert.Null(stats.GetServed(User, Item, "source", "device", "Jellyfin Web"));

        var statics = manager.GetStaticMediaSources(item, true, person);
        await RunFilter(stats, new OkObjectResult(new BaseItemDto { MediaSources = statics.ToArray() }));
        var served = stats.GetServed(User, Item, "source", "device", "Jellyfin Web");
        Assert.NotNull(served);
        Assert.Equal(2, served!.JellyfinAudioIndex);
    }

    [Fact]
    public void AnUnrecordedSourceOrScalarValuesAreNotServed()
    {
        var (stats, source) = Create();
        var other = new MediaSourceInfo { Id = "other" };

        stats.RecordResponse(User, new object[] { 1, "text", DayOfWeek.Monday, other, new { Items = new[] { 1, 2 } } }, "device", "Jellyfin Web");

        Assert.Null(stats.GetServed(User, Item, source.Id, "device", "Jellyfin Web"));
        Assert.Null(stats.GetServed(User, Item, other.Id, "device", "Jellyfin Web"));
    }

    [Fact]
    public void CollectionsOfValuesOrStringsAreSkippedAndObjectArraysAreStillWalked()
    {
        var (stats, source) = Create();

        stats.RecordResponse(User, new byte[] { 1, 2, 3 }, "device", "Jellyfin Web");
        stats.RecordResponse(User, new[] { 1, 2, 3 }, "device", "Jellyfin Web");
        stats.RecordResponse(User, new[] { Guid.NewGuid() }, "device", "Jellyfin Web");
        stats.RecordResponse(User, new[] { "a", "b" }, "device", "Jellyfin Web");
        stats.RecordResponse(User, new List<string> { "a", "b" }, "device", "Jellyfin Web");
        stats.RecordResponse(User, new[] { DayOfWeek.Monday }, "device", "Jellyfin Web");
        stats.RecordResponse(User, new { Items = new List<int> { 1, 2 } }, "device", "Jellyfin Web");
        Assert.Null(stats.GetServed(User, Item, source.Id, "device", "Jellyfin Web"));

        stats.RecordResponse(User, new object[] { 1, "text", source }, "device", "Jellyfin Web");
        Assert.NotNull(stats.GetServed(User, Item, source.Id, "device", "Jellyfin Web"));
    }

    [Fact]
    public void AThrowingEnvelopeNeverReachesTheCaller()
    {
        var (stats, source) = Create();

        stats.RecordResponse(User, new Throwing(), "device", "Jellyfin Web");
        stats.RecordResponse(User, new SelfReferencing(), "device", "Jellyfin Web");
        stats.RecordResponse(User, new[] { source }, "device", "Jellyfin Web");

        Assert.NotNull(stats.GetServed(User, Item, source.Id, "device", "Jellyfin Web"));
    }

    [Fact]
    public void TheDecisionCacheStaysBoundedAndCountsUpdatesOnce()
    {
        var stats = new DecoratorStats(() => T0);
        for (var i = 0; i < DecoratorStats.DecisionCacheCap; i++)
        {
            stats.Record(User, Item, "s" + i, new DecisionRecord(T0.AddSeconds(i), 1, -1, null, DecisionOutcome.PassedThrough));
        }

        Assert.Equal(DecoratorStats.DecisionCacheCap, stats.DecisionCount);
        stats.Record(User, Item, "new", new DecisionRecord(T0.AddDays(1), 1, -1, null, DecisionOutcome.PassedThrough));
        Assert.Equal(DecoratorStats.DecisionCacheCap - (DecoratorStats.DecisionCacheCap / 10) + 1, stats.DecisionCount);
        Assert.Null(stats.GetDecision(User, Item, "s0"));
        Assert.NotNull(stats.GetDecision(User, Item, "new"));

        var count = stats.DecisionCount;
        stats.Record(User, Item, "NEW", new DecisionRecord(T0.AddDays(2), 2, -1, null, DecisionOutcome.PassedThrough));
        Assert.Equal(count, stats.DecisionCount);
        Assert.Equal(2, stats.GetDecision(User, Item, "new")!.JellyfinAudioIndex);
    }

    [Fact]
    public void ConcurrentRecordingKeepsTheDecisionCacheBounded()
    {
        var stats = new DecoratorStats(() => T0);
        Parallel.For(0, DecoratorStats.DecisionCacheCap * 5, i =>
        {
            // Every third write updates an existing entry.
            var id = i % 3 == 0 ? "s" + (i / 3) : "s" + i;
            stats.Record(User, Item, id, new DecisionRecord(T0.AddTicks(i), 1, -1, null, DecisionOutcome.PassedThrough));
        });

        // Quiescent: the next write sees an exact count and trims if needed.
        stats.Record(User, Item, "last", new DecisionRecord(T0.AddDays(1), 1, -1, null, DecisionOutcome.PassedThrough));

        Assert.InRange(stats.DecisionCount, 1, DecoratorStats.DecisionCacheCap);
        Assert.NotNull(stats.GetDecision(User, Item, "last"));
    }

    private static (DecoratorStats Stats, MediaSourceInfo Source) Create()
    {
        var stats = new DecoratorStats(() => T0);
        var source = new MediaSourceInfo { Id = "source", DefaultAudioStreamIndex = 1, DefaultSubtitleStreamIndex = -1 };
        stats.Record(User, Item, source.Id, new DecisionRecord(T0, 1, -1, null, DecisionOutcome.PassedThrough), source);
        return (stats, source);
    }

    /// <summary>Babelfin's wrapper over a manager that builds a fresh source each call (English default, Babelfin picks audio 2).</summary>
    private static IMediaSourceManager WrappedManager(DecoratorStats stats)
    {
        static MediaSourceInfo Fresh() => new()
        {
            Id = "source",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Codec = "aac", Language = "eng" },
                new() { Index = 2, Type = MediaStreamType.Audio, Codec = "aac", Language = "jpn" },
            },
        };

        var inner = CallProxy.Create<IMediaSourceManager>((method, _) => method.Name switch
        {
            nameof(IMediaSourceManager.GetPlaybackMediaSources) => Task.FromResult<IReadOnlyList<MediaSourceInfo>>(new[] { Fresh() }),
            nameof(IMediaSourceManager.GetStaticMediaSources) => new List<MediaSourceInfo> { Fresh() },
            _ => null,
        }).Proxy;
        var decider = CallProxy.Create<ITrackDecider>((_, _) => new TrackDecision(2, null, Array.Empty<string>())).Proxy;
        return BabelfinMediaSourceProxy.Create(inner, decider, stats, NullLogger.Instance);
    }

    private static object Deferred(string shape, MediaSourceInfo source, Action counted)
    {
        BaseItemDto Build(int _)
        {
            counted();
            return new BaseItemDto { MediaSources = new[] { source } };
        }

        var ids = Enumerable.Range(0, 20).ToArray();
        return shape switch
        {
            "array select" => ids.Select(Build),
            "list select" => ids.ToList().Select(Build),
            "range select" => Enumerable.Range(0, 20).Select(Build),
            "iterator" => Iterate(ids, Build),
            _ => new { Items = ids.Select(Build) },
        };
    }

    private static IEnumerable<BaseItemDto> Iterate(int[] ids, Func<int, BaseItemDto> build)
    {
        foreach (var id in ids)
        {
            yield return build(id);
        }
    }

    private static async Task RunFilter(DecoratorStats stats, IActionResult result)
    {
        using var services = new ServiceCollection().AddSingleton(stats).BuildServiceProvider();
        var http = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimsHelper.UserIdClaim, User.ToString()),
                new Claim(ClaimsHelper.DeviceIdClaim, "device"),
                new Claim(ClaimsHelper.ClientClaim, "Jellyfin Web"),
            }, "test")),
        };
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor(), new ModelStateDictionary());
        await new GuardedPlaybackInfoFilter().OnResultExecutionAsync(
            new ResultExecutingContext(action, new List<IFilterMetadata>(), result, new object()),
            () => Task.FromResult(new ResultExecutedContext(action, new List<IFilterMetadata>(), result, new object())));
    }

    private sealed class Throwing
    {
        public IReadOnlyList<MediaSourceInfo> MediaSources => throw new InvalidOperationException("Test getter failure");
    }

    private sealed class SelfReferencing
    {
        public SelfReferencing Items => this;
    }
}
