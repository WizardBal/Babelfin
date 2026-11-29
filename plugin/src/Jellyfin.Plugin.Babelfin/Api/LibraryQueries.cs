using System;

namespace Jellyfin.Plugin.Babelfin.Api;

internal static class LibraryQueries
{
    internal static T Read<T>(Func<T> query)
    {
        try { return query(); }
        catch (Exception ex) when (ex is not (OperationCanceledException or LibraryUnavailableException))
        {
            throw new LibraryUnavailableException(ex);
        }
    }
}
