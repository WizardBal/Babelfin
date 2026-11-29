using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.Babelfin.Storage;

// The compatibility-named prune routes are report-only: temporary library disappearance must never erase personal settings.
internal static class MissingItemReporter
{
    internal const int BatchSize = 500;

    /// <summary>The key of Jellyfin's library scan task (RefreshMediaLibraryTask), the second scan signal.</summary>
    internal const string ScanTaskKey = "RefreshLibrary";

    internal static string? Readiness(ILibraryManager library, IServiceProvider? services = null)
    {
        try
        {
            if (ScanRunning(library, services)) return "A library scan is active. Retry the report after it finishes; no settings were changed.";
            if (library.GetVirtualFolders()?.Any(folder => Guid.TryParse(folder.ItemId, out var id) && id != Guid.Empty) != true)
                return "The library is not available. No settings were changed.";
            var probe = library.GetItemList(new InternalItemsQuery
            {
                Recursive = true,
                Limit = 1,
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Episode, BaseItemKind.Season, BaseItemKind.Video, BaseItemKind.BoxSet },
                DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false },
            });
            if (probe is not { Count: > 0 }) return "The library is empty or not ready. No settings were changed.";
            return ScanRunning(library, services) ? "A library scan is active. No settings were changed." : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return "The library availability check failed. Retry later; no settings were changed.";
        }
    }

    // Jellyfin's own scan flag is the main signal: it is set for every scan, however it was started. The scan task's key is kept as a
    // second signal, and asked first only because it needs no library call (nothing may query the library during a scan).
    private static bool ScanRunning(ILibraryManager library, IServiceProvider? services)
        => ScanTaskRunning(services) || LibraryScanRunning(library);

    private static bool ScanTaskRunning(IServiceProvider? services)
        => (services ?? Plugin.Services)?.GetService(typeof(ITaskManager)) is ITaskManager tasks
            && tasks.ScheduledTasks?.Any(task => task.ScheduledTask.Key == ScanTaskKey && task.State is TaskState.Running or TaskState.Cancelling) == true;

    private static bool LibraryScanRunning(ILibraryManager library)
    {
        try
        {
            return ReadScanFlag(library);
        }
        catch (Exception ex) when (ex is MissingMemberException || ex is TypeLoadException)
        {
            // A Jellyfin without the flag: the task key above is the only signal left (the startup contract probe reports it).
            return false;
        }
    }

    // Bound when compiled; kept apart so a Jellyfin without the member throws at the caller's try.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ReadScanFlag(ILibraryManager library) => library.IsScanRunning;

    internal static PruneOverridesReport Report(IPersonStore store, ILibraryManager library, Guid userId, Guid? after, CancellationToken cancellationToken = default, Func<bool>? canReport = null, IServiceProvider? services = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Readiness(library, services) is { } reason) return Skipped(reason);
        try { PersonStorageAccess.Require(store, userId, writing: false); }
        catch (PersonStorageConflictException blocked)
        {
            return new PruneOverridesReport(0, 0, null, null) { Ready = false, AccountSkipped = true, SkippedReason = blocked.Message };
        }
        var observed = store.TryGet(userId)?.Clone();
        if (observed is null) return new PruneOverridesReport(0, 0, null, null);
        if (observed.SchemaVersion > PersonSettings.CurrentSchemaVersion)
            return new PruneOverridesReport(0, 0, null, null) { Ready = false, AccountSkipped = true, SkippedReason = "These settings use a newer format. Upgrade Babelfin before inspecting this account." };
        var ids = observed.Overrides.Select(o => o.ItemId).Concat(observed.BurnedIn.Select(b => b.ItemId))
            .Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct()
            .Where(id => after is null || string.CompareOrdinal(id.ToString("N"), after.Value.ToString("N")) > 0)
            .OrderBy(id => id.ToString("N"), StringComparer.Ordinal)
            .Take(BatchSize + 1).ToArray();
        var page = ids.Take(BatchSize).ToArray();
        var next = ids.Length > BatchSize ? page[^1] : (Guid?)null;
        if (page.Length == 0) return new PruneOverridesReport(0, 0, null, null);
        var confirmed = new HashSet<Guid>();
        try
        {
            // No person, parental filters or visibility predicate: hidden items still exist.
            var items = library.GetItemList(new InternalItemsQuery
            {
                ItemIds = page,
                DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false },
            }) ?? throw new IOException("The library existence check did not complete.");
            foreach (var id in page.Except(items.Select(item => item.Id)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (library.GetItemById(id) is null) confirmed.Add(id);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Skipped("The library existence check failed. Retry later; no settings were changed.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (canReport?.Invoke() == false) return Skipped("A library scan started. No settings were changed.");
        if (Readiness(library, services) is { } changed) return Skipped(changed);
        bool Missing(string value) => Guid.TryParse(value, out var id) && confirmed.Contains(id);
        return new PruneOverridesReport(0, 0, null, next)
        {
            MissingOverrides = observed.Overrides.Count(entry => Missing(entry.ItemId)),
            MissingBurnedIn = observed.BurnedIn.Count(entry => Missing(entry.ItemId)),
            MissingItemIds = page.Where(confirmed.Contains).ToArray(),
        };
    }

    private static PruneOverridesReport Skipped(string reason) => new(0, 0, null, null) { Ready = false, SkippedReason = reason };
}
