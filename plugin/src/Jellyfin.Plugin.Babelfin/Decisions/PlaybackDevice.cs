using System;
using System.Threading;
using MediaBrowser.Model.Dlna;

namespace Jellyfin.Plugin.Babelfin.Decisions;

/// <summary>What a PlaybackInfo request says about playback besides the profile (read by the filter).</summary>
/// <param name="DirectPlayDisabled">The request asked for no direct play (query enableDirectPlay or body EnableDirectPlay false).</param>
/// <param name="MaxStreamingBitrate">The request's maximum streaming bitrate (query or body), or null.</param>
/// <param name="DirectStreamDisabled">The request disallowed direct streaming / remux video or audio stream copy.</param>
internal sealed record PlaybackLimits(bool DirectPlayDisabled, int? MaxStreamingBitrate, bool DirectStreamDisabled = false)
{
    /// <summary>Gets the limits of a request that names none.</summary>
    internal static PlaybackLimits None { get; } = new(false, null, false);
}

/// <summary>The app's playback profile for the PlaybackInfo request being handled, flowing with the request's async context.</summary>
/// <remarks>
/// Scopes nest: each new context keeps the one it replaced as its parent, and a lookup walks outward from the innermost context to
/// the first that is still open and matches the item and source. Work started inside a scope captures the context (a timer, a
/// <c>Task.Run</c>) and may outlive the request; disposing the scope marks its context closed, so that work sees nothing once the
/// request is over.
/// </remarks>
internal static class PlaybackDevice
{
    private static readonly AsyncLocal<Context?> Current = new();

    /// <summary>Opens a scope nested in the current one. profile null = "a playback request whose app sent and registered no profile".
    /// itemId null = any item; mediaSourceId null = any source of the item.</summary>
    /// <param name="profile">The app's device profile, or null.</param>
    /// <param name="limits">The request's bitrate and direct-play limits.</param>
    /// <param name="itemId">The item the scope applies to, or null for any item.</param>
    /// <param name="mediaSourceId">The media source the scope applies to, or null for any source of the item.</param>
    /// <returns>The scope; disposing it closes the context and restores the one it replaced.</returns>
    internal static Scope Open(DeviceProfile? profile, PlaybackLimits limits, Guid? itemId, string? mediaSourceId)
    {
        var replaced = Current.Value;
        var context = new Context(profile, limits ?? PlaybackLimits.None, itemId, mediaSourceId, replaced);
        Current.Value = context;
        return new Scope(context, replaced);
    }

    /// <summary>Hides every open scope from code run (and work started) inside the returned scope.</summary>
    /// <returns>The scope; disposing it makes the hidden scopes visible again.</returns>
    internal static Scope Suppress()
    {
        var replaced = Current.Value;
        Current.Value = null;
        return new Scope(null, replaced);
    }

    /// <summary>Walks from the innermost scope outward and answers from the first context that is not closed and matches this item and
    /// source. True when one does; profile = its profile (may be null), limits = its limits.</summary>
    /// <param name="itemId">The item being decided.</param>
    /// <param name="sourceId">The media source being decided.</param>
    /// <param name="profile">The matching context's profile; null when it has none or nothing matched.</param>
    /// <param name="limits">The matching context's limits; <see cref="PlaybackLimits.None"/> when nothing matched.</param>
    /// <returns>True when an open context matches.</returns>
    internal static bool TryGet(Guid itemId, string? sourceId, out DeviceProfile? profile, out PlaybackLimits limits)
    {
        for (var context = Current.Value; context is not null; context = context.Parent)
        {
            // A context closed at the end of its request is skipped, and so is one for another item or source: an outer context
            // may still answer.
            if (context.Closed || !Matches(context, itemId, sourceId))
            {
                continue;
            }

            profile = context.Profile;
            limits = context.Limits;
            return true;
        }

        profile = null;
        limits = PlaybackLimits.None;
        return false;
    }

    private static bool Matches(Context context, Guid itemId, string? sourceId)
        => (context.ItemId is not { } item || item == itemId)
            && (context.MediaSourceId is null || string.Equals(context.MediaSourceId, sourceId, StringComparison.OrdinalIgnoreCase));

    /// <summary>One opened scope's view of the request. Immutable except <see cref="Closed"/>.</summary>
    internal sealed class Context
    {
        /// <summary>Set by <see cref="Scope.Dispose"/>; work that captured the context sees it.</summary>
        internal volatile bool Closed;

        /// <summary>Initializes a new instance of the <see cref="Context"/> class.</summary>
        /// <param name="profile">The app's device profile, or null.</param>
        /// <param name="limits">The request's limits.</param>
        /// <param name="itemId">The item, or null for any item.</param>
        /// <param name="mediaSourceId">The media source, or null for any source of the item.</param>
        /// <param name="parent">The context this one replaced, or null.</param>
        internal Context(DeviceProfile? profile, PlaybackLimits limits, Guid? itemId, string? mediaSourceId, Context? parent)
        {
            Profile = profile;
            Limits = limits;
            ItemId = itemId;
            MediaSourceId = mediaSourceId;
            Parent = parent;
        }

        /// <summary>Gets the app's device profile, or null.</summary>
        internal DeviceProfile? Profile { get; }

        /// <summary>Gets the request's limits.</summary>
        internal PlaybackLimits Limits { get; }

        /// <summary>Gets the item, or null for any item.</summary>
        internal Guid? ItemId { get; }

        /// <summary>Gets the media source, or null for any source of the item.</summary>
        internal string? MediaSourceId { get; }

        /// <summary>Gets the context this one replaced, or null.</summary>
        internal Context? Parent { get; }
    }

    /// <summary>An opened or suppressing scope. Disposing it more than once does nothing more.</summary>
    internal sealed class Scope : IDisposable
    {
        private readonly Context? _context;
        private readonly Context? _replaced;
        private int _disposed;

        /// <summary>Initializes a new instance of the <see cref="Scope"/> class.</summary>
        /// <param name="context">The context this scope opened, or null for a suppressing scope.</param>
        /// <param name="replaced">The value to restore on dispose.</param>
        internal Scope(Context? context, Context? replaced)
        {
            _context = context;
            _replaced = replaced;
        }

        /// <summary>Marks this scope's context closed (a suppressing scope has none) and restores the value it replaced.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                // Restoring again would overwrite whatever was opened after the first dispose.
                return;
            }

            if (_context is not null)
            {
                _context.Closed = true;
            }

            Current.Value = _replaced;
        }
    }
}
