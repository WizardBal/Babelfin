using System.IO;

namespace Jellyfin.Plugin.Babelfin.Api;

internal sealed class PersonStorageConflictException(string message, string code = "settings-changed") : IOException(message)
{
    internal string Code { get; } = code;
}
