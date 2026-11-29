using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Seeding;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Storage;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using JellyfinUser = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.Babelfin.Api;

/// <summary>What <see cref="PersonDocuments.SaveMerged"/> did.</summary>
/// <param name="Before">The document the store held when the update ran (what the save replaced).</param>
/// <param name="Merged">The document that was stored.</param>
internal sealed record MergeResult(PersonSettings Before, PersonSettings Merged);

/// <summary>Helpers shared by the person and admin endpoints: seeding, merging a body into the stored document, access checks, library views.</summary>
internal static class PersonDocuments
{
    /// <summary>Seeds a document from the person's Jellyfin preferences (the same seed the resolver uses).</summary>
    /// <param name="user">The person.</param>
    /// <param name="serverConfiguration">The server configuration, when available.</param>
    /// <returns>The seeded document.</returns>
    internal static PersonSettings Seed(JellyfinUser user, IServerConfigurationManager? serverConfiguration)
        => PersonSeeder.Seed(SeedInputs.FromUser(user, serverConfiguration?.Configuration.PreferredMetadataLanguage), EngineServices.Current.Languages);

    /// <summary>
    /// Builds the document to store from the stored one and a prepared, validated body: the editable parts come from the body;
    /// the id, name, schema, seed facts and remembered manual changes from storage (and the locks too unless <paramref name="takeLocks"/>).
    /// With <paramref name="keepOverrides"/> the overrides and burned-in flags are the stored ones too, exactly as stored: the body's are not taken.
    /// </summary>
    /// <param name="stored">The stored document.</param>
    /// <param name="incoming">The body.</param>
    /// <param name="takeLocks">True when the admin edits the person (locks come from the body).</param>
    /// <param name="user">The person.</param>
    /// <param name="keepOverrides">True when a page saves its settings without touching overrides (<c>?keepOverrides=true</c>): the stored overrides, with their remembered track changes, are kept as they are.</param>
    /// <returns>The document to save.</returns>
    /// <param name="preserveAbsentLists">True for legacy PUT: omitted reference lists remain exactly as stored.</param>
    internal static PersonSettings Merge(PersonSettings stored, PersonSettings incoming, bool takeLocks, JellyfinUser user, bool keepOverrides = false, bool preserveAbsentLists = false, JsonElement? requestBody = null)
    {
        bool Has(string name) => requestBody is null || requestBody.Value.EnumerateObject().Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        var now = DateTime.UtcNow;
        // Server-owned fields, including retired snapshots and migration notes, stay on the stored clone.
        var result = stored.Clone();
        result.SchemaVersion = PersonSettings.CurrentSchemaVersion;
        result.UserId = user.Id;
        result.UserName = user.Username;
        if (Has("Enabled")) result.Enabled = incoming.Enabled;
        if (Has("UseEverydayEverywhere")) result.UseEverydayEverywhere = incoming.UseEverydayEverywhere;
        if (Has("PerLibrary")) result.PerLibrary = incoming.PerLibrary;
        if (Has("HandleNextEpisode")) result.HandleNextEpisode = incoming.HandleNextEpisode;
        if (Has("Everyday")) result.Everyday = incoming.Everyday.Clone();
        if (Has("Libraries")) result.Libraries = incoming.Libraries.Select(l => l.Clone()).ToList();
        if (Has("SmartRules")) result.SmartRules = incoming.SmartRules.Select(r => r.Clone()).ToList();
        if (Has("CollectionOrder")) result.CollectionOrder = incoming.CollectionOrder.ToList();
        if (takeLocks && Has("Locks"))
        {
            result.Locks = incoming.Locks.Clone();
        }

        if (!keepOverrides && (!preserveAbsentLists || incoming.OverridesPresent))
        {
            // The stored entries are indexed once (the first entry per id wins, as with FindOverride), so the merge stays linear in the number of entries.
            var storedById = new Dictionary<Guid, ItemOverride>();
            foreach (var o in stored.Overrides)
            {
                if (Guid.TryParse(o.ItemId, out var key))
                {
                    storedById.TryAdd(key, o);
                }
            }

            var overrides = new List<ItemOverride>();
            var named = new HashSet<Guid>();
            foreach (var o in incoming.Overrides)
            {
                var copy = o.Clone();
                var id = Guid.Parse(o.ItemId);
                named.Add(id);
                copy.ItemId = id.ToString("N");
                storedById.TryGetValue(id, out var old);
                copy.Manual = OverrideEdits.AfterSettingsChange(old?.Settings, copy.Settings, old?.Manual);
                copy.UpdatedAt = old is not null && SameJson(old.Settings, o.Settings) && old.Scope == o.Scope ? old.UpdatedAt : now;

                // An entry left with neither explicit settings nor a remembered change has no effect: it is not stored.
                if (copy.HasEffect)
                {
                    overrides.Add(copy);
                }
            }

            foreach (var old in stored.Overrides.Where(o => o.Manual is not null))
            {
                if (Guid.TryParse(old.ItemId, out var id) && !named.Contains(id))
                {
                    var kept = old.Clone();
                    kept.Settings = new SettingsLayer();
                    kept.Manual = OverrideEdits.AfterSettingsChange(old.Settings, kept.Settings, old.Manual);
                    if (kept.Manual is not null)
                    {
                        overrides.Add(kept);
                        named.Add(id);
                    }
                }
            }

            result.Overrides = overrides;
        }

        result.BurnedIn = keepOverrides || (preserveAbsentLists && !incoming.BurnedInPresent) ? stored.BurnedIn.Select(b => b.Clone()).ToList() : incoming.BurnedIn.Select(b =>
        {
            var copy = b.Clone();
            var id = Guid.Parse(b.ItemId);
            copy.ItemId = id.ToString("N");
            var old = stored.BurnedIn.FirstOrDefault(x => PersonSettings.SameId(x.ItemId, id) && x.Scope == b.Scope);
            copy.SetAt = old?.SetAt ?? now;
            copy.SetBy = user.Id.ToString("N");
            return copy;
        }).ToList();

        result.Seed ??= new SeedRecord { SeededAt = now };
        if (incoming.Seed is { } seed)
        {
            result.Seed.Confirmed = seed.Confirmed;
        }

        return result;
    }

