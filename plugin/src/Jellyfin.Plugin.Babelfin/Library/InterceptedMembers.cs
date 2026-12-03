using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.Babelfin.Library;

/// <summary>
/// The members of Jellyfin's <see cref="IMediaSourceManager"/> that <see cref="BabelfinMediaSourceProxy"/> gives its own behaviour,
/// looked up once by name and exact signature in the interface the running server has. A member Jellyfin changed (renamed, or a
/// different parameter or return type) is null, and calls to whatever replaced it pass through unchanged.
/// </summary>
internal sealed class InterceptedMembers
{
    /// <summary>The name of <c>GetPlaybackMediaSources(BaseItem, User, bool, bool, CancellationToken)</c>.</summary>
    internal const string GetPlaybackMediaSourcesName = "GetPlaybackMediaSources";

    /// <summary>The name of <c>GetStaticMediaSources(BaseItem, bool, User)</c>.</summary>
    internal const string GetStaticMediaSourcesName = "GetStaticMediaSources";

    /// <summary>The name of <c>SetDefaultAudioAndSubtitleStreamIndices(BaseItem, MediaSourceInfo, User)</c>.</summary>
    internal const string SetDefaultAudioAndSubtitleStreamIndicesName = "SetDefaultAudioAndSubtitleStreamIndices";

    /// <summary>The name of <c>OpenLiveStream(LiveStreamRequest, CancellationToken)</c>.</summary>
    internal const string OpenLiveStreamName = "OpenLiveStream";

    // Resolved on first use, once per process; Lazy's default mode makes concurrent first callers wait for the one lookup.
    private static readonly Lazy<InterceptedMembers> RunningServer = new(Resolve);

    /// <summary>
    /// Initializes a new instance of the <see cref="InterceptedMembers"/> class.
    /// </summary>
    /// <param name="getPlaybackMediaSources">GetPlaybackMediaSources, or null when Jellyfin changed it.</param>
    /// <param name="getStaticMediaSources">GetStaticMediaSources, or null when Jellyfin changed it.</param>
    /// <param name="setDefaultAudioAndSubtitleStreamIndices">SetDefaultAudioAndSubtitleStreamIndices, or null when Jellyfin changed it.</param>
    /// <param name="openLiveStream">OpenLiveStream, or null when Jellyfin changed it.</param>
    internal InterceptedMembers(MethodInfo? getPlaybackMediaSources, MethodInfo? getStaticMediaSources, MethodInfo? setDefaultAudioAndSubtitleStreamIndices, MethodInfo? openLiveStream)
    {
        GetPlaybackMediaSources = getPlaybackMediaSources;
        GetStaticMediaSources = getStaticMediaSources;
        SetDefaultAudioAndSubtitleStreamIndices = setDefaultAudioAndSubtitleStreamIndices;
        OpenLiveStream = openLiveStream;

        var unresolved = new List<string>(4);
        if (getPlaybackMediaSources is null)
        {
            unresolved.Add(GetPlaybackMediaSourcesName);
        }

        if (getStaticMediaSources is null)
        {
            unresolved.Add(GetStaticMediaSourcesName);
        }

        if (setDefaultAudioAndSubtitleStreamIndices is null)
        {
            unresolved.Add(SetDefaultAudioAndSubtitleStreamIndicesName);
        }

        if (openLiveStream is null)
        {
            unresolved.Add(OpenLiveStreamName);
        }

        Unresolved = unresolved;
    }

    /// <summary>Gets the members as the running server's interface has them (looked up on first use).</summary>
    internal static InterceptedMembers Current => RunningServer.Value;

    /// <summary>Gets GetPlaybackMediaSources, or null when Jellyfin changed it.</summary>
    internal MethodInfo? GetPlaybackMediaSources { get; }

    /// <summary>Gets GetStaticMediaSources, or null when Jellyfin changed it.</summary>
    internal MethodInfo? GetStaticMediaSources { get; }

    /// <summary>Gets SetDefaultAudioAndSubtitleStreamIndices, or null when Jellyfin changed it.</summary>
    internal MethodInfo? SetDefaultAudioAndSubtitleStreamIndices { get; }

