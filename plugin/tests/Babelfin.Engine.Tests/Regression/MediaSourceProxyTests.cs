using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Storage;
using Jellyfin.Plugin.Babelfin.Web;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// The runtime-built media source manager wrapper: no Babelfin type implements Jellyfin's interface, every member reaches the
/// inner manager unchanged except the ones Babelfin acts on, exceptions keep their type, and a member Jellyfin changed passes
/// through. Also whether Jellyfin really hands the wrapper out, and the startup contract probe.
/// </summary>
[Collection("Babelfin process globals")]
public sealed class MediaSourceProxyTests : IDisposable
{
    private static readonly FieldInfo PluginInstance = typeof(Plugin).GetField("<Instance>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!;
    private readonly Plugin? _previous = Plugin.Instance;

    public MediaSourceProxyTests()
    {
        // No configuration: another test's dry run must not stop the wrapper from writing.
        PluginInstance.SetValue(null, null);
    }

    public void Dispose() => PluginInstance.SetValue(null, _previous);

    [Fact]
    public void NoBabelfinTypeImplementsTheMediaSourceManagerInterface()
    {
        var implementing = typeof(Plugin).Assembly.GetTypes().Where(t => typeof(IMediaSourceManager).IsAssignableFrom(t)).Select(t => t.FullName).ToList();
        Assert.Empty(implementing);
    }

    [Fact]
    public async Task EveryMemberReachesTheInnerManagerWithTheSameArgumentsAndNonInterceptedResultsComeBackUnchanged()
    {
        var (inner, recorder) = RecordingManager.Create();
        var proxy = BabelfinMediaSourceProxy.Create(inner, Decider(), new DecoratorStats(), new ListLogger());
        var members = InterceptedMembers.Current;
        var methods = typeof(IMediaSourceManager).GetMethods();
        Assert.NotEmpty(methods);
        foreach (var method in methods)
        {
            var args = method.GetParameters().Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
            var before = recorder.Calls.Count;
            var result = method.Invoke(proxy, (object?[])args.Clone());
            if (result is Task task)
            {
                await task;
            }

            Assert.Equal(before + 1, recorder.Calls.Count);
            var call = recorder.Calls[^1];
            Assert.Equal(method.Name, call.Method.Name);
            Assert.Equal(method.MetadataToken, call.Method.MetadataToken);
            Assert.Equal(method.Module, call.Method.Module);
            Assert.Equal(args, call.Args);

            var intercepted = new[] { members.GetPlaybackMediaSources, members.GetStaticMediaSources, members.SetDefaultAudioAndSubtitleStreamIndices, members.OpenLiveStream }
                .Any(m => InterceptedMembers.Same(method, m));
            if (intercepted)
            {
                continue;
            }

            var returned = recorder.Returned[^1];
            if (method.ReturnType.IsValueType)
            {
                Assert.Equal(returned, result);
            }
            else
            {
                // The very object the inner manager returned, Task instances included.
                Assert.Same(returned, result);
            }
        }
    }

    [Fact]
    public async Task TheMethodInfoDispatchProxyHandsOverMatchesTheResolvedMembersAndOverloadsDoNot()
    {
        var members = InterceptedMembers.Resolve();
        Assert.Empty(members.Unresolved);
        var (inner, recorder) = RecordingManager.Create();
        inner.GetStaticMediaSources(new Movie(), true, null);
        await inner.GetPlaybackMediaSources(new Movie(), NewUser(), false, false, CancellationToken.None);
        inner.SetDefaultAudioAndSubtitleStreamIndices(new Movie(), new MediaSourceInfo(), NewUser());
        await inner.OpenLiveStream(new LiveStreamRequest(), CancellationToken.None);
        Assert.True(InterceptedMembers.Same(recorder.Calls[0].Method, members.GetStaticMediaSources));
        Assert.True(InterceptedMembers.Same(recorder.Calls[1].Method, members.GetPlaybackMediaSources));
        Assert.True(InterceptedMembers.Same(recorder.Calls[2].Method, members.SetDefaultAudioAndSubtitleStreamIndices));
        Assert.True(InterceptedMembers.Same(recorder.Calls[3].Method, members.OpenLiveStream));
        Assert.False(InterceptedMembers.Same(recorder.Calls[0].Method, members.GetPlaybackMediaSources));

        var byId = typeof(IMediaSourceManager).GetMethod(nameof(IMediaSourceManager.GetMediaStreams), new[] { typeof(Guid) })!;
        var byQuery = typeof(IMediaSourceManager).GetMethod(nameof(IMediaSourceManager.GetMediaStreams), new[] { typeof(MediaStreamQuery) })!;
        Assert.True(InterceptedMembers.Same(byId, byId));
        Assert.False(InterceptedMembers.Same(byId, byQuery));
        Assert.False(InterceptedMembers.Same(byId, null));
    }

    [Fact]
    public void ExactSignatureLookupRejectsAChangedReturnOrParameterType()
    {
        Assert.NotNull(InterceptedMembers.Exact(typeof(IMediaSourceManager), "GetStaticMediaSources", typeof(IReadOnlyList<MediaSourceInfo>), typeof(BaseItem), typeof(bool), typeof(User)));
        Assert.Null(InterceptedMembers.Exact(typeof(IMediaSourceManager), "GetStaticMediaSources", typeof(List<MediaSourceInfo>), typeof(BaseItem), typeof(bool), typeof(User)));
        Assert.Null(InterceptedMembers.Exact(typeof(IMediaSourceManager), "GetStaticMediaSources", typeof(IReadOnlyList<MediaSourceInfo>), typeof(BaseItem), typeof(bool)));
        Assert.Null(InterceptedMembers.Exact(typeof(IMediaSourceManager), "GetStaticMediaSources", typeof(IReadOnlyList<MediaSourceInfo>), typeof(BaseItem), typeof(bool), typeof(object)));
    }

    [Fact]
    public async Task EachInterceptedMemberAppliesTheChoice()
    {
        var item = new Movie { Id = Guid.NewGuid() };
        var user = NewUser();

        var staticSource = Source("static");
        var stats = new DecoratorStats();
        var proxy = Proxy(stats, (method, _) => method.Name == "GetStaticMediaSources" ? new[] { staticSource } : null);
        Assert.Same(staticSource, Assert.Single(proxy.GetStaticMediaSources(item, true, user)));
        AssertIndices(2, 4, staticSource);
        Assert.Equal(1, stats.StaticCalls);

        var playbackSource = Source("playback");
        proxy = Proxy(stats, (method, _) => method.Name == "GetPlaybackMediaSources" ? Task.FromResult<IReadOnlyList<MediaSourceInfo>>(new[] { playbackSource }) : null);
        Assert.Same(playbackSource, Assert.Single(await proxy.GetPlaybackMediaSources(item, user, true, true, CancellationToken.None)));
        AssertIndices(2, 4, playbackSource);
        Assert.Equal(1, stats.PlaybackCalls);

        var defaultsSource = Source("defaults");
        var innerSetDefaults = 0;
        proxy = Proxy(stats, (method, _) =>
        {
            if (method.Name == "SetDefaultAudioAndSubtitleStreamIndices")
            {
                innerSetDefaults++;
            }

            return null;
        });
        proxy.SetDefaultAudioAndSubtitleStreamIndices(item, defaultsSource, user);
        Assert.Equal(1, innerSetDefaults);
        AssertIndices(2, 4, defaultsSource);
        Assert.Equal(1, stats.SetDefaultsCalls);

        // Without a person nothing is applied, as before.
        var anonymous = Source("anonymous");
        proxy = Proxy(stats, (method, _) => method.Name == "GetStaticMediaSources" ? new[] { anonymous } : null);
        proxy.GetStaticMediaSources(item, true, null);
        AssertIndices(1, -1, anonymous);
        Assert.Equal(1, stats.StaticCalls);
    }

    [Fact]
    public async Task AnOpenedSourceOfAnEligibleItemGetsTheChoiceAndTheResponseIsInnersOwn()
    {
        var open = new OpenFixture();
        var response = await open.Proxy.OpenLiveStream(new LiveStreamRequest { UserId = open.User.Id, ItemId = open.Item.Id }, CancellationToken.None);
        Assert.Same(open.Response, response);
        AssertIndices(2, 4, open.Source);
        Assert.Equal(1, open.Stats.SetDefaultsCalls);
        Assert.Equal(DecisionOutcome.Applied, open.Stats.GetDecision(open.User.Id, open.Item.Id, open.Source.Id)!.Outcome);
    }

    [Theory]
    [InlineData("no user id")]
    [InlineData("no item id")]
    [InlineData("unknown user")]
    [InlineData("unknown item")]
    [InlineData("live tv")]
    public async Task AnOpenedSourceIsLeftAsJellyfinMadeIt(string situation)
    {
        var open = new OpenFixture();
        if (situation == "live tv")
        {
            open.Item = new LiveTvChannel { Id = open.Item.Id };
        }

        var request = new LiveStreamRequest
        {
            UserId = situation switch { "no user id" => Guid.Empty, "unknown user" => Guid.NewGuid(), _ => open.User.Id },
            ItemId = situation switch { "no item id" => Guid.Empty, "unknown item" => Guid.NewGuid(), _ => open.Item.Id },
        };
        var response = await open.Proxy.OpenLiveStream(request, CancellationToken.None);
        Assert.Same(open.Response, response);
        AssertIndices(1, -1, open.Source);
        Assert.Equal(0, open.DeciderCalls);
        Assert.Equal(0, open.Stats.SetDefaultsCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailureInBabelfinsPartNeverFailsTheOpen(bool lookupFails)
    {
        var open = new OpenFixture { DeciderThrows = !lookupFails, UserLookupThrows = lookupFails };
        var response = await open.Proxy.OpenLiveStream(new LiveStreamRequest { UserId = open.User.Id, ItemId = open.Item.Id }, CancellationToken.None);
        Assert.Same(open.Response, response);
        AssertIndices(1, -1, open.Source);
        Assert.Equal(1, open.Stats.Errors);
        Assert.Contains(open.Logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("[Babelfin] Couldn't choose tracks", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithoutServicesAnOpenPassesThroughTheInnerTaskItself()
    {
        var response = new LiveStreamResponse(Source("open"));
        var opening = Task.FromResult(response);
        var proxy = BabelfinMediaSourceProxy.Create(
            CallProxy.Create<IMediaSourceManager>((method, _) => method.Name == "OpenLiveStream" ? opening : null).Proxy,
            Decider(),
            new DecoratorStats(),
            new ListLogger());
        var returned = proxy.OpenLiveStream(new LiveStreamRequest { UserId = Guid.NewGuid(), ItemId = Guid.NewGuid() }, CancellationToken.None);
        Assert.Same(opening, returned);
        Assert.Same(response, await returned);
    }

    [Fact]
    public void ASynchronousExceptionKeepsItsTypeAndInstance()
    {
        var thrown = new ArgumentException("Jellyfin refuses this item");
        var proxy = Proxy(new DecoratorStats(), (method, _) => method.Name is "GetStaticMediaSources" or "GetPathProtocol" ? throw thrown : null);
        Assert.Same(thrown, Assert.Throws<ArgumentException>(() => proxy.GetStaticMediaSources(new Movie(), true, NewUser())));
        Assert.Same(thrown, Assert.Throws<ArgumentException>(() => proxy.GetPathProtocol("/media/x.mkv")));
    }

    [Fact]
    public async Task AFaultedOrCancelledPlaybackLookupSurfacesAsBefore()
    {
        var thrown = new InvalidOperationException("probe failed");
        var proxy = Proxy(new DecoratorStats(), (method, _) => method.Name == "GetPlaybackMediaSources" ? Task.FromException<IReadOnlyList<MediaSourceInfo>>(thrown) : null);
        Assert.Same(thrown, await Assert.ThrowsAsync<InvalidOperationException>(() => proxy.GetPlaybackMediaSources(new Movie(), NewUser(), true, true, CancellationToken.None)));

        // A synchronous throw from the inner manager arrives through the task, as it did from the hand-written async method.
        proxy = Proxy(new DecoratorStats(), (method, _) => method.Name == "GetPlaybackMediaSources" ? throw thrown : null);
        var faulted = proxy.GetPlaybackMediaSources(new Movie(), NewUser(), true, true, CancellationToken.None);
        Assert.True(faulted.IsFaulted);
        Assert.Same(thrown, await Assert.ThrowsAsync<InvalidOperationException>(() => faulted));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        proxy = Proxy(new DecoratorStats(), (method, _) => method.Name == "GetPlaybackMediaSources" ? Task.FromCanceled<IReadOnlyList<MediaSourceInfo>>(cancelled.Token) : null);
        var task = proxy.GetPlaybackMediaSources(new Movie(), NewUser(), true, true, cancelled.Token);
        await Assert.ThrowsAsync<TaskCanceledException>(() => task);
        Assert.True(task.IsCanceled);
    }

    [Fact]
    public async Task AFaultedOpenSurfacesAsBefore()
    {
        var thrown = new InvalidOperationException("tuner busy");
        var open = new OpenFixture { Opening = Task.FromException<LiveStreamResponse>(thrown) };
        Assert.Same(thrown, await Assert.ThrowsAsync<InvalidOperationException>(() => open.Proxy.OpenLiveStream(new LiveStreamRequest { UserId = open.User.Id, ItemId = open.Item.Id }, CancellationToken.None)));
        Assert.Equal(0, open.DeciderCalls);
    }

    [Theory]
    [InlineData(InterceptedMembers.GetStaticMediaSourcesName)]
    [InlineData(InterceptedMembers.GetPlaybackMediaSourcesName)]
    [InlineData(InterceptedMembers.SetDefaultAudioAndSubtitleStreamIndicesName)]
    [InlineData(InterceptedMembers.OpenLiveStreamName)]
    public async Task AMemberJellyfinChangedPassesThroughWithOneWarning(string name)
    {
        var source = Source("changed");
        var response = new LiveStreamResponse(source);
        var opening = Task.FromResult(response);
        var playback = Task.FromResult<IReadOnlyList<MediaSourceInfo>>(new[] { source });
        var list = new[] { source };
        var deciderCalls = 0;
        var decider = CallProxy.Create<ITrackDecider>((_, _) => { deciderCalls++; return new TrackDecision(2, 4, Array.Empty<string>()); }).Proxy;
        var (inner, recorder) = CallProxy.Create<IMediaSourceManager>((method, _) => method.Name switch
        {
            "GetStaticMediaSources" => list,
            "GetPlaybackMediaSources" => playback,
            "OpenLiveStream" => opening,
            _ => null,
        });
        var stats = new DecoratorStats();
        var logger = new ListLogger();
        var user = NewUser();
        var item = new Movie { Id = Guid.NewGuid() };
        var services = new Services(
            CallProxy.Create<IUserManager>((method, _) => method.Name == "GetUserById" ? user : null).Proxy,
            CallProxy.Create<ILibraryManager>((method, _) => method.Name == "GetItemById" ? item : null).Proxy);
        var proxy = BabelfinMediaSourceProxy.Create(inner, decider, stats, logger, services, InterceptedMembers.Current.Without(name));
        for (var i = 0; i < 3; i++)
        {
            switch (name)
            {
                case InterceptedMembers.GetStaticMediaSourcesName:
                    Assert.Same(list, proxy.GetStaticMediaSources(item, true, user));
                    break;
                case InterceptedMembers.GetPlaybackMediaSourcesName:
                    Assert.Same(playback, proxy.GetPlaybackMediaSources(item, user, true, true, CancellationToken.None));
                    break;
                case InterceptedMembers.SetDefaultAudioAndSubtitleStreamIndicesName:
                    proxy.SetDefaultAudioAndSubtitleStreamIndices(item, source, user);
                    break;
                default:
                    Assert.Same(opening, proxy.OpenLiveStream(new LiveStreamRequest { UserId = user.Id, ItemId = item.Id }, CancellationToken.None));
                    break;
            }
        }

        await Task.Yield();
        Assert.Equal(3, recorder.Calls.Count(call => call == name));
        Assert.Equal(0, deciderCalls);
        AssertIndices(1, -1, source);
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Equal($"[Babelfin] Jellyfin changed IMediaSourceManager.{name}; Babelfin passes that call through unchanged until it is updated", warning.Message);
        Assert.Contains(stats.ContractProblems, problem => problem.Contains("IMediaSourceManager." + name, StringComparison.Ordinal));
    }

    [Fact]
    public void DisposingTheWrapperDisposesADisposableInnerManagerOnce()
    {
        var (inner, recorder) = RecordingManager.Create();
        var proxy = BabelfinMediaSourceProxy.Create(inner, Decider(), new DecoratorStats(), new ListLogger());
        ((IDisposable)proxy).Dispose();
        Assert.Equal(1, recorder.Disposed);

        // Not disposable: nothing to do, nothing thrown.
        ((IDisposable)BabelfinMediaSourceProxy.Create(CallProxy.Create<IMediaSourceManager>().Proxy, Decider(), new DecoratorStats(), new ListLogger())).Dispose();

        var services = new ServiceCollection();
        services.AddLogging();
        var (registered, registeredRecorder) = RecordingManager.Create();
        services.AddSingleton(registered);
        Assert.True(ServiceRegistrator.WrapMediaSourceManager(services, new DecoratorStats()));
        var provider = services.BuildServiceProvider();
        Assert.True(BabelfinMediaSourceProxy.IsBabelfin(provider.GetRequiredService<IMediaSourceManager>()));
        provider.Dispose();
        Assert.Equal(1, registeredRecorder.Disposed);
    }

    [Fact]
    public void ANullInnerManagerIsRejected()
    {
        Assert.Equal("inner", Assert.Throws<ArgumentNullException>(() => BabelfinMediaSourceProxy.Create(null!, Decider(), new DecoratorStats(), new ListLogger())).ParamName);
    }

    [Fact]
    public void WrappedIsTrueOnceTheWrapperIsHandedOutAndLoggedOnce()
    {
        var stats = new DecoratorStats();
        var services = new ServiceCollection();
        var capture = new CaptureProvider();
        services.AddLogging(b => b.AddProvider(capture));
        services.AddSingleton(CallProxy.Create<IMediaSourceManager>().Proxy);
        ServiceRegistrator.WrapMediaSourceManager(services, stats);
        using var provider = services.BuildServiceProvider();
        Assert.True(stats.Registered);
        Assert.False(stats.Wrapped); // Babelfin's factory hasn't run yet.
        Assert.True(BabelfinMediaSourceProxy.IsBabelfin(provider.GetRequiredService<IMediaSourceManager>()));
        Assert.True(stats.Wrapped); // Before any startup check.

        var logger = new ListLogger();
        BabelfinStartupFilter.RunStartupChecks(provider, stats, logger);
        Assert.True(stats.Wrapped);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Single(capture.Logger.Entries, e => e.Message.StartsWith("[Babelfin] Media source manager wrapped", StringComparison.Ordinal));
    }

    [Fact]
    public void WrappedIsTrueForAnotherPluginsWrapperThatKeepsBabelfinsAsItsInner()
    {
        var stats = new DecoratorStats();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(CallProxy.Create<IMediaSourceManager>().Proxy);
        ServiceRegistrator.WrapMediaSourceManager(services, stats);
        var babelfin = services.Single(d => d.ServiceType == typeof(IMediaSourceManager));
        services.Remove(babelfin);
        services.AddSingleton<IMediaSourceManager>(sp => ForeignWrapper.Wrap((IMediaSourceManager)babelfin.ImplementationFactory!(sp)));
        using var provider = services.BuildServiceProvider();
        var resolved = provider.GetRequiredService<IMediaSourceManager>();
        Assert.False(BabelfinMediaSourceProxy.IsBabelfin(resolved));
        Assert.True(stats.Wrapped);

        var logger = new ListLogger();
        BabelfinStartupFilter.RunStartupChecks(provider, stats, logger);
        Assert.True(stats.Wrapped);
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Another component", StringComparison.Ordinal));
    }

    [Fact]
    public void WrappedIsFalseWithOneWarningWhenAnotherRegistrationShadowsBabelfin()
    {
        var stats = new DecoratorStats();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(CallProxy.Create<IMediaSourceManager>().Proxy);
        ServiceRegistrator.WrapMediaSourceManager(services, stats);
        var other = CallProxy.Create<IMediaSourceManager>().Proxy;
        services.AddSingleton(other);
        using var provider = services.BuildServiceProvider();
        Assert.Same(other, provider.GetRequiredService<IMediaSourceManager>());
        Assert.True(stats.Registered);
        Assert.False(stats.Wrapped);

        var logger = new ListLogger();
        BabelfinStartupFilter.RunStartupChecks(provider, stats, logger);
        BabelfinStartupFilter.RunStartupChecks(provider, stats, logger);
        Assert.False(stats.Wrapped);
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Equal(
            $"[Babelfin] Another component replaced Jellyfin's media source manager with {other.GetType().FullName} without keeping Babelfin's wrapper; Babelfin cannot choose default tracks until that is resolved",
            warning.Message);
    }

    [Fact]
    public void NothingRegisteredIsNotWrappedAndNotReportedAsReplaced()
    {
        var stats = new DecoratorStats();
        var services = new ServiceCollection();
        services.AddLogging();
        Assert.False(ServiceRegistrator.WrapMediaSourceManager(services, stats));
        using var provider = services.BuildServiceProvider();
        var logger = new ListLogger();
        BabelfinStartupFilter.RunStartupChecks(provider, stats, logger);
        Assert.False(stats.Registered);
        Assert.False(stats.Wrapped);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void TheChainWalkFollowsInnerAtMostEightWrappersDeep()
    {
        var babelfin = BabelfinMediaSourceProxy.Create(CallProxy.Create<IMediaSourceManager>().Proxy, Decider(), new DecoratorStats(), new ListLogger());
        IMediaSourceManager outer = babelfin;
        for (var i = 0; i < MediaSourceChain.MaxSteps; i++)
        {
            outer = ForeignWrapper.Wrap(outer);
        }

        Assert.True(MediaSourceChain.ContainsBabelfin(outer));
        Assert.False(MediaSourceChain.ContainsBabelfin(ForeignWrapper.Wrap(outer)));
        Assert.False(MediaSourceChain.ContainsBabelfin(null));
        Assert.False(MediaSourceChain.ContainsBabelfin(CallProxy.Create<IMediaSourceManager>().Proxy));
    }

    [Fact]
    public void TheContractProbeReportsNothingOnACorrectServer()
    {
        var stats = new DecoratorStats();
        var logger = new ListLogger();
        var services = new ServiceCollection()
            .AddSingleton<IActionDescriptorCollectionProvider>(new Actions(PlaybackInfoAction(typeof(GoodDto))))
            .AddSingleton(new HostSettings { Resolved = true })
            .BuildServiceProvider();
        Assert.Empty(ContractProbe.Run(services, stats, logger));
        Assert.Empty(stats.ContractProblems);
        Assert.Empty(logger.Entries);
        Assert.Empty(ContractProbe.ScanSignalProblems(typeof(ILibraryManager)));
    }

    [Fact]
    public void TheContractProbeReportsEachMissingNameOnce()
    {
        // Two descriptors for the same action (two routes), both without "userId", with a body type lacking "MediaSourceId".
        var problems = ContractProbe.PlaybackInfoProblems(new[]
        {
            PlaybackInfoAction(typeof(DtoWithoutSourceId), without: "userId"),
            PlaybackInfoAction(typeof(DtoWithoutSourceId), without: "userId"),
        });
        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, p => p.Member == "the 'userId' argument of MediaInfo.GetPostedPlaybackInfo");
        Assert.Contains(problems, p => p.Member == "the 'MediaSourceId' property of MediaInfo.GetPostedPlaybackInfo's request body");
        Assert.Equal("the MediaInfo.GetPostedPlaybackInfo action", Assert.Single(ContractProbe.PlaybackInfoProblems(Array.Empty<ActionDescriptor>())).Member);
        Assert.Equal("IUserManager.IsScanRunning", Assert.Single(ContractProbe.ScanSignalProblems(typeof(IUserManager))).Member);

        var stats = new DecoratorStats();
        var logger = new ListLogger();
        var services = new ServiceCollection()
            .AddSingleton<IActionDescriptorCollectionProvider>(new Actions(PlaybackInfoAction(typeof(DtoWithoutSourceId), without: "userId")))
            .AddSingleton(new HostSettings { Resolved = true, MissingMembers = new[] { "NetworkConfiguration.BaseUrl" } })
            .BuildServiceProvider();
        Assert.Equal(3, ContractProbe.Run(services, stats, logger).Count);
        Assert.Equal(3, ContractProbe.Run(services, stats, logger).Count);
        Assert.Equal(3, stats.ContractProblems.Count);
        Assert.Equal(3, stats.ContractProblems.Distinct().Count());
        Assert.Contains(stats.ContractProblems, p => p.StartsWith("NetworkConfiguration.BaseUrl is missing", StringComparison.Ordinal));
        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.Equal(3, warnings.Count);
        Assert.Contains(warnings, w => w.Message == $"[Babelfin] Jellyfin no longer has NetworkConfiguration.BaseUrl; {ContractProbe.WebClientFeature} is off until Babelfin is updated");
    }

    [Fact]
    public void HostSettingsNamesAMissingSettingInsteadOfReadingItAsEmptySilently()
    {
        var logger = new ListLogger();
        var settings = HostSettings.Read(new FakeHost(new FakeConfiguration(new NetworkWithoutBaseUrl { RequireHttps = true })), logger);
        Assert.True(settings.Resolved);
        Assert.Equal(string.Empty, settings.BaseUrl);
        Assert.Equal(new[] { "NetworkConfiguration.BaseUrl" }, settings.MissingMembers);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("NetworkConfiguration.BaseUrl", StringComparison.Ordinal));

        var unreadable = HostSettings.Read(new object());
        Assert.False(unreadable.Resolved);
        Assert.Equal(new[] { "IServerApplicationHost.ConfigurationManager" }, unreadable.MissingMembers);
        Assert.Empty(HostSettings.Read(null).MissingMembers);
    }

    [Fact]
    public void JellyfinsOwnScanFlagStopsTheMissingTitlesReportBeforeAnyLibraryQuery()
    {
        var (library, recorder) = CallProxy.Create<ILibraryManager>((method, _) => method.Name == "get_IsScanRunning" ? true : null);
        var reason = MissingItemReporter.Readiness(library, new Services(null, null));
        Assert.Contains("scan", reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new[] { "get_IsScanRunning" }, recorder.Calls);
    }

    private static User NewUser() => new("Test", "Default", "Default") { Id = Guid.NewGuid() };

    private static void AssertIndices(int audio, int subtitle, MediaSourceInfo source)
    {
        Assert.Equal(audio, source.DefaultAudioStreamIndex);
        Assert.Equal(subtitle, source.DefaultSubtitleStreamIndex);
    }

    private static MediaSourceInfo Source(string id) => new() { Id = id, DefaultAudioStreamIndex = 1, DefaultSubtitleStreamIndex = -1 };

    private static ITrackDecider Decider() => CallProxy.Create<ITrackDecider>((_, _) => new TrackDecision(2, 4, Array.Empty<string>())).Proxy;

    private static IMediaSourceManager Proxy(DecoratorStats stats, Func<MethodInfo, object?[], object?> inner)
        => BabelfinMediaSourceProxy.Create(CallProxy.Create<IMediaSourceManager>(inner).Proxy, Decider(), stats, new ListLogger());

    private static ControllerActionDescriptor PlaybackInfoAction(Type dto, string? without = null) => new()
    {
        ControllerName = "MediaInfo",
        ActionName = "GetPostedPlaybackInfo",
        Parameters = new[] { "itemId", "userId", "audioStreamIndex", "subtitleStreamIndex", "mediaSourceId", "playbackInfoDto" }
            .Where(name => name != without)
            .Select(name => new ParameterDescriptor { Name = name, ParameterType = name == "playbackInfoDto" ? dto : typeof(object) })
            .ToList(),
    };

    /// <summary>A recording media source manager: every call with its arguments, and a fresh object returned for each.</summary>
    public class RecordingManager : DispatchProxy, IDisposable
    {
        /// <summary>Gets the calls, in order.</summary>
        public List<(MethodInfo Method, object?[] Args)> Calls { get; } = new();

        /// <summary>Gets what each call returned, in order.</summary>
        public List<object?> Returned { get; } = new();

        /// <summary>Gets how often it was disposed.</summary>
        public int Disposed { get; private set; }

        /// <summary>Creates one.</summary>
        /// <returns>The manager and its recorder.</returns>
        public static (IMediaSourceManager Manager, RecordingManager Recorder) Create()
        {
            var manager = DispatchProxy.Create<IMediaSourceManager, RecordingManager>();
            return (manager, (RecordingManager)(object)manager);
        }

        /// <inheritdoc />
        public void Dispose() => Disposed++;

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var result = Fresh(targetMethod!.ReturnType);
            Calls.Add((targetMethod, (object?[])(args ?? Array.Empty<object?>()).Clone()));
            Returned.Add(result);
            return result;
        }

        private static object? Fresh(Type type)
        {
            if (type == typeof(void))
            {
                return null;
            }

            if (type == typeof(Task))
            {
                var done = new TaskCompletionSource();
                done.SetResult();
                return done.Task;
            }

            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
            {
                // A new task instance (Task.FromResult can hand out a cached one).
                var source = Activator.CreateInstance(typeof(TaskCompletionSource<>).MakeGenericType(type.GetGenericArguments()[0]))!;
                source.GetType().GetMethod("SetResult")!.Invoke(source, new[] { Fresh(type.GetGenericArguments()[0]) });
                return source.GetType().GetProperty("Task")!.GetValue(source);
            }

            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
            {
                return Activator.CreateInstance(typeof(List<>).MakeGenericType(type.GetGenericArguments()[0]));
            }

            if (type.IsValueType)
            {
                return Activator.CreateInstance(type);
            }

            return type.IsClass && !type.IsAbstract && type.GetConstructor(Type.EmptyTypes) is not null ? Activator.CreateInstance(type) : null;
        }
    }

    /// <summary>Another plugin's wrapper that follows the "Inner" convention.</summary>
    public class ForeignWrapper : DispatchProxy
    {
        /// <summary>Gets or sets the wrapped manager.</summary>
        public IMediaSourceManager Inner { get; set; } = null!;

        /// <summary>Wraps a manager.</summary>
        /// <param name="inner">The manager.</param>
        /// <returns>The wrapper.</returns>
        public static IMediaSourceManager Wrap(IMediaSourceManager inner)
        {
            var wrapper = DispatchProxy.Create<IMediaSourceManager, ForeignWrapper>();
            ((ForeignWrapper)(object)wrapper).Inner = inner;
            return wrapper;
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod!.Invoke(Inner, args);
    }

    /// <summary>A body type with every property the PlaybackInfo filter uses.</summary>
    public sealed class GoodDto
    {
        public Guid? UserId { get; set; }

        public int? AudioStreamIndex { get; set; }

        public int? SubtitleStreamIndex { get; set; }

        public string? MediaSourceId { get; set; }

        public MediaBrowser.Model.Dlna.DeviceProfile? DeviceProfile { get; set; }

        public int? MaxStreamingBitrate { get; set; }

        public bool? EnableDirectPlay { get; set; }

        public bool? EnableDirectStream { get; set; }

        public bool? AllowVideoStreamCopy { get; set; }

        public bool? AllowAudioStreamCopy { get; set; }
    }

    /// <summary>A body type without MediaSourceId.</summary>
    public sealed class DtoWithoutSourceId
    {
        public Guid? UserId { get; set; }

        public int? AudioStreamIndex { get; set; }

        public int? SubtitleStreamIndex { get; set; }

        public MediaBrowser.Model.Dlna.DeviceProfile? DeviceProfile { get; set; }

        public int? MaxStreamingBitrate { get; set; }

        public bool? EnableDirectPlay { get; set; }

        public bool? EnableDirectStream { get; set; }

        public bool? AllowVideoStreamCopy { get; set; }

        public bool? AllowAudioStreamCopy { get; set; }
    }

    /// <summary>Shaped like Jellyfin's network configuration, without BaseUrl.</summary>
    public sealed class NetworkWithoutBaseUrl
    {
        public bool RequireHttps { get; set; }
    }

    /// <summary>Shaped like Jellyfin's configuration manager.</summary>
    public sealed class FakeConfiguration(object network)
    {
        public object GetConfiguration(string key) => key == "network" ? network : throw new ArgumentException(key);
    }

    /// <summary>Shaped like Jellyfin's application host.</summary>
    public sealed class FakeHost(FakeConfiguration configuration)
    {
        public FakeConfiguration ConfigurationManager { get; } = configuration;

        public bool ListenWithHttps => false;
    }

    private sealed class Actions(params ActionDescriptor[] actions) : IActionDescriptorCollectionProvider
    {
        public ActionDescriptorCollection ActionDescriptors { get; } = new(actions, 1);
    }

    private sealed class Services(IUserManager? users, ILibraryManager? library) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(IUserManager) ? users : serviceType == typeof(ILibraryManager) ? library : null;
    }

    /// <summary>An opened source, a person, an item and the wrapper with services to look them up.</summary>
    private sealed class OpenFixture
    {
        internal OpenFixture()
        {
            Response = new LiveStreamResponse(Source);
            Opening = Task.FromResult(Response);
        }

        internal readonly DecoratorStats Stats = new();
        internal readonly ListLogger Logger = new();
        internal readonly User User = NewUser();
        internal readonly MediaSourceInfo Source = MediaSourceProxyTests.Source("opened");
        internal BaseItem Item = new Movie { Id = Guid.NewGuid(), Name = "Opened movie" };
        internal LiveStreamResponse Response;
        internal Task<LiveStreamResponse> Opening { get; set; }
        internal bool DeciderThrows { get; set; }
        internal bool UserLookupThrows { get; set; }
        internal int DeciderCalls;

        internal IMediaSourceManager Proxy
        {
            get
            {
                var inner = CallProxy.Create<IMediaSourceManager>((method, _) => method.Name == "OpenLiveStream" ? Opening : null).Proxy;
                var decider = CallProxy.Create<ITrackDecider>((_, _) =>
                {
                    DeciderCalls++;
                    return DeciderThrows ? throw new InvalidOperationException("decider exploded") : new TrackDecision(2, 4, Array.Empty<string>());
                }).Proxy;
                var users = CallProxy.Create<IUserManager>((method, args) =>
                    method.Name == "GetUserById" ? (UserLookupThrows ? throw new InvalidOperationException("users unavailable") : (Guid)args[0]! == User.Id ? User : null) : null).Proxy;
                var library = CallProxy.Create<ILibraryManager>((method, args) => method.Name == "GetItemById" && (Guid)args[0]! == Item.Id ? Item : null).Proxy;
                return BabelfinMediaSourceProxy.Create(inner, decider, Stats, Logger, new Services(users, library));
            }
        }
    }

    /// <summary>Collects log entries.</summary>
    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    /// <summary>A logger provider whose loggers all write to one <see cref="ListLogger"/>.</summary>
    private sealed class CaptureProvider : ILoggerProvider
    {
        public ListLogger Logger { get; } = new();

        public ILogger CreateLogger(string categoryName) => Logger;

        public void Dispose()
        {
        }
    }
}