    /// <summary>
    /// Saves a prepared, validated body as one step under the store's lock (<see cref="IPersonStore.Update"/>): <see cref="Merge"/> runs on the document the store
    /// holds when the update runs, not on a copy read before the body was checked, so an override removed, a "remove all" or a track change recorded in between
    /// is neither undone nor lost by this save. The merge is pure (it reads the body and the stored document and calls nothing else); the activity entry, the
    /// remember flags and the resolver's cache are the caller's to deal with afterwards, outside the lock.
    /// </summary>
    /// <param name="store">The store.</param>
    /// <param name="readEarlier">The document read before the body was checked; used only when the person's document is gone when the update runs.</param>
    /// <param name="incoming">The body.</param>
    /// <param name="takeLocks">True when the admin edits the person (locks come from the body).</param>
    /// <param name="user">The person.</param>
    /// <param name="keepOverrides">True to keep the stored overrides exactly (see <see cref="Merge"/>).</param>
    /// <returns>The document the update replaced and the one it stored.</returns>
    /// <param name="intent">Optional explicit field intent applied to the latest document under the update lock.</param>
    /// <param name="preserveAbsentLists">True for legacy PUT: omitted reference lists remain exactly as stored.</param>
    internal static MergeResult SaveMerged(IPersonStore store, PersonSettings readEarlier, PersonSettings incoming, bool takeLocks, JellyfinUser user, bool keepOverrides, SettingsIntent? intent = null, bool preserveAbsentLists = false, JsonElement? requestBody = null)
    {
        var before = readEarlier;
        PersonSettings? merged = null;
        PersonStorageAccess.Update(store, user.Id, current =>
        {
            PersonStorageAccess.RequireSnapshot(readEarlier, current);
            before = current ?? readEarlier;
            intent?.CheckExpected(before);
            var body = intent?.Apply(before, incoming) ?? incoming;
            merged = Merge(before, body, takeLocks, user, keepOverrides || intent is not null, preserveAbsentLists, intent is null ? requestBody : null);
            if (intent is not null)
            {
                var errors = intent.Validate(merged, EngineServices.Current.Languages, takeLocks, before);
                if (errors.Count > 0) throw new SettingsValidationException(new ApiProblem("The settings are not valid.", errors));
            }
            // Preserve flags added, removed or changed after validation began. Dedicated flag endpoints are independent writers.
            foreach (var flag in readEarlier.BurnedIn.Concat(before.BurnedIn))
            {
                bool SameKey(BurnedInFlag b) => b.Scope == flag.Scope && (Guid.TryParse(flag.ItemId, out var id) ? PersonSettings.SameId(b.ItemId, id) : b.ItemId == flag.ItemId);
                var earlier = readEarlier.BurnedIn.FirstOrDefault(SameKey);
                var latest = before.BurnedIn.FirstOrDefault(SameKey);
                if (JsonSerializer.Serialize(earlier, BabelfinJson.Options) == JsonSerializer.Serialize(latest, BabelfinJson.Options)) continue;
                merged.BurnedIn.RemoveAll(b => SameKey(b));
                if (latest is not null) merged.BurnedIn.Add(latest.Clone());
            }
            if (merged.BurnedIn.Count > SettingsValidator.MaxBurnedIn && merged.BurnedIn.Count > before.BurnedIn.Count)
                throw new PersonStorageConflictException("Burned-in flags changed while these settings were being saved. Reload the settings and retry.", "burned-in-conflict");
            return merged;
        }, explicitly: true);
        return new MergeResult(before, merged ?? throw new InvalidOperationException("The store did not run the change"));
    }

