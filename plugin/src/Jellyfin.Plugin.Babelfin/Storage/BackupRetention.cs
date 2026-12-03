using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Storage;

/// <summary>Keeps backup and quarantine directories bounded by retaining only the newest files per prefix pattern.</summary>
internal static class BackupRetention
{
    /// <summary>The default number of files kept per backup or quarantine prefix.</summary>
    public const int DefaultKeepCount = 20;

    /// <summary>
    /// Removes older files matching <paramref name="searchPattern"/> in <paramref name="folder"/> so at most
    /// <paramref name="keep"/> newest files remain. Deletion is best-effort and never throws.
    /// </summary>
    /// <param name="folder">Directory containing the backup files.</param>
    /// <param name="searchPattern">File search pattern (e.g. <c>settings-version99-*.xml</c>).</param>
    /// <param name="keep">Number of newest files to retain.</param>
    /// <param name="logger">Optional logger for failed deletions.</param>
    public static void PruneNewest(string? folder, string searchPattern, int keep = DefaultKeepCount, ILogger? logger = null)
    {
        if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(searchPattern) || keep <= 0 || !Directory.Exists(folder))
        {
            return;
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(folder, searchPattern);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogDebug(ex, "[Babelfin] Couldn't enumerate backups matching {Pattern} in {Folder}", searchPattern, folder);
            return;
        }

        if (files.Length <= keep)
        {
            return;
        }

        foreach (var stale in files
            .OrderByDescending(TryLastWriteTimeUtc)
            .ThenByDescending(Path.GetFileName, StringComparer.Ordinal)
            .Skip(keep))
        {
            try
            {
                File.Delete(stale);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.LogDebug(ex, "[Babelfin] Couldn't prune old backup file {File}", stale);
            }
        }
    }

    private static DateTime TryLastWriteTimeUtc(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }
}
