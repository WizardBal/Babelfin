using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin.Decisions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Library;

/// <summary>
/// Wraps Jellyfin's <see cref="IMediaSourceManager"/>. Every member is forwarded unchanged; when media sources are fetched for a
/// person, Babelfin's choice is written into each source afterwards (see <see cref="TrackChoiceApplier"/> for what is written). If
/// anything goes wrong the source stays exactly as Jellyfin made it.
/// </summary>
/// <remarks>
/// No type in Babelfin implements <see cref="IMediaSourceManager"/> itself: <see cref="DispatchProxy"/> builds the implementing type
/// when the server first asks for the manager, against the interface the running server has. Jellyfin loads a plugin by loading
/// every type in it, and a hand-written implementation of an interface that gained or changed a member would fail that load and
/// switch the whole plugin off ("Not supported"), before any Babelfin code could run to put people's Jellyfin settings back. Here
/// every call arrives in <see cref="Invoke"/>: four members Babelfin acts on (looked up by exact signature, see
/// <see cref="InterceptedMembers"/>) and everything else, including members a later Jellyfin adds, goes to <see cref="Inner"/>
/// with the same arguments, and its result and exceptions come back unchanged.
/// </remarks>
public class BabelfinMediaSourceProxy : DispatchProxy, IDisposable
{
    private TrackChoiceApplier _applier = null!;
    private DecoratorStats _stats = null!;
    private InterceptedMembers _members = null!;
    private IServiceProvider? _services;
    private IUserManager? _userManager;
    private ILibraryManager? _libraryManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="BabelfinMediaSourceProxy"/> class. Only <see cref="DispatchProxy"/> calls this
    /// (it requires a public parameterless constructor); use <see cref="Create(IMediaSourceManager, ITrackDecider, DecoratorStats, ILogger)"/>.
    /// </summary>
    public BabelfinMediaSourceProxy()
    {
    }

    /// <summary>Gets the wrapped media source manager.</summary>
    public IMediaSourceManager Inner { get; private set; } = null!;

    /// <summary>
    /// Wraps a media source manager.
    /// </summary>
    /// <param name="inner">Jellyfin's own media source manager (or another plugin's wrapper).</param>
    /// <param name="decider">Chooses the tracks.</param>
    /// <param name="stats">Counters and recent decisions.</param>
    /// <param name="logger">Logger.</param>
    /// <returns>The wrapper, an <see cref="IMediaSourceManager"/> that is a <see cref="BabelfinMediaSourceProxy"/>.</returns>
    public static IMediaSourceManager Create(IMediaSourceManager inner, ITrackDecider decider, DecoratorStats stats, ILogger logger)
        => Create(inner, decider, stats, logger, null, InterceptedMembers.Current);

    /// <summary>
    /// Wraps a media source manager. With <paramref name="services"/>, opened media sources get Babelfin's choice too: the person and
    /// the item are looked up through it on first use, never here (the user and library managers' graphs need this manager).
    /// </summary>
    /// <param name="inner">Jellyfin's own media source manager (or another plugin's wrapper).</param>
    /// <param name="decider">Chooses the tracks.</param>
    /// <param name="stats">Counters and recent decisions.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="services">The server's services, or null to leave opened media sources as Jellyfin made them.</param>
    /// <returns>The wrapper, an <see cref="IMediaSourceManager"/> that is a <see cref="BabelfinMediaSourceProxy"/>.</returns>
    public static IMediaSourceManager Create(IMediaSourceManager inner, ITrackDecider decider, DecoratorStats stats, ILogger logger, IServiceProvider? services)
        => Create(inner, decider, stats, logger, services, InterceptedMembers.Current);