    /// <summary>The warning code of a save whose Jellyfin remember flags could not be turned off.</summary>
    internal const string FlagsNotChanged = "remember-flags-not-changed";

    /// <summary>The warning code of a save whose Jellyfin remember flags could not be put back.</summary>
    internal const string FlagsNotRestored = "remember-flags-not-restored";

    /// <summary>
    /// Applies the next-episode preference only while the server and person are enabled; disabling restores Jellyfin's flags. A save whose
    /// switch stays on while Jellyfin's flags are still on applies again, so a failed apply heals on the next save.
    /// </summary>
    /// <returns>Null when Jellyfin's flags are as intended; <see cref="FlagsNotChanged"/> when they could not be turned off and
    /// <see cref="FlagsNotRestored"/> when they could not be put back (the undo record is kept), so callers can report it. The save itself stands.</returns>
    internal static async Task<string?> SyncRememberFlagsAsync(IRememberFlags? flags, JellyfinUser user, PersonSettings? before, PersonSettings after, IPersonStore? store = null)
    {
        var wasOn = before is { Enabled: true, HandleNextEpisode: true };
        var recorded = before?.JellyfinChanges is not null;
        var isOn = Plugin.Instance?.Configuration.Enabled != false && after.Enabled && after.HandleNextEpisode;
        if (flags is null)
        {
            return null;
        }

        if (isOn && (!wasOn || !recorded || user.RememberAudioSelections || user.RememberSubtitleSelections))
        {
            try
            {
                return await flags.ApplyAsync(user, CancellationToken.None).ConfigureAwait(false) ? null : FlagsNotChanged;
            }
            catch (Exception)
            {
                // The service logs its own failures; a save never fails over Jellyfin's flags.
                return FlagsNotChanged;
            }
        }

        if (!isOn && (wasOn || recorded))
        {
            try
            {
                if (!await flags.RestoreAsync(user, CancellationToken.None).ConfigureAwait(false))
                {
                    return FlagsNotRestored;
                }

                // A record left behind (for example a store update that failed after Jellyfin was restored) still counts as not restored.
                return store?.TryGet(user.Id)?.JellyfinChanges is not null ? FlagsNotRestored : null;
            }
            catch (Exception)
            {
                return FlagsNotRestored;
            }
        }

        return null;
    }

    /// <summary>The English text of a save warning, for <see cref="ApiWarning.Message"/> (the pages show their own translation of the code).</summary>
    /// <param name="code">The warning code.</param>
    /// <returns>The text.</returns>
    internal static string WarningText(string code) => code switch
    {
        FlagsNotChanged => "Saved. Jellyfin's \"Set audio track based on previous item\" and \"Set subtitle track based on previous item\" could not be turned off, so the next episode may still copy the previous tracks. Save again or restart Jellyfin to retry.",
        FlagsNotRestored => "Saved. Jellyfin's \"Set audio track based on previous item\" and \"Set subtitle track based on previous item\" settings could not be put back yet. Babelfin keeps the original values and tries again on the next save or when Jellyfin restarts.",
        _ => "Saved with a warning.",
    };

