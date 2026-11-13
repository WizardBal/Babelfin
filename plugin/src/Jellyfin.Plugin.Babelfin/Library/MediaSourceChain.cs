using System;
using System.Reflection;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Babelfin.Library;

/// <summary>
/// Finds Babelfin's wrapper in the media source manager Jellyfin hands out, which may be another plugin's wrapper around it.
/// </summary>
internal static class MediaSourceChain
{
    /// <summary>How many wrappers deep the search follows <c>Inner</c>.</summary>
    internal const int MaxSteps = 8;

    /// <summary>
    /// Whether <paramref name="manager"/> is Babelfin's wrapper or wraps it: the object itself, then repeatedly the value of its
    /// public instance property <c>Inner</c> when that property's type is an <see cref="IMediaSourceManager"/> (the convention
    /// Babelfin's own wrapper follows), at most <see cref="MaxSteps"/> times. Read by reflection, so any plugin's wrapper that
    /// follows the convention is understood. Never throws.
    /// </summary>
    /// <param name="manager">The resolved media source manager.</param>
    /// <returns>True when Babelfin's wrapper is in the chain.</returns>
    internal static bool ContainsBabelfin(object? manager)
    {
        var current = manager;
        for (var step = 0; current is not null && step <= MaxSteps; step++)
        {
            if (BabelfinMediaSourceProxy.IsBabelfin(current))
            {
                return true;
            }

            current = InnerOf(current);
        }

        return false;
    }

    private static object? InnerOf(object manager)
    {
        try
        {
            var property = manager.GetType().GetProperty("Inner", BindingFlags.Public | BindingFlags.Instance);
            if (property is null
                || property.GetIndexParameters().Length != 0
                || property.GetMethod is not { IsPublic: true }
                || !typeof(IMediaSourceManager).IsAssignableFrom(property.PropertyType))
            {
                return null;
            }

            return property.GetValue(manager);
        }
        catch (Exception)
        {
            // An ambiguous or throwing property: another plugin's wrapper that doesn't follow the convention.
            return null;
        }
    }
}
