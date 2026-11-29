using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Babelfin.Settings;

namespace Jellyfin.Plugin.Babelfin.Storage;

/// <summary>Backup inventory includes durably quarantined documents until a valid active document repairs them; active UserIds semantics remain unchanged.</summary>
public interface IPersonStoreInventory
{
    /// <summary>Lists active and quarantined account ids, excluding archived/deleted accounts.</summary>
    IReadOnlyList<Guid> KnownUserIds();
}

/// <summary>Reads the remember-flags record of a person whose damaged settings were set aside, so the original Jellyfin values are not lost with the document.</summary>
public interface IPersonRecordSalvage
{
    /// <summary>
    /// Reads <see cref="PersonSettings.JellyfinChanges"/> from the newest recovery archive (<c>{userId:N}.json.corrupt-*</c>) of a person who has
    /// no readable settings file, with a forward-only reader that stops at the record. Never throws.
    /// </summary>
    /// <param name="userId">The person.</param>
    /// <returns>The record, or null when there is no archive, the archive holds no record, or the record can't be read.</returns>
    JellyfinChanges? TrySalvageRecord(Guid userId);
}

internal static class PersonStoreInventory
{
    internal static IReadOnlyList<Guid> KnownIds(IPersonStore store) => store is IPersonStoreInventory inventory ? inventory.KnownUserIds() : store.UserIds();
}
