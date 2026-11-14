using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Library;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// The scope that carries an app's device profile through a PlaybackInfo request: what a lookup sees inside and outside it, how
/// nested scopes answer, and that work which outlives the request, or is started while the scopes are hidden, sees none of them.
/// </summary>
public sealed class PlaybackDeviceScopeTests
{
    private static readonly PlaybackLimits Limits = new(true, 5_000_000);

    [Fact]
    public void WithNoScopeNothingApplies()
    {
        Assert.False(PlaybackDevice.TryGet(Guid.NewGuid(), "A", out var profile, out var limits));
        Assert.Null(profile);
        Assert.Same(PlaybackLimits.None, limits);
    }

    [Fact]
    public void InsideAScopeTheProfileAndLimitsApplyAndAfterItNothingDoes()
    {
        var item = Guid.NewGuid();
        var device = Profile("inside");
        using (PlaybackDevice.Open(device, Limits, item, "A"))
        {
            Assert.True(PlaybackDevice.TryGet(item, "A", out var profile, out var limits));
            Assert.Same(device, profile);
            Assert.Equal(Limits, limits);
        }

        Assert.False(PlaybackDevice.TryGet(item, "A", out var after, out var afterLimits));
        Assert.Null(after);
        Assert.Same(PlaybackLimits.None, afterLimits);
    }

    [Fact]
    public void AScopeAppliesOnlyToItsItemAndSource()
    {
        var item = Guid.NewGuid();
        using (PlaybackDevice.Open(Profile("narrow"), Limits, item, "Source-A"))
        {
            Assert.True(PlaybackDevice.TryGet(item, "source-a", out _, out _));
            Assert.False(PlaybackDevice.TryGet(item, "Source-B", out _, out _));
            Assert.False(PlaybackDevice.TryGet(item, null, out _, out _));
            Assert.False(PlaybackDevice.TryGet(Guid.NewGuid(), "Source-A", out _, out _));
        }

        using (PlaybackDevice.Open(Profile("item"), Limits, item, null))
        {
            Assert.True(PlaybackDevice.TryGet(item, "Source-B", out _, out _));
            Assert.True(PlaybackDevice.TryGet(item, null, out _, out _));
            Assert.False(PlaybackDevice.TryGet(Guid.NewGuid(), "Source-B", out _, out _));
        }

        using (PlaybackDevice.Open(Profile("any"), Limits, null, null))
        {
            Assert.True(PlaybackDevice.TryGet(Guid.NewGuid(), "anything", out _, out _));
            Assert.True(PlaybackDevice.TryGet(Guid.NewGuid(), null, out _, out _));
        }
    }

    [Fact]
    public void NestedScopesRestoreTheOuterOne()
    {
        var item = Guid.NewGuid();
        var outer = Profile("outer");
        var inner = Profile("inner");
        using (PlaybackDevice.Open(outer, PlaybackLimits.None, null, null))
        {
            using (PlaybackDevice.Open(inner, Limits, item, null))
            {
                Assert.True(PlaybackDevice.TryGet(item, "A", out var seen, out var limits));
                Assert.Same(inner, seen);
                Assert.Equal(Limits, limits);
            }

            Assert.True(PlaybackDevice.TryGet(item, "A", out var restored, out var restoredLimits));
            Assert.Same(outer, restored);
            Assert.Same(PlaybackLimits.None, restoredLimits);
        }

        Assert.False(PlaybackDevice.TryGet(item, "A", out _, out _));
    }

    [Fact]
    public void DisposingTwiceIsHarmless()
    {
        var item = Guid.NewGuid();
        var later = Profile("later");
        var first = PlaybackDevice.Open(Profile("first"), Limits, item, null);
        first.Dispose();
        using (PlaybackDevice.Open(later, Limits, item, null))
        {
            // The second dispose must not put back what the first one replaced: that would hide the scope opened since.
            first.Dispose();
            Assert.True(PlaybackDevice.TryGet(item, "A", out var seen, out _));
            Assert.Same(later, seen);
        }

        Assert.False(PlaybackDevice.TryGet(item, "A", out _, out _));
    }