    /// <summary>Gets OpenLiveStream, or null when Jellyfin changed it.</summary>
    internal MethodInfo? OpenLiveStream { get; }

    /// <summary>Gets the names of the members that could not be found, in a fixed order.</summary>
    internal IReadOnlyList<string> Unresolved { get; }

    /// <summary>
    /// Looks the four members up in the running server's <see cref="IMediaSourceManager"/>. Never throws: a member whose
    /// signature can't even be named (a parameter type Jellyfin moved) counts as not found.
    /// </summary>
    /// <returns>The members.</returns>
    internal static InterceptedMembers Resolve() => new(
        Find(static () => Exact(typeof(IMediaSourceManager), GetPlaybackMediaSourcesName, typeof(Task<IReadOnlyList<MediaSourceInfo>>), typeof(BaseItem), typeof(User), typeof(bool), typeof(bool), typeof(CancellationToken))),
        Find(static () => Exact(typeof(IMediaSourceManager), GetStaticMediaSourcesName, typeof(IReadOnlyList<MediaSourceInfo>), typeof(BaseItem), typeof(bool), typeof(User))),
        Find(static () => Exact(typeof(IMediaSourceManager), SetDefaultAudioAndSubtitleStreamIndicesName, typeof(void), typeof(BaseItem), typeof(MediaSourceInfo), typeof(User))),
        Find(static () => Exact(typeof(IMediaSourceManager), OpenLiveStreamName, typeof(Task<LiveStreamResponse>), typeof(LiveStreamRequest), typeof(CancellationToken))));

    /// <summary>
    /// Finds the public instance method of <paramref name="contract"/> with exactly this name, return type and parameter types.
    /// </summary>
    /// <param name="contract">The interface.</param>
    /// <param name="name">The method name.</param>
    /// <param name="returnType">The exact return type.</param>
    /// <param name="parameters">The exact parameter types, in order.</param>
    /// <returns>The method, or null.</returns>
    internal static MethodInfo? Exact(Type contract, string name, Type returnType, params Type[] parameters)
    {
        foreach (var method in contract.GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!string.Equals(method.Name, name, StringComparison.Ordinal) || method.IsGenericMethodDefinition || method.ReturnType != returnType)
            {
                continue;
            }

            var actual = method.GetParameters();
            if (actual.Length != parameters.Length)
            {
                continue;
            }

            var same = true;
            for (var i = 0; i < actual.Length && same; i++)
            {
                same = actual[i].ParameterType == parameters[i];
            }

            if (same)
            {
                return method;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether the method a proxy call arrived for is <paramref name="member"/>. DispatchProxy hands over the interface's own
    /// <see cref="MethodInfo"/>, normally the very instance reflection returns; the metadata token and module identify the same method
    /// definition should the runtime ever hand over another instance. Overloads have different tokens, so they never match.
    /// </summary>
    /// <param name="called">The method the call arrived for.</param>
    /// <param name="member">An intercepted member, or null when Jellyfin changed it.</param>
    /// <returns>True when they are the same method.</returns>
    internal static bool Same(MethodInfo called, MethodInfo? member)
        => member is not null
            && (ReferenceEquals(called, member) || called.Equals(member)
                || (called.MetadataToken == member.MetadataToken && called.Module.Equals(member.Module)));

    /// <summary>A copy in which one member counts as changed by Jellyfin (lets a test see the pass-through path).</summary>
    /// <param name="name">The member's name.</param>
    /// <returns>The copy.</returns>
    internal InterceptedMembers Without(string name) => new(
        name == GetPlaybackMediaSourcesName ? null : GetPlaybackMediaSources,
        name == GetStaticMediaSourcesName ? null : GetStaticMediaSources,
        name == SetDefaultAudioAndSubtitleStreamIndicesName ? null : SetDefaultAudioAndSubtitleStreamIndices,
        name == OpenLiveStreamName ? null : OpenLiveStream);

    private static MethodInfo? Find(Func<MethodInfo?> lookUp)
    {
        try
        {
            return lookUp();
        }
        catch (Exception)
        {
            // A type in the signature no longer loads (a TypeLoadException or FileNotFoundException when the lambda is compiled):
            // the member is as good as changed, and its calls pass through.
            return null;
        }
    }
}
