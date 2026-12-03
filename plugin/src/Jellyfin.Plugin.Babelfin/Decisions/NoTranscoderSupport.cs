using System;
using System.Reflection;
using MediaBrowser.Model.Dlna;

namespace Jellyfin.Plugin.Babelfin.Decisions;

/// <summary>An ITranscoderSupport built at runtime (a hand-written implementation of a Jellyfin interface could stop the plugin loading).
/// Every member returns false; StreamBuilder consults it only for transcoding, never for the direct-play subtitle check.</summary>
/// <remarks>
/// Like <see cref="Library.BabelfinMediaSourceProxy"/>, no Babelfin type implements the interface itself: <see cref="DispatchProxy"/>
/// builds the implementing type against the interface the running server has, so a member a later Jellyfin adds arrives in
/// <see cref="Invoke"/> and answers false (or its type's default) too.
/// </remarks>
public class NoTranscoderSupport : DispatchProxy
{
    /// <summary>
    /// Initializes a new instance of the <see cref="NoTranscoderSupport"/> class. Only <see cref="DispatchProxy"/> calls this (it
    /// requires a public parameterless constructor); use <see cref="Instance"/>.
    /// </summary>
    public NoTranscoderSupport()
    {
    }

    /// <summary>Gets the shared instance.</summary>
    internal static ITranscoderSupport Instance { get; } = Create<ITranscoderSupport, NoTranscoderSupport>();

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        => targetMethod is { ReturnType: { IsValueType: true } t } && t != typeof(void) ? Activator.CreateInstance(t) : null;
}

/// <summary>An <see cref="ITranscoderSupport"/> proxy that reports subtitle extraction support for HLS/transcode subtitle probing
/// without directly implementing Jellyfin's interface.</summary>
public class SubtitleExtractionSupport : DispatchProxy
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SubtitleExtractionSupport"/> class. Only <see cref="DispatchProxy"/> calls this;
    /// use <see cref="Instance"/>.
    /// </summary>
    public SubtitleExtractionSupport()
    {
    }

    /// <summary>Gets the shared instance.</summary>
    internal static ITranscoderSupport Instance { get; } = Create<ITranscoderSupport, SubtitleExtractionSupport>();

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is { Name: nameof(ITranscoderSupport.CanExtractSubtitles) } && targetMethod.ReturnType == typeof(bool))
        {
            return true;
        }

        return targetMethod is { ReturnType: { IsValueType: true } t } && t != typeof(void) ? Activator.CreateInstance(t) : null;
    }
}