    [Fact]
    public void ScopesDisposedOutOfOrderLeaveNothingVisible()
    {
        var item = Guid.NewGuid();
        var outer = PlaybackDevice.Open(null, PlaybackLimits.None, null, null);
        var inner = PlaybackDevice.Open(Profile("inner"), Limits, item, "A");
        outer.Dispose();
        Assert.False(PlaybackDevice.TryGet(item, "A", out _, out _));
        inner.Dispose();
        Assert.False(PlaybackDevice.TryGet(item, "A", out _, out _));
        Assert.False(PlaybackDevice.TryGet(item, "B", out _, out _));

        var fresh = Profile("fresh");
        using (PlaybackDevice.Open(fresh, Limits, item, null))
        {
            Assert.True(PlaybackDevice.TryGet(item, "A", out var seen, out _));
            Assert.Same(fresh, seen);
        }

        Assert.False(PlaybackDevice.TryGet(item, "A", out _, out _));
    }

    [Fact]
    public void TheWalkGoesOutwardToTheFirstMatchingScope()
    {
        var item = Guid.NewGuid();
        var device = Profile("device");
        using (PlaybackDevice.Open(null, PlaybackLimits.None, null, null))
        {
            var inner = PlaybackDevice.Open(device, Limits, item, "A");

            // Another source of the same item: the outer playback scope answers, with no profile.
            Assert.True(PlaybackDevice.TryGet(item, "B", out var other, out var otherLimits));
            Assert.Null(other);
            Assert.Same(PlaybackLimits.None, otherLimits);

            Assert.True(PlaybackDevice.TryGet(item, "A", out var own, out var ownLimits));
            Assert.Same(device, own);
            Assert.Equal(Limits, ownLimits);

            inner.Dispose();
            Assert.True(PlaybackDevice.TryGet(item, "A", out var afterInner, out _));
            Assert.Null(afterInner);
        }

        Assert.False(PlaybackDevice.TryGet(item, "A", out _, out _));
    }

    [Fact]
    public async Task AScopeOpenedInASynchronousCalleeLastsUntilTheAsyncCallerReturns()
    {
        var item = Guid.NewGuid();
        var device = Profile("callee");

        // The request handler opens the scope in a synchronous helper and awaits the rest of the request; the scope must survive
        // that await, and must not reach the code that awaited the handler.
        async Task<(bool Found, DeviceProfile? Profile, PlaybackDevice.Scope Scope)> HandleRequest()
        {
            var scope = OpenInSynchronousCallee(device, item);
            await Task.Yield();
            var found = PlaybackDevice.TryGet(item, "A", out var profile, out _);
            return (found, profile, scope);
        }

        var (found, seen, scope) = await HandleRequest();
        Assert.True(found);
        Assert.Same(device, seen);

        Assert.False(PlaybackDevice.TryGet(item, "A", out var after, out _));
        Assert.Null(after);
        scope.Dispose();
        Assert.False(PlaybackDevice.TryGet(item, "A", out _, out _));
    }

    [Fact]
    public async Task WorkStartedInsideAScopeSeesNothingOnceTheScopesAreClosed()
    {
        var item = Guid.NewGuid();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(bool Own, bool Other)> later;
        using (PlaybackDevice.Open(null, PlaybackLimits.None, null, null))
        using (PlaybackDevice.Open(Profile("device"), Limits, item, "A"))
        {
            Assert.True(await Task.Run(() => PlaybackDevice.TryGet(item, "A", out _, out _)));
            later = Task.Run(async () =>
            {
                await release.Task;
                return (PlaybackDevice.TryGet(item, "A", out _, out _), PlaybackDevice.TryGet(item, "B", out _, out _));
            });
        }

        release.SetResult();
        var (own, other) = await later;

        // The captured contexts are still those of the request; both are closed, the outer one included.
        Assert.False(own);
        Assert.False(other);
    }

