using System;
using Jellyfin.Plugin.Babelfin.Settings;

namespace Jellyfin.Plugin.Babelfin.Api;

internal static class PersonStorageAccess
{
    // Check the snapshot observed by this request, rather than the clone the callback is about to give the store.
    internal static void RequireSnapshot(PersonSettings? expected, PersonSettings? current)
    {
        if (expected is { StorageEpoch: var epoch } && epoch != Guid.Empty && epoch != current?.StorageEpoch)
            throw new PersonStorageConflictException("This Jellyfin account was recreated while the request was running. Reload its settings and retry; nothing was saved by this request.", "account-recreated");
    }

    /// <summary>Throws the store's conflict, with its own code, when the requested access is not supported.</summary>
    /// <param name="store">The store.</param>
    /// <param name="id">The person.</param>
    /// <param name="writing">True for a write.</param>
    /// <param name="repairing">True only for an admin import of a complete document, which may replace damaged settings that were set aside.</param>
    internal static void Require(IPersonStore store, Guid id, bool writing, bool repairing = false)
    {
        if (store is IPersonStoreSafety safety && safety.DescribeConflict(id, writing) is { } conflict && !(repairing && conflict.RepairableByImport))
            throw new PersonStorageConflictException(conflict.Message, conflict.Code);
    }

    internal static bool Update(IPersonStore store, Guid id, Func<PersonSettings?, PersonSettings?> change, bool explicitly = false, bool repairing = false)
    {
        Require(store, id, writing: true, repairing);
        var called = false;
        var proposed = false;
        PersonSettings? Change(PersonSettings? current)
        {
            if (current is { SchemaVersion: > PersonSettings.CurrentSchemaVersion })
                throw new PersonStorageConflictException("These settings use a newer format. Upgrade Babelfin to change them. The original file was left untouched.", "newer-format");
            called = true;
            var result = change(current);
            proposed = result is not null;
            return result;
        }
        var saved = explicitly ? ExplicitPersonUpdates.Update(store, id, Change) : store.Update(id, Change);
        if (!saved && (!called || proposed))
        {
            Require(store, id, writing: true, repairing);
            throw new PersonStorageConflictException("The account or its settings changed while this request was running. Reload the settings and retry.");
        }
        return saved;
    }
}