    /// <summary>
    /// The body of a copy from one person to another: the source's everyday layer, "everyday everywhere", libraries, smart rules, overrides' explicit
    /// settings and collection order; the target's own switches, burned-in flags and seed. Remembered changes and locks never travel.
    /// </summary>
    /// <param name="source">The source document.</param>
    /// <param name="target">The target's stored document.</param>
    /// <returns>A body for <see cref="Merge"/>.</returns>
    internal static PersonSettings ForCopy(PersonSettings source, PersonSettings target)
    {
        var body = source.Clone();
        body.UserId = target.UserId;
        body.UserName = target.UserName;
        body.Enabled = target.Enabled;
        body.HandleNextEpisode = target.HandleNextEpisode;
        body.JellyfinChanges = null;
        body.Seed = null;
        body.Locks = new SettingsLayer();
        body.BurnedIn = target.BurnedIn.Select(b => b.Clone()).ToList();
        body.Overrides = body.Overrides.Where(o => o.Settings is not null && !o.Settings.IsEmpty).ToList();
        foreach (var o in body.Overrides)
        {
            o.Manual = null;
        }

        return body;
    }

    /// <summary>Removes the overrides, collection-order entries and library layers a person can't see (or whose ids aren't ids) from a body.</summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="body">The prepared body (changed in place).</param>
    /// <param name="user">The person the check runs as.</param>
    /// <returns>The ids removed.</returns>
    internal static IReadOnlyList<string> DropInaccessible(ILibraryManager libraryManager, PersonSettings body, JellyfinUser user)
    {
        var cache = new Dictionary<Guid, bool>();
        var dropped = new List<string>();
        bool Visible(string? value)
        {
            if (!Guid.TryParse(value, out var id) || id == Guid.Empty)
            {
                return false;
            }

            if (!cache.TryGetValue(id, out var visible))
            {
                visible = LibraryQueries.Read(() => libraryManager.GetItemById<BaseItem>(id, user) is not null);
                cache[id] = visible;
            }

            return visible;
        }

        void Note(string? value)
        {
            if (value is not null && !dropped.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                dropped.Add(value);
            }
        }

        foreach (var o in body.Overrides.Where(o => !Visible(o.ItemId)).ToList())
        {
            Note(o.ItemId);
            body.Overrides.Remove(o);
        }

        foreach (var c in body.CollectionOrder.Where(c => !Visible(c)).ToList())
        {
            Note(c);
            body.CollectionOrder.Remove(c);
        }

        foreach (var l in body.Libraries.Where(l => !Visible(l.LibraryId)).ToList())
        {
            Note(l.LibraryId);
            body.Libraries.Remove(l);
        }

        return dropped;
    }

    /// <summary>A person's document as their own export shows it: no locks, no seed facts, no record of Jellyfin changes, no remembered track changes.</summary>
    /// <param name="stored">The stored document.</param>
    /// <returns>A copy for export.</returns>
    internal static PersonSettings ForExport(PersonSettings stored)
    {
        var copy = stored.Clone();
        copy.Locks = new SettingsLayer();
        copy.Seed = null;
        copy.JellyfinChanges = null;
        copy.Overrides = copy.Overrides.Where(o => o.Settings is not null && !o.Settings.IsEmpty).ToList();
        foreach (var o in copy.Overrides)
        {
            o.Manual = null;
        }

        return copy;
    }

    /// <summary>Clears what an imported body may never set: the admin's locks, the seed, the record of Jellyfin changes and remembered track changes.</summary>
    /// <param name="settings">The prepared body (changed in place).</param>
    internal static void StripForImport(PersonSettings settings)
    {
        settings.Locks = new SettingsLayer();
        settings.Seed = null;
        settings.JellyfinChanges = null;
        foreach (var o in settings.Overrides)
        {
            o.Manual = null;
        }
    }

