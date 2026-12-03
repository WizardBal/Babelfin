using System;

namespace Jellyfin.Plugin.Babelfin.Api;

internal sealed class LibraryUnavailableException(Exception inner)
    : Exception("The library is temporarily unavailable. Retry loading these settings and check the server log.", inner);
