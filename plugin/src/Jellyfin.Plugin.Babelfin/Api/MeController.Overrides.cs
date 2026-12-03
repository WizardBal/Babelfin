using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Seeding;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using JellyfinUser = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.Babelfin.Api;

public partial class MeController
{
    /// <summary>Reports a bounded page of missing item references without changing overrides, burned-in flags or recovery files.</summary>
    /// <param name="after">The previous report's continuation id, or null for the first page.</param>
    /// <returns>Report-only counts, readiness or skipped reason, and the next continuation id, if any.</returns>
    [HttpGet("Overrides/Missing")]
    public ActionResult ReportMissingOverrides([FromQuery] Guid? after = null) => MissingOverridesReport(after);

    /// <summary>Deprecated alias of <c>GET Me/Overrides/Missing</c>, kept for older clients: the same report, which removes nothing.</summary>
    /// <param name="after">The previous report's continuation id, or null for the first page.</param>
    /// <returns>Report-only counts, readiness or skipped reason, and the next continuation id, if any.</returns>
    [HttpPost("Overrides/Prune")]
    public ActionResult PruneOverrides([FromQuery] Guid? after = null) => MissingOverridesReport(after);

    private ActionResult MissingOverridesReport(Guid? after)
    {
        var user = CurrentUser();
        if (user is null) return Unauthorized();
        var report = MissingItemReporter.Report(_store, _libraryManager, user.Id, after,
            HttpContext?.RequestAborted ?? default, services: HttpContext?.RequestServices);
        return Ok(report);
    }