    /// <summary>Wraps a media source manager with the given intercepted members (a test can leave one out as if Jellyfin had changed it).</summary>
    /// <param name="inner">The wrapped manager.</param>
    /// <param name="decider">Chooses the tracks.</param>
    /// <param name="stats">Counters and recent decisions.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="services">The server's services, or null.</param>
    /// <param name="members">The members Babelfin acts on.</param>
    /// <returns>The wrapper.</returns>
    internal static IMediaSourceManager Create(IMediaSourceManager inner, ITrackDecider decider, DecoratorStats stats, ILogger logger, IServiceProvider? services, InterceptedMembers members)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(members);
        var manager = DispatchProxy.Create<IMediaSourceManager, BabelfinMediaSourceProxy>();
        ((BabelfinMediaSourceProxy)(object)manager).Initialize(inner, decider, stats, logger, services, members);
        return manager;
    }

    /// <summary>Whether an object is Babelfin's wrapper (the type DispatchProxy builds derives from this class).</summary>
    /// <param name="manager">The object, typically a resolved <see cref="IMediaSourceManager"/>.</param>
    /// <returns>True when it is Babelfin's wrapper.</returns>
    public static bool IsBabelfin(object? manager) => manager is BabelfinMediaSourceProxy;

    /// <inheritdoc />
    public void Dispose()
    {
        if (Inner is IDisposable disposable)
        {
            disposable.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        var members = _members;
        if (InterceptedMembers.Same(targetMethod, members.GetPlaybackMediaSources))
        {
            return GetPlaybackMediaSourcesAsync(targetMethod, args);
        }

        if (InterceptedMembers.Same(targetMethod, members.GetStaticMediaSources))
        {
            return GetStaticMediaSources(targetMethod, args);
        }

        if (InterceptedMembers.Same(targetMethod, members.SetDefaultAudioAndSubtitleStreamIndices))
        {
            SetDefaultAudioAndSubtitleStreamIndices(targetMethod, args);
            return null;
        }

        if (InterceptedMembers.Same(targetMethod, members.OpenLiveStream))
        {
            return OpenLiveStream(targetMethod, args);
        }

        // Every other member, including any a later Jellyfin adds: same arguments, the inner manager's own result.
        return Forward(targetMethod, args);
    }

    private static T? Arg<T>(object?[]? args, int index)
        where T : class
        => args is not null && index < args.Length ? args[index] as T : null;

    private void Initialize(IMediaSourceManager inner, ITrackDecider decider, DecoratorStats stats, ILogger logger, IServiceProvider? services, InterceptedMembers members)
    {
        Inner = inner;
        _stats = stats;
        _services = services;
        _members = members;
        _applier = new TrackChoiceApplier(decider, stats, logger);
        foreach (var name in members.Unresolved)
        {
            // Once per member for this wrapper (one per server), however many calls pass through.
            logger?.LogWarning("[Babelfin] Jellyfin changed IMediaSourceManager.{Member}; Babelfin passes that call through unchanged until it is updated", name);
            stats?.AddContractProblem($"IMediaSourceManager.{name}: Jellyfin changed this member; Babelfin passes that call through unchanged");
        }
    }

    /// <summary>
    /// Calls the inner manager. Reflection wraps whatever the member throws in a <see cref="TargetInvocationException"/>; callers
    /// catch specific types (Jellyfin catches an <see cref="ArgumentException"/> from GetStaticMediaSources, for one), so the original
    /// exception is rethrown with its own stack trace.
    /// </summary>
    private object? Forward(MethodInfo method, object?[]? args)
    {
        try
        {
            return method.Invoke(Inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw; // Not reached: Throw() always throws.
        }
    }

    // GetPlaybackMediaSources(BaseItem item, User user, bool allowMediaProbe, bool enablePathSubstitution, CancellationToken cancellationToken).
    // The inner call runs inside this async method, so a synchronous throw, a faulted task and a cancelled task all reach the caller
    // through the returned task, as they did when this was a hand-written async method.
    private async Task<IReadOnlyList<MediaSourceInfo>> GetPlaybackMediaSourcesAsync(MethodInfo method, object?[]? args)
    {
        var sources = await ((Task<IReadOnlyList<MediaSourceInfo>>)Forward(method, args)!).ConfigureAwait(false);
        var user = Arg<User>(args, 1);
        if (user is not null)
        {
            // The inner manager already applied Jellyfin's defaults; applying Babelfin's again is idempotent.
            _stats.CountPlayback();
            _applier.ApplyAll(Arg<BaseItem>(args, 0), sources, user);
        }

        return sources;
    }

    // GetStaticMediaSources(BaseItem item, bool enablePathSubstitution, User? user = null): the inner manager's own list, changed in place.
    private object? GetStaticMediaSources(MethodInfo method, object?[]? args)
    {
        var result = Forward(method, args);
        var user = Arg<User>(args, 2);
        if (user is not null)
        {
            _stats.CountStatic();
            _applier.ApplyAll(Arg<BaseItem>(args, 0), result as IReadOnlyList<MediaSourceInfo>, user);
        }

        return result;
    }

    // SetDefaultAudioAndSubtitleStreamIndices(BaseItem item, MediaSourceInfo source, User user).
    private void SetDefaultAudioAndSubtitleStreamIndices(MethodInfo method, object?[]? args)
    {
        Forward(method, args);
        var user = Arg<User>(args, 2);
        if (user is not null)
        {
            ApplyDefaults(Arg<BaseItem>(args, 0), Arg<MediaSourceInfo>(args, 1), user);
        }
    }

    // What the SetDefaultAudioAndSubtitleStreamIndices interception adds after Jellyfin's own defaults.
    private void ApplyDefaults(BaseItem? item, MediaSourceInfo? source, User user)
    {
        _stats.CountSetDefaults();
        _applier.Apply(item, source, user);
    }

    // OpenLiveStream(LiveStreamRequest request, CancellationToken cancellationToken). Forwarded as before (a synchronous throw stays
    // synchronous, a null task stays null); Babelfin's part runs after the open has completed.
    private object? OpenLiveStream(MethodInfo method, object?[]? args)
    {
        var result = Forward(method, args);
        if (result is not Task<LiveStreamResponse> opening || _services is null)
        {
            return result;
        }

        return ApplyToOpenedAsync(opening, Arg<LiveStreamRequest>(args, 0));
    }

    /// <summary>
    /// Jellyfin's OpenLiveStreamInternal clones the opened source and applies its defaults by calling
    /// SetDefaultAudioAndSubtitleStreamIndices on itself, which never reaches this wrapper. This does what that call would have done
    /// here. It never makes an open fail and never replaces the response: an error is logged and Jellyfin's defaults stay.
    /// </summary>
    private async Task<LiveStreamResponse> ApplyToOpenedAsync(Task<LiveStreamResponse> opening, LiveStreamRequest? request)
    {
        var response = await opening.ConfigureAwait(false);
        string? itemName = null;
        try
        {
            itemName = ApplyToOpened(request, response);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _applier.ReportError(ex, itemName);
        }

        return response;
    }

    // Kept apart (and never inlined) so a user or library member Jellyfin changed throws at the caller's try. Returns the item's name
    // when one was found.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private string? ApplyToOpened(LiveStreamRequest? request, LiveStreamResponse? response)
    {
        var source = response?.MediaSource;
        if (request is null || source is null || request.UserId.Equals(Guid.Empty) || request.ItemId.Equals(Guid.Empty))
        {
            return null;
        }

        var user = UserManager()?.GetUserById(request.UserId);
        var item = user is null ? null : LibraryManager()?.GetItemById(request.ItemId);
        if (user is null || item is null || !TrackChoiceApplier.CanChooseTracks(item))
        {
            // Live TV and anything else Babelfin doesn't choose for keep Jellyfin's defaults.
            return item?.Name;
        }

        ApplyDefaults(item, source, user);
        return item.Name;
    }

    // Resolved on first use, the way LazyTrackDecider resolves the decider: the user and library managers' graphs need this manager,
    // so resolving them while it is being created would be a dependency cycle.
    private IUserManager? UserManager()
    {
        var users = Volatile.Read(ref _userManager);
        if (users is null && _services?.GetService(typeof(IUserManager)) is IUserManager resolved)
        {
            users = resolved;
            Volatile.Write(ref _userManager, users);
        }

        return users;
    }

    private ILibraryManager? LibraryManager()
    {
        var library = Volatile.Read(ref _libraryManager);
        if (library is null && _services?.GetService(typeof(ILibraryManager)) is ILibraryManager resolved)
        {
            library = resolved;
            Volatile.Write(ref _libraryManager, library);
        }

        return library;
    }
}