    [Fact]
    public async Task WorkStartedInsideAClosedInnerScopeFallsBackToTheOpenOuterOne()
    {
        var item = Guid.NewGuid();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(bool Found, DeviceProfile? Profile)> later;
        using (PlaybackDevice.Open(null, PlaybackLimits.None, null, null))
        {
            using (PlaybackDevice.Open(Profile("device"), Limits, item, "A"))
            {
                later = Task.Run(async () =>
                {
                    await release.Task;
                    var found = PlaybackDevice.TryGet(item, "A", out var profile, out _);
                    return (found, profile);
                });
            }

            release.SetResult();
            var (seen, seenProfile) = await later;
            Assert.True(seen);
            Assert.Null(seenProfile);
        }
    }

    [Fact]
    public async Task SuppressHidesEveryScopeFromWorkStartedInsideItAndRestoresThemAfterwards()
    {
        var item = Guid.NewGuid();
        var device = Profile("device");
        using (PlaybackDevice.Open(null, PlaybackLimits.None, null, null))
        using (PlaybackDevice.Open(device, Limits, item, null))
        {
            Task<(bool Own, bool Other)> hidden;
            using (PlaybackDevice.Suppress())
            {
                Assert.False(PlaybackDevice.TryGet(item, "A", out _, out _));
                hidden = Task.Run(() => (PlaybackDevice.TryGet(item, "A", out _, out _), PlaybackDevice.TryGet(Guid.NewGuid(), "A", out _, out _)));
            }

            var (own, other) = await hidden;
            Assert.False(own);
            Assert.False(other);

            Assert.True(PlaybackDevice.TryGet(item, "A", out var restored, out _));
            Assert.Same(device, restored);
            Assert.True(await Task.Run(() => PlaybackDevice.TryGet(item, "A", out _, out _)));
        }
    }

    [Fact]
    public async Task TheDeciderSeesTheScopeThroughTheMediaSourceWrapper()
    {
        var item = new Movie { Id = Guid.NewGuid() };
        var user = new User("Test", "Default", "Default") { Id = Guid.NewGuid() };
        var source = new MediaSourceInfo { Id = "A", DefaultAudioStreamIndex = 1, DefaultSubtitleStreamIndex = -1 };
        var seen = new List<(bool Found, DeviceProfile? Profile)>();
        var inner = CallProxy.Create<IMediaSourceManager>((method, _) => method.Name switch
        {
            nameof(IMediaSourceManager.GetPlaybackMediaSources) => Later(source),
            nameof(IMediaSourceManager.GetStaticMediaSources) => new[] { source },
            _ => null,
        }).Proxy;
        var decider = CallProxy.Create<ITrackDecider>((method, args) =>
        {
            var found = PlaybackDevice.TryGet(((BaseItem)args[0]!).Id, ((MediaSourceInfo)args[1]!).Id, out var profile, out _);
            lock (seen)
            {
                seen.Add((found, profile));
            }

            return null;
        }).Proxy;
        var manager = BabelfinMediaSourceProxy.Create(inner, decider, new DecoratorStats(), NullLogger.Instance);
        var device = Profile("device");

        using (PlaybackDevice.Open(device, Limits, item.Id, null))
        {
            await manager.GetPlaybackMediaSources(item, user, true, true, CancellationToken.None);
            manager.GetStaticMediaSources(item, true, user);
        }

        await manager.GetPlaybackMediaSources(item, user, true, true, CancellationToken.None);
        manager.GetStaticMediaSources(item, true, user);

        Assert.Equal(4, seen.Count);
        Assert.True(seen[0].Found);
        Assert.Same(device, seen[0].Profile);
        Assert.True(seen[1].Found);
        Assert.Same(device, seen[1].Profile);
        Assert.False(seen[2].Found);
        Assert.Null(seen[2].Profile);
        Assert.False(seen[3].Found);
        Assert.Null(seen[3].Profile);
    }

    // Completes on another turn of the scheduler, so the wrapper applies its choice in an await continuation.
    private static async Task<IReadOnlyList<MediaSourceInfo>> Later(MediaSourceInfo source)
    {
        await Task.Yield();
        return new[] { source };
    }

    // Synchronous on purpose: a synchronous method does not restore the async-local value when it returns, so its caller keeps the scope.
    private static PlaybackDevice.Scope OpenInSynchronousCallee(DeviceProfile device, Guid item) => PlaybackDevice.Open(device, Limits, item, null);

    private static DeviceProfile Profile(string name) => new() { Name = name };
}