    /// <summary>Creates or replaces the person's explicit settings for a title, its season, its series or one of its collections.</summary>
    /// <param name="itemId">The item the person is looking at.</param>
    /// <param name="layer">The settings.</param>
    /// <param name="scope">title (default), season, series or collection.</param>
    /// <param name="collectionId">The collection, for scope collection.</param>
    /// <returns>The stored override.</returns>
    [HttpPut("Overrides/{itemId}")]
    [RequestSizeLimit(MaxPersonBodyBytes)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<ItemOverride> PutOverride([FromRoute] Guid itemId, [FromBody] SettingsLayer layer, [FromQuery] OverrideScope? scope, [FromQuery] Guid? collectionId)
    {
        var user = CurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        var effectiveScope = scope ?? OverrideScope.Title;
        if (effectiveScope == OverrideScope.Library)
        {
            return BadRequest(new ApiProblem("Library settings are saved with Me/Settings (libraries), not as an override.", Array.Empty<ValidationError>()) { Code = "invalid-override-scope" });
        }

        var target = ResolveTarget(user, itemId, effectiveScope, collectionId);
        if (target.Error is not null)
        {
            return target.Error;
        }

        var errors = SettingsValidator.ValidateLayer(layer, EngineServices.Current.Languages);
        if (errors.Count > 0)
        {
            return BadRequest(new ApiProblem("The settings are not valid.", errors));
        }

        // Changed on the stored document as it is when the store's lock is taken, not on a copy read before: a removal, a "remove all" or a recorded track change
        // landing in between is neither undone nor lost. The document exists first (seeded when the person has none); it is the fallback only if the file is gone
        // by the time the update runs.
        var seeded = GetOrSeed(user);
        ItemOverride? stored = null;

        // Only explicit settings count against the cap (WithOverride refuses with null): remembered track changes are not capped, so they must not use it up.
        var saved = Update(user, current =>
        {
            PersonStorageAccess.RequireSnapshot(seeded, current);
            return PersonDocuments.WithOverride(current ?? seeded, target.Id, effectiveScope, target.Name, layer, DateTime.UtcNow, out stored);
        });
        if (!saved)
        {
            return BadRequest(new ApiProblem($"At most {SettingsValidator.MaxOverrides} overrides are allowed.", Array.Empty<ValidationError>()) { Code = "override-limit" });
        }

        Record(user, $"You changed your settings for {target.Name}", target.Id, Scope(effectiveScope));
        return Ok(stored);
    }

    /// <summary>Removes the person's override for a title, its season, its series or one of its collections.</summary>
    /// <param name="itemId">The item the person is looking at.</param>
    /// <param name="scope">title (default), season, series or collection.</param>
    /// <param name="collectionId">The collection, for scope collection.</param>
    /// <param name="manual">True to remove only the remembered track change (explicit settings stay).</param>
    /// <returns>No content.</returns>
    [HttpDelete("Overrides/{itemId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult DeleteOverride([FromRoute] Guid itemId, [FromQuery] OverrideScope? scope, [FromQuery] Guid? collectionId, [FromQuery] bool manual = false)
    {
        if (itemId == Guid.Empty)
            return BadRequest(new ApiProblem("An item id is required. To remove all overrides, use DELETE Me/Overrides/All.", Array.Empty<ValidationError>()));
        var user = CurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        var effectiveScope = scope ?? OverrideScope.Title;
        if (effectiveScope == OverrideScope.Library)
        {
            return BadRequest(new ApiProblem("Library settings are saved with Me/Settings (libraries), not as an override.", Array.Empty<ValidationError>()) { Code = "invalid-override-scope" });
        }

        Target target;
        var stored = _store.TryGet(user.Id);
        if (stored?.FindOverride(itemId) is { } own && own.Scope == effectiveScope)
        {
            // What the list shows is removed by the id it is stored under, with no item lookup: a collection row (the page sends no collectionId),
            // an item that is gone or hidden and an entry whose scope doesn't fit the item's type all work.
            target = new Target(itemId, CurrentName(user, itemId), null);
        }
        else
        {
            target = ResolveTarget(user, itemId, effectiveScope, collectionId);
            if (target.Error is NotFoundResult && effectiveScope == OverrideScope.Collection && collectionId is { } held && stored?.FindOverride(held) is { Scope: OverrideScope.Collection })
            {
                // The item is gone (or the person can't see it any more): what they stored for its collection can still be removed, by its own id.
                target = new Target(held, CurrentName(user, held), null);
            }
        }

        if (target.Error is not null)
        {
            return target.Error;
        }

        // Read again under the store's lock, so a "remove all" or a recorded track change meeting this call can't be overwritten by it.
        ItemOverride? found = null;
        var removed = Update(user, current =>
        {
            PersonStorageAccess.RequireSnapshot(stored, current);
            found = current?.FindOverride(target.Id);
            if (current is null || found is null || (manual && found.Manual is null))
            {
                return null;
            }

            var doc = current.Clone();
            if (manual)
            {
                PersonDocuments.RemoveManual(doc, target.Id, DateTime.UtcNow);
            }
            else
            {
                doc.Overrides.RemoveAll(o => PersonSettings.SameId(o.ItemId, target.Id));
            }

            return doc;
        });
        if (removed)
        {
            var name = OverrideSummaries.ActivityNameOf(target.Name, found?.Name);
            Record(user, manual ? $"You removed a remembered track change for {name}" : $"You removed your settings for {name}", target.Id, Scope(effectiveScope));
        }

        return NoContent();
    }

    /// <summary>Lists the person's show and movie overrides (explicit settings and remembered track changes), with their items' current names and libraries.</summary>
    /// <returns>The overrides, in the order they are stored.</returns>
    [HttpGet("Overrides")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public ActionResult<IReadOnlyList<OverrideSummary>> GetOverrides()
    {
        var user = CurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        PersonStorageAccess.Require(_store, user.Id, writing: false);
        var settings = _store.TryGet(user.Id);
        return Ok(LibraryQueries.Read(() => OverrideSummaries.Build(_libraryManager, user, settings)));
    }

    /// <summary>Removes every override of the person, explicit settings and remembered track changes alike.</summary>
    /// <returns>No content.</returns>
    [HttpDelete("Overrides/All")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public ActionResult DeleteOverrides()
    {
        var user = CurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        if (Update(user, PersonDocuments.WithoutOverrides))
        {
            Record(user, "You removed all your show and movie overrides");
        }

        return NoContent();
    }

    /// <summary>
    /// Gets what the "Audio and subtitles (Babelfin)" dialog needs for an item: the movie, video or show an override for it is stored under (a season or an
    /// episode stands for its show), its library, the stored override, what applies without that override, and whether a season or episode override sits under the show.
    /// </summary>
    /// <param name="itemId">The item the person opened the menu for.</param>
    /// <returns>The target.</returns>
    [HttpGet("Overrides/Target/{itemId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<OverrideTarget> GetOverrideTarget([FromRoute] Guid itemId)
    {
        var user = CurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        var item = itemId == Guid.Empty ? null : LibraryQueries.Read(() => _libraryManager.GetItemById<BaseItem>(itemId, user));
        if (item is null)
        {
            return NotFound();
        }

        var kind = item.GetBaseItemKind();
        var seriesId = item switch
        {
            Episode episode => episode.SeriesId,
            Season season => season.SeriesId,
            _ => Guid.Empty,
        };
        if (OverrideTargets.For(kind, item.Id, seriesId) is not { } key)
        {
            var message = OverrideTargets.IsSupported(kind) ? "This item has no series." : "Overrides are for shows and movies only.";
            return BadRequest(new ApiProblem(message, Array.Empty<ValidationError>()) { Code = "invalid-override-target" });
        }

        var target = key.Id == item.Id ? item : LibraryQueries.Read(() => _libraryManager.GetItemById<BaseItem>(key.Id, user));
        if (target is null)
        {
            return NotFound();
        }

        // What applies without the person's override on the target: the same resolution as for playback, from their document minus that entry.
        var stored = GetOrSeed(user);
        var context = LibraryQueries.Read(() => _contextBuilder.Build(target, user, ClaimsHelper.GetClient(User)));
        var admin = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var inherited = OverrideTargets.Inherited(stored, admin, context, key, EngineServices.Current.Languages);
        var lookups = new PersonLookups(_libraryManager, user);
        var hasNarrower = key.Scope == OverrideScope.Series
            && LibraryQueries.Read(() => OverrideTargets.HasNarrower(stored.Overrides, key.Id, ids => OverrideTargets.AnyInShow(lookups, ids, key.Id)));

        // Only a library the person can see is named, even for an item that also sits in one they can't.
        var (libraryIds, libraryNames) = LibraryQueries.Read(() => lookups.LibrariesOf(target));
        return Ok(new OverrideTarget(
            key.Id.ToString("N"),
            key.Scope,
            target.Name ?? string.Empty,
            target.GetBaseItemKind().ToString(),
            libraryIds.Length > 0 ? libraryIds[0].ToString("N") : null,
            libraryNames.Length > 0 ? libraryNames[0] : null,
            stored.FindOverride(key.Id)?.Clone(),
            inherited,
            hasNarrower));
    }

}