    /// <summary>Removes the remembered track change from an override, and the override itself when no explicit setting is left.</summary>
    /// <param name="doc">The document (changed in place).</param>
    /// <param name="itemId">The override's id.</param>
    /// <param name="now">The time (UTC).</param>
    /// <returns>True when something was removed.</returns>
    internal static bool RemoveManual(PersonSettings doc, Guid itemId, DateTime now)
    {
        var entry = doc.FindOverride(itemId);
        if (entry?.Manual is null)
        {
            return false;
        }

        entry.Manual = null;
        if (entry.Settings is null || entry.Settings.IsEmpty)
        {
            doc.Overrides.Remove(entry);
        }
        else
        {
            entry.UpdatedAt = now;
        }

        return true;
    }

    /// <summary>
    /// A copy of the stored document with an explicit override set for one item: the entry stored under that id gets the settings, scope and name (a remembered
    /// track change on unchanged audio/subtitle fields stays), or one is added. Only entries with explicit settings count against <see cref="SettingsValidator.MaxOverrides"/>; remembered
    /// track changes are not capped, so they never use it up. An entry left with neither explicit settings nor a remembered track change has no effect and
    /// is not kept (an existing one is removed).
    /// </summary>
    /// <param name="stored">The stored document (not changed).</param>
    /// <param name="itemId">The id the override is stored under.</param>
    /// <param name="scope">The override's scope.</param>
    /// <param name="name">The item's name as the person sees it.</param>
    /// <param name="layer">The explicit settings (copied).</param>
    /// <param name="now">The time (UTC).</param>
    /// <param name="saved">The entry as it is in the copy (or as it would be, when it has no effect and is not kept), or null when the cap refused it.</param>
    /// <returns>The copy to save, or null when the person already has the most explicit overrides and this one would add another.</returns>
    internal static PersonSettings? WithOverride(PersonSettings stored, Guid itemId, OverrideScope scope, string? name, SettingsLayer layer, DateTime now, out ItemOverride? saved)
    {
        var doc = stored.Clone();
        var existing = doc.FindOverride(itemId);
        var addsExplicit = !layer.IsEmpty && (existing is null || existing.Settings is not { IsEmpty: false });
        if (addsExplicit && doc.Overrides.Count(o => o.Settings is { IsEmpty: false }) >= SettingsValidator.MaxOverrides)
        {
            saved = null;
            return null;
        }

        if (existing is null)
        {
            existing = new ItemOverride { ItemId = itemId.ToString("N") };
            doc.Overrides.Add(existing);
        }

        existing.Scope = scope;
        existing.Name = name;
        existing.Manual = OverrideEdits.AfterSettingsChange(existing.Settings, layer, existing.Manual);
        existing.Settings = layer.Clone();
        existing.UpdatedAt = now;
        if (!existing.HasEffect)
        {
            doc.Overrides.Remove(existing);
        }

        saved = existing;
        return doc;
    }

    /// <summary>A copy of the stored document without any override: no explicit settings and no remembered track changes.</summary>
    /// <param name="stored">The stored document, or null when the person has none.</param>
    /// <returns>The copy to save, or null when there was no override to remove.</returns>
    internal static PersonSettings? WithoutOverrides(PersonSettings? stored)
    {
        if (stored is null || stored.Overrides.Count == 0)
        {
            return null;
        }

        var copy = stored.Clone();
        copy.Overrides.Clear();
        return copy;
    }

    /// <summary>A copy of the stored document without one override (its explicit settings and its remembered track change both go).</summary>
    /// <param name="stored">The stored document, or null when the person has none.</param>
    /// <param name="itemId">The id the override is stored under.</param>
    /// <param name="removed">The override that was removed (the stored one), or null.</param>
    /// <returns>The copy to save, or null when the person has no override under that id.</returns>
    internal static PersonSettings? WithoutOverride(PersonSettings? stored, Guid itemId, out ItemOverride? removed)
    {
        removed = stored?.FindOverride(itemId);
        if (stored is null || removed is null)
        {
            return null;
        }

        var copy = stored.Clone();
        copy.Overrides.RemoveAll(o => PersonSettings.SameId(o.ItemId, itemId));
        return copy;
    }

