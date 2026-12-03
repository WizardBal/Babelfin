using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using JellyfinUser = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.Babelfin.Api;

public partial class MeController
{
    /// <summary>Flags burned-in subtitles on a title, its season, its series or one of its collections (for this person only, until an admin approves).</summary>
    /// <param name="itemId">The item the person is looking at.</param>
    /// <param name="request">The languages and scope.</param>
    /// <param name="collectionId">The collection, for scope collection (the body's collectionId also works).</param>
    /// <returns>The stored flag.</returns>
    [HttpPost("BurnedIn/{itemId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<BurnedInFlag> PostBurnedIn([FromRoute] Guid itemId, [FromBody] BurnedInRequest request, [FromQuery] Guid? collectionId)
    {
        var user = CurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        if (request is null)
        {
            return BadRequest(new ApiProblem("The languages are missing.", Array.Empty<ValidationError>()) { Code = "missing-settings" });
        }

        if (request.Scope == OverrideScope.Library)
        {
            return LibraryScopeForbidden();
        }

        var target = ResolveTarget(user, itemId, request.Scope, collectionId ?? request.CollectionId);
        if (target.Error is not null)
        {
            return target.Error;
        }

        var languages = EngineServices.Current.Languages;
        var errors = SettingsValidator.ValidateLanguages(request.Languages, languages);
        if (errors.Count > 0)
        {
            return BadRequest(new ApiProblem("The languages are not valid.", errors));
        }

        var codes = request.Languages
            .Select(l => languages.Resolve(l)!.Code)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var seeded = GetOrSeed(user);
        BurnedInFlag? flag = null;
        if (!Update(user, current =>
        {
            PersonStorageAccess.RequireSnapshot(seeded, current);
            var doc = (current ?? seeded).Clone();
            flag = doc.BurnedIn.FirstOrDefault(f => PersonSettings.SameId(f.ItemId, target.Id) && f.Scope == request.Scope);
            if (flag is null)
            {
                if (doc.BurnedIn.Count >= SettingsValidator.MaxBurnedIn)
                {
                    return null;
                }

                flag = new BurnedInFlag { ItemId = target.Id.ToString("N"), Scope = request.Scope };
                doc.BurnedIn.Add(flag);
            }

            flag.Name = target.Name;
            flag.Languages = codes;
            flag.SetAt = DateTime.UtcNow;
            flag.SetBy = user.Id.ToString("N");
            return doc;
        }))
        {
            return BadRequest(new ApiProblem($"At most {SettingsValidator.MaxBurnedIn} burned-in flags are allowed.", Array.Empty<ValidationError>()) { Code = "burned-in-limit" });
        }
        Record(user, $"You flagged burned-in subtitles on {target.Name}", target.Id, Scope(request.Scope));
        return Ok(flag);
    }

    /// <summary>Removes the person's burned-in flag on a title, its season, its series or one of its collections.</summary>
    /// <param name="itemId">The item the person is looking at.</param>
    /// <param name="scope">title (default), season, series or collection.</param>
    /// <param name="collectionId">The collection, for scope collection.</param>
    /// <returns>No content.</returns>
    [HttpDelete("BurnedIn/{itemId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult DeleteBurnedIn([FromRoute] Guid itemId, [FromQuery] OverrideScope? scope, [FromQuery] Guid? collectionId)
    {
        var user = CurrentUser();
        if (user is null)
        {
            return Unauthorized();
        }

        var effectiveScope = scope ?? OverrideScope.Title;
        if (effectiveScope == OverrideScope.Library)
        {
            return LibraryScopeForbidden();
        }

        var target = ResolveTarget(user, itemId, effectiveScope, collectionId);
        if (target.Error is not null)
        {
            return target.Error;
        }

        if (Update(user, current =>
        {
            if (current is null || !current.BurnedIn.Any(f => PersonSettings.SameId(f.ItemId, target.Id) && f.Scope == effectiveScope))
            {
                return null;
            }

            var doc = current.Clone();
            doc.BurnedIn.RemoveAll(f => PersonSettings.SameId(f.ItemId, target.Id) && f.Scope == effectiveScope);
            return doc;
        }))
        {
            Record(user, $"You removed the burned-in subtitles flag on {target.Name}", target.Id, Scope(effectiveScope));
        }

        return NoContent();
    }

    private Target ResolveTarget(JellyfinUser user, Guid itemId, OverrideScope scope, Guid? collectionId)
    {
        var item = itemId == Guid.Empty ? null : LibraryQueries.Read(() => _libraryManager.GetItemById<BaseItem>(itemId, user));
        if (item is null)
        {
            return new Target(Guid.Empty, null, NotFound());
        }

        Guid targetId;
        switch (scope)
        {
            case OverrideScope.Title:
                return new Target(item.Id, item.Name, null);
            case OverrideScope.Season:
                targetId = item switch
                {
                    Episode episode => episode.SeasonId,
                    Season => item.Id,
                    _ => Guid.Empty,
                };
                if (targetId == Guid.Empty)
                {
                    return new Target(Guid.Empty, null, BadRequest(new ApiProblem("This item has no season.", Array.Empty<ValidationError>()) { Code = "invalid-override-target" }));
                }

                break;
            case OverrideScope.Series:
                targetId = item switch
                {
                    Episode episode => episode.SeriesId,
                    Season season => season.SeriesId,
                    Series => item.Id,
                    _ => Guid.Empty,
                };
                if (targetId == Guid.Empty)
                {
                    return new Target(Guid.Empty, null, BadRequest(new ApiProblem("This item has no series.", Array.Empty<ValidationError>()) { Code = "invalid-override-target" }));
                }

                break;
            case OverrideScope.Collection:
                if (collectionId is not { } wanted || wanted == Guid.Empty)
                {
                    return new Target(Guid.Empty, null, BadRequest(new ApiProblem("Name the collection with collectionId.", Array.Empty<ValidationError>()) { Code = "invalid-collection-target" }));
                }

                if (!(item is BoxSet && item.Id == wanted) && !CollectionsHolding(user, item).Contains(wanted))
                {
                    return new Target(Guid.Empty, null, BadRequest(new ApiProblem("This item is not in that collection.", Array.Empty<ValidationError>()) { Code = "invalid-collection-target" }));
                }

                targetId = wanted;
                break;
            default:
                return new Target(Guid.Empty, null, LibraryScopeForbidden());
        }

        var targetItem = LibraryQueries.Read(() => _libraryManager.GetItemById<BaseItem>(targetId, user));
        return targetItem is null ? new Target(Guid.Empty, null, NotFound()) : new Target(targetItem.Id, targetItem.Name, null);
    }

    private HashSet<Guid> CollectionsHolding(JellyfinUser user, BaseItem item)
    {
        var ids = new HashSet<Guid>(_collectionManager.GetCollectionsContainingItem(user, item.Id).Select(c => c.Id));
        var seriesId = item switch
        {
            Episode episode => episode.SeriesId,
            Season season => season.SeriesId,
            _ => Guid.Empty,
        };
        if (seriesId != Guid.Empty)
        {
            ids.UnionWith(_collectionManager.GetCollectionsContainingItem(user, seriesId).Select(c => c.Id));
        }

        return ids;
    }

}
