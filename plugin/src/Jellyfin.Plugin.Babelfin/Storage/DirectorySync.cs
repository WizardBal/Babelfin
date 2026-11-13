using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Storage;

/// <summary>
/// Makes the names in a folder durable after a file was renamed or created in it: on Linux and macOS the folder is opened and
/// <c>fsync</c>ed, so a replacement that returned survives a power cut. Best effort only.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Windows: nothing is called (NTFS journals metadata itself). Other systems: nothing is called either.</item>
/// <item>Never throws. A folder whose file system does not support it (network shares, some container mounts) is logged once at Debug
/// and skipped from then on; a C library that can't be reached turns the sync off for the process. The rename itself already
/// happened and stays atomic, so a failed sync never fails a save.</item>
/// <item>The C functions are looked up in the running process (glibc, musl and macOS all export them there), not through a library
/// name, so no <c>DllImport</c> resolver is needed.</item>
/// </list>
/// </remarks>
internal static class DirectorySync
{
    private static readonly ConcurrentDictionary<string, bool> Skipped = new(StringComparer.Ordinal);
    private static readonly AsyncLocal<Func<string, bool>?> TestOverride = new();
    private static int _unavailable;
    private static Native? _native;

    /// <summary>Gets or sets a replacement for the native call (true = synced), for tests. It flows with the calling async context only,
    /// so parallel tests don't see each other's replacement.</summary>
    internal static Func<string, bool>? Override
    {
        get => TestOverride.Value;
        set => TestOverride.Value = value;
    }

    /// <summary>Syncs <paramref name="folder"/> so renames and new names in it are on disk. Never throws.</summary>
    /// <param name="folder">The folder that holds the renamed or created file.</param>
    /// <param name="logger">Optional logger for the one Debug line per folder that can't be synced.</param>
    /// <returns>True when the folder was synced; false when it wasn't (unsupported here, or failed).</returns>
    internal static bool TrySync(string? folder, ILogger? logger = null)
    {
        try
        {
            if (string.IsNullOrEmpty(folder))
            {
                return false;
            }

            if (Override is { } fake)
            {
                return fake(folder);
            }

            if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) || Volatile.Read(ref _unavailable) != 0 || Skipped.ContainsKey(folder))
            {
                return false;
            }

            var native = _native ??= Native.Load();
            if (native is null)
            {
                Interlocked.Exchange(ref _unavailable, 1);
                logger?.LogDebug("[Babelfin] Directory sync is unavailable here; files are still replaced atomically");
                return false;
            }

            var error = native.Sync(folder);
            if (error == 0)
            {
                return true;
            }

            // Nothing is retried for this folder: the file system answered, and asking again on every save would only add latency.
            if (Skipped.TryAdd(folder, true))
            {
                logger?.LogDebug("[Babelfin] Couldn't sync folder {Folder} (error {Error}); files there are still replaced atomically", folder, error);
            }

            return false;
        }
        catch (Exception ex)
        {
            // A missing C function, a marshalling problem or a test replacement that throws: never fail the save that called this.
            if (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or MarshalDirectiveException)
            {
                Interlocked.Exchange(ref _unavailable, 1);
            }

            logger?.LogDebug(ex, "[Babelfin] Couldn't sync folder {Folder}; files there are still replaced atomically", folder);
            return false;
        }
    }

    private sealed class Native
    {
        // O_RDONLY is 0. O_DIRECTORY is deliberately not used: its value differs between x86 and ARM Linux.
        // O_CLOEXEC only keeps a child process started at the same moment from inheriting the descriptor.
        private static readonly int OpenFlags = OperatingSystem.IsLinux() ? 0x80000 : OperatingSystem.IsMacOS() ? 0x1000000 : 0;

        private readonly OpenFunction _open;
        private readonly FSyncFunction _fsync;
        private readonly CloseFunction _close;

        private Native(OpenFunction open, FSyncFunction fsync, CloseFunction close)
        {
            _open = open;
            _fsync = fsync;
            _close = close;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
        private delegate int OpenFunction([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
        private delegate int FSyncFunction(int descriptor);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
        private delegate int CloseFunction(int descriptor);

        internal static Native? Load()
        {
            var process = NativeLibrary.GetMainProgramHandle();
            if (!NativeLibrary.TryGetExport(process, "open", out var open)
                || !NativeLibrary.TryGetExport(process, "fsync", out var fsync)
                || !NativeLibrary.TryGetExport(process, "close", out var close))
            {
                return null;
            }

            return new Native(
                Marshal.GetDelegateForFunctionPointer<OpenFunction>(open),
                Marshal.GetDelegateForFunctionPointer<FSyncFunction>(fsync),
                Marshal.GetDelegateForFunctionPointer<CloseFunction>(close));
        }

        /// <summary>Opens, syncs and closes the folder.</summary>
        /// <returns>0 when synced, else the C library's error number (or -1 when it gave none).</returns>
        internal int Sync(string folder)
        {
            // open() is variadic, but its mode argument is only read with O_CREAT, so the two-argument call is safe.
            var descriptor = _open(folder, OpenFlags);
            if (descriptor < 0)
            {
                return ErrorNumber();
            }

            try
            {
                return _fsync(descriptor) == 0 ? 0 : ErrorNumber();
            }
            finally
            {
                _close(descriptor);
            }
        }

        private static int ErrorNumber()
        {
            var error = Marshal.GetLastPInvokeError();
            return error == 0 ? -1 : error;
        }
    }
}