    /// <summary>
    /// The ids a body names that the person can't see (or that aren't ids): overrides, burned-in flags, collection order, library layers.
    /// Ids the stored document already holds are not checked again, so an item deleted or hidden later never stops the person saving.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="settings">The prepared body.</param>
    /// <param name="user">The person the check runs as.</param>
    /// <param name="stored">The stored document, or null to check every id.</param>
    /// <returns>The failing ids, as sent.</returns>
    internal static IReadOnlyList<string> InaccessibleIds(ILibraryManager libraryManager, PersonSettings settings, JellyfinUser user, PersonSettings? stored = null)
    {
        var raw = settings.Overrides.Select(o => o.ItemId)
            .Concat(settings.BurnedIn.Select(b => b.ItemId))
            .Concat(settings.CollectionOrder)
            .Concat(settings.Libraries.Select(l => l.LibraryId));
        var failed = new List<string>();
        var checkedIds = new Dictionary<Guid, bool>();
        if (stored is not null)
        {
            foreach (var known in stored.Overrides.Select(o => o.ItemId)
                .Concat(stored.BurnedIn.Select(b => b.ItemId))
                .Concat(stored.CollectionOrder)
                .Concat(stored.Libraries.Select(l => l.LibraryId)))
            {
                if (Guid.TryParse(known, out var knownId) && knownId != Guid.Empty)
                {
                    checkedIds[knownId] = true;
                }
            }
        }

        foreach (var value in raw)
        {
            if (!Guid.TryParse(value, out var id) || id == Guid.Empty)
            {
                failed.Add(value);
                continue;
            }

            if (!checkedIds.TryGetValue(id, out var visible))
            {
                visible = LibraryQueries.Read(() => libraryManager.GetItemById<BaseItem>(id, user) is not null);
                checkedIds[id] = visible;
            }

            if (!visible && !failed.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                failed.Add(value);
            }
        }

        return failed;
    }

    /// <summary>The libraries a person can see (or every library when <paramref name="user"/> is null), with Babelfin's view of each.</summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="facts">Library facts.</param>
    /// <param name="user">The person, or null for all.</param>
    /// <returns>The libraries.</returns>
    internal static List<LibraryInfoDto> VisibleLibraries(ILibraryManager libraryManager, ILibraryFacts facts, JellyfinUser? user)
        => LibraryQueries.Read(() => ReadVisibleLibraries(libraryManager, facts, user));

    private static List<LibraryInfoDto> ReadVisibleLibraries(ILibraryManager libraryManager, ILibraryFacts facts, JellyfinUser? user)
    {
        var config = Plugin.Instance?.Configuration;
        var list = new List<LibraryInfoDto>();
        foreach (var folder in libraryManager.GetVirtualFolders())
        {
            if (!Guid.TryParse(folder.ItemId, out var id) || id == Guid.Empty)
            {
                continue;
            }

            if (user is not null && !CanSee(libraryManager, user, id))
            {
                continue;
            }

            var fact = facts.Get(id);
            var choice = config?.FindLibrary(id)?.OriginalAudio ?? OriginalAudioChoice.Auto;
            list.Add(new LibraryInfoDto(
                id.ToString("N"),
                folder.Name ?? string.Empty,
                folder.CollectionType?.ToString(),
                LibraryView.IsOriginalAudio(choice, fact, folder.Name, config?.Starter),
                fact?.UsualOriginalLanguage));
        }

        return list;
    }

    /// <summary>The ids of the libraries a person can see.</summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="user">The person.</param>
    /// <returns>The ids, in the form <see cref="VisibleLibraries"/> lists them and a library layer or an item's libraries use.</returns>
    internal static HashSet<Guid> VisibleLibraryIds(ILibraryManager libraryManager, JellyfinUser user)
        => LibraryQueries.Read(() => ReadVisibleLibraryIds(libraryManager, user));

    private static HashSet<Guid> ReadVisibleLibraryIds(ILibraryManager libraryManager, JellyfinUser user)
    {
        var ids = new HashSet<Guid>();
        foreach (var folder in libraryManager.GetVirtualFolders())
        {
            if (Guid.TryParse(folder.ItemId, out var id) && id != Guid.Empty && CanSee(libraryManager, user, id))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private static bool CanSee(ILibraryManager libraryManager, JellyfinUser user, Guid libraryId)
        => libraryManager.GetItemById<CollectionFolder>(libraryId) is { } library && library.IsVisibleStandalone(user);

    private static bool SameJson(SettingsLayer a, SettingsLayer b)
        => string.Equals(JsonSerializer.Serialize(a, BabelfinJson.Options), JsonSerializer.Serialize(b, BabelfinJson.Options), StringComparison.Ordinal);
}
