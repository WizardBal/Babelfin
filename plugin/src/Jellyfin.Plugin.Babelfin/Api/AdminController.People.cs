using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Babelfin.Activity;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Storage;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using JellyfinUser = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.Babelfin.Api;

public partial class AdminController
{
    /// <summary>
    /// Copies one person's settings to another: everyday, "use my everyday settings everywhere", libraries, smart rules, overrides' explicit settings and
    /// collection order. The target keeps their locks, remembered track changes, burned-in flags and switches.
    /// </summary>
    /// <param name="userId">The person to copy from.</param>
    /// <param name="targetUserId">The person to copy to.</param>
    /// <returns>The target's document and the entries left out.</returns>
    [HttpPost("Users/{userId}/CopyTo/{targetUserId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<CopySettingsResult> CopyTo([FromRoute] Guid userId, [FromRoute] Guid targetUserId)
    {
        using var writeActor = PersonWriteActor.Admin(ControllerContext.HttpContext?.User);
        var source = userId == Guid.Empty ? null : _userManager.GetUserById(userId);
        var target = targetUserId == Guid.Empty ? null : _userManager.GetUserById(targetUserId);
        if (source is null || target is null)
        {
            return NotFound();
        }

        if (source.Id == target.Id)
        {
            return BadRequest(new ApiProblem("Choose two different people.", Array.Empty<ValidationError>()) { Code = "copy-target-required" });
        }

        PersonStorageAccess.Require(_store, source.Id, writing: true);
        PersonStorageAccess.Require(_store, target.Id, writing: true);

        var stored = GetOrSeed(target);
        var targetObserved = JsonSerializer.Serialize(stored, BabelfinJson.Options);
        var incoming = PersonDocuments.ForCopy(GetOrSeed(source), stored);
        SettingsValidator.PreparePerson(incoming);
        var skipped = PersonDocuments.DropInaccessible(_libraryManager, incoming, target);
        var visibleTarget = stored.Clone();
        var hiddenTarget = PersonDocuments.DropInaccessible(_libraryManager, visibleTarget, target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        PersonSettings MergeCopy(PersonSettings latest)
        {
            var result = PersonDocuments.Merge(latest, PersonDocuments.ForCopy(incoming, latest), takeLocks: false, target);
            foreach (var row in latest.Overrides.Where(row => hiddenTarget.Contains(row.ItemId)))
            {
                result.Overrides.RemoveAll(candidate => PersonSettings.SameId(candidate.ItemId, Guid.Parse(row.ItemId)));
                result.Overrides.Add(row.Clone());
            }
            return result;
        }
        var merged = MergeCopy(stored);
        SettingsValidator.PreparePerson(merged);
        var errors = SettingsValidator.ValidatePerson(merged, EngineServices.Current.Languages, includeLocks: false);
        if (errors.Count > 0)
        {
            return BadRequest(new ApiProblem("The copied settings are not valid for this person.", errors));
        }

        string? backupFile = null;
        // Back up exactly the document replaced, under its own store lock, never the configuration lock.
        // Rebuild the copy body from the latest target so its switches, seed and burned-in flags stay local.
        PersonStorageAccess.Update(_store, target.Id, current =>
        {
            PersonStorageAccess.RequireSnapshot(stored, current);
            var latest = current ?? stored;
            if (targetObserved != JsonSerializer.Serialize(latest, BabelfinJson.Options))
                throw new PersonStorageConflictException("The target settings changed while the copy was prepared. Reload the settings and retry; nothing was copied.");
            var document = new ExportDocument { BabelfinVersion = Plugin.VersionString, ExportedAt = DateTime.UtcNow, Users = new List<PersonSettings> { latest.Clone() } };
            var backupsFolder = Path.Combine(_store.DataFolder, "backups");
            var prefix = "copy-" + target.Id.ToString("N") + "-";
            var name = prefix + DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
            backupFile = Path.GetFileName(AtomicJsonFile.WriteNew(backupsFolder, name, document, BabelfinJson.Options));
            BackupRetention.PruneNewest(backupsFolder, prefix + "*.json", logger: _logger);
            merged = MergeCopy(latest);
            return merged;
        });
        _resolver.Invalidate(target.Id);
        Record(target.Id, "An admin copied another person's Babelfin settings to yours");
        Record(null, $"An admin copied {source.Username}'s Babelfin settings to {target.Username}");
        return Ok(new CopySettingsResult(source.Id, target.Id, _store.TryGet(target.Id) ?? merged, skipped) { BackupFile = backupFile });
    }

    /// <summary>Lists every Jellyfin user with their Babelfin state (the first-run card).</summary>
    /// <returns>The people.</returns>
    [HttpGet("Users")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<AdminUserSummary>> GetUsers()
    {
        var rows = _userManager.GetUsers()
            .OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
            .Select(u =>
            {
                var doc = _store.TryGet(u.Id);
                IReadOnlyList<AssumedLanguage> assumed = doc?.Seed is { Confirmed: false } seed ? seed.Assumed : Array.Empty<AssumedLanguage>();
                return new AdminUserSummary(
                    u.Id,
                    u.Username,
                    doc is not null,
                    doc?.Enabled ?? true,
                    doc?.UseEverydayEverywhere ?? false,
                    assumed,
                    doc?.Seed?.Confirmed ?? false,
                    doc?.UpdatedAt,
                    doc is not null && TableModes.PersonPerLibrary(doc),
                    doc is null ? null : TableModes.TableOnly(doc.Everyday),
                    doc?.Libraries?.Count(l => TableModes.HasTableFields(l?.Settings)) ?? 0);
            })
            .ToList();
        return Ok(rows);
    }

    /// <summary>Gets one person's document (seeded and saved when they have none yet).</summary>
    /// <param name="userId">The person.</param>
    /// <returns>The document.</returns>
    [HttpGet("Users/{userId}/Settings")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<PersonSettings> GetUserSettings([FromRoute] Guid userId)
    {
        var user = userId == Guid.Empty ? null : _userManager.GetUserById(userId);
        if (user is null)
        {
            return NotFound();
        }

        return Ok(GetOrSeed(user));
    }

    /// <summary>Gets what each row of one person's "Audio and subtitles" table resolves to when left on Default.</summary>
    /// <param name="userId">The person.</param>
    /// <returns>The defaults.</returns>
    [HttpGet("Users/{userId}/Defaults")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<TableDefaultsDto> GetUserDefaults([FromRoute] Guid userId)
    {
        var user = userId == Guid.Empty ? null : _userManager.GetUserById(userId);
        if (user is null)
        {
            return NotFound();
        }

        var libraries = PersonDocuments.VisibleLibraries(_libraryManager, _facts, user);
        return Ok(TableDefaults.Build(GetOrSeed(user), Plugin.Instance?.Configuration ?? new PluginConfiguration(), libraries, _facts, EngineServices.Current.Languages));
    }

    /// <summary>Saves one person's document: their own layers and the admin's locks (item ids are checked as that person).</summary>
    /// <param name="userId">The person.</param>
    /// <param name="body">The flat settings body and optional expected field values.</param>
    /// <param name="keepOverrides">True to keep the person's stored overrides (with their remembered track changes) and ignore the body's: a page that doesn't edit overrides saves with this, so it never brings back a removed override or drops one added meanwhile.</param>
    /// <returns>The saved document.</returns>
    /// <param name="fields">Optional comma-separated field intent applied under the person update lock.</param>
    [HttpPut("Users/{userId}/Settings")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<ActionResult<PersonSettings>> PutUserSettingsRequest([FromRoute] Guid userId, [FromBody] JsonElement body, [FromQuery] bool keepOverrides = false, [FromQuery] string? fields = null)
        => SettingsUpdateRequest.TryRead<PersonSettings>(body, fields, out var settings, out var expected, out var error, ControllerContext.HttpContext)
            ? PutUserSettingsCore(userId, settings!, keepOverrides, fields, expected, body)
            : Task.FromResult<ActionResult<PersonSettings>>(BadRequest(error));

    /// <summary>Saves an already decoded person's document.</summary>
    [NonAction]
    public Task<ActionResult<PersonSettings>> PutUserSettings(Guid userId, PersonSettings settings, bool keepOverrides = false, string? fields = null)
        => PutUserSettingsCore(userId, settings, keepOverrides, fields, null);

    private async Task<ActionResult<PersonSettings>> PutUserSettingsCore(Guid userId, PersonSettings settings, bool keepOverrides, string? fields, JsonElement? expectedValues, JsonElement? requestBody = null)
    {
        using var writeActor = PersonWriteActor.Admin(ControllerContext.HttpContext?.User);
        var user = userId == Guid.Empty ? null : _userManager.GetUserById(userId);
        if (user is null)
        {
            return NotFound();
        }

        var rules = new PersonSaveRules(
            Admin: true,
            Import: false,
            LibraryScopeRefusal: null,
            HiddenItemsMessage: "Some items can't be found for this person.",
            HideAdminActor: false,
            ActivityText: "An admin changed your Babelfin settings");
        return await PersonSettingsSave.SaveAsync(
            _store,
            _libraryManager,
            _resolver,
            _rememberFlags,
            user,
            ControllerContext.HttpContext?.Request,
            () => GetOrSeed(user),
            text => Record(user.Id, text),
            (saved, _) => _store.TryGet(user.Id) ?? saved.Merged,
            rules,
            settings,
            keepOverrides,
            fields,
            expectedValues,
            requestBody).ConfigureAwait(false);
    }

    /// <summary>Lists one person's show and movie overrides (explicit settings and remembered track changes), with their items' current names and libraries as that person sees them.</summary>
    /// <param name="userId">The person.</param>
    /// <returns>The overrides, in the order they are stored (none for a person with no file).</returns>
    [HttpGet("Users/{userId}/Overrides")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<IReadOnlyList<OverrideSummary>> GetUserOverrides([FromRoute] Guid userId)
    {
        var user = userId == Guid.Empty ? null : _userManager.GetUserById(userId);
        if (user is null)
        {
            return NotFound();
        }

        PersonStorageAccess.Require(_store, user.Id, writing: false);
        var settings = _store.TryGet(user.Id);
        return Ok(LibraryQueries.Read(() => OverrideSummaries.Build(_libraryManager, user, settings)));
    }

    /// <summary>Removes every override of one person, explicit settings and remembered track changes alike.</summary>
    /// <param name="userId">The person.</param>
    /// <returns>No content.</returns>
    [HttpDelete("Users/{userId}/Overrides/All")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult DeleteUserOverrides([FromRoute] Guid userId)
    {
        using var writeActor = PersonWriteActor.Admin(ControllerContext.HttpContext?.User);
        var user = userId == Guid.Empty ? null : _userManager.GetUserById(userId);
        if (user is null)
        {
            return NotFound();
        }

        // Read, changed and written as one step under the store's lock, so a recorded track change can't be overwritten by this.
        if (PersonStorageAccess.Update(_store, user.Id, PersonDocuments.WithoutOverrides))
        {
            _resolver.Invalidate(user.Id);
            Record(user.Id, "An admin removed all your show and movie overrides");
        }

        return NoContent();
    }

    /// <summary>Removes one override of one person, with its remembered track change. The item need not exist any more.</summary>
    /// <param name="userId">The person.</param>
    /// <param name="itemId">The id the override is stored under (<c>ItemId</c> in the list).</param>
    /// <param name="scope">The override's scope as the list shows it. Accepted so the same call works for the person and the admin; the id alone names the entry, so it is not needed.</param>
    /// <returns>No content, whether or not the person had that override.</returns>
    [HttpDelete("Users/{userId}/Overrides/{itemId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult DeleteUserOverride([FromRoute] Guid userId, [FromRoute] Guid itemId, [FromQuery] OverrideScope? scope)
    {
        using var writeActor = PersonWriteActor.Admin(ControllerContext.HttpContext?.User);
        if (itemId == Guid.Empty)
            return BadRequest(new ApiProblem("An item id is required. To remove all overrides, use DELETE Admin/Users/{userId}/Overrides/All.", Array.Empty<ValidationError>()));
        var user = userId == Guid.Empty ? null : _userManager.GetUserById(userId);
        if (user is null)
        {
            return NotFound();
        }

        var currentName = LibraryQueries.Read(() => _libraryManager.GetItemById<BaseItem>(itemId, user)?.Name);
        ItemOverride? removed = null;
        if (PersonStorageAccess.Update(_store, user.Id, current => PersonDocuments.WithoutOverride(current, itemId, out removed)))
        {
            _resolver.Invalidate(user.Id);

            // The name as the person sees it, else the one stored with the override, else "a title".
            Record(user.Id, $"An admin removed your override for {OverrideSummaries.ActivityNameOf(currentName, removed?.Name)}", itemId);
        }

        return NoContent();
    }

    /// <summary>Approves a person's burned-in flag: it is copied into the admin configuration and applies to everyone.</summary>
    /// <param name="userId">The person who set the flag.</param>
    /// <param name="itemId">The flagged item.</param>
    /// <param name="scope">The flag's scope (optional; the person's first flag on the item otherwise).</param>
    /// <returns>The shared flag.</returns>
    [HttpPost("Users/{userId}/BurnedIn/{itemId}/Approve")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<BurnedInFlag> ApproveBurnedIn([FromRoute] Guid userId, [FromRoute] Guid itemId, [FromQuery] OverrideScope? scope)
    {
        using var writeActor = PersonWriteActor.Admin(ControllerContext.HttpContext?.User);
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return NotRunning();
        }

        var user = userId == Guid.Empty ? null : _userManager.GetUserById(userId);
        if (user is null || itemId == Guid.Empty || LibraryQueries.Read(() => _libraryManager.GetItemById<BaseItem>(itemId, user)) is null)
        {
            return NotFound();
        }

        PersonStorageAccess.Require(_store, user.Id, writing: true);
        var flag = _store.TryGet(user.Id)?.BurnedIn
            .FirstOrDefault(f => PersonSettings.SameId(f.ItemId, itemId) && (scope is null || f.Scope == scope));
        if (flag is null)
        {
            return NotFound();
        }

        lock (plugin.ConfigLock)
        {
            var config = ImportPlanner.CloneAdmin(plugin.Configuration);
            SettingsValidator.PrepareAdmin(config);
            var shared = config.BurnedIn.FirstOrDefault(f => PersonSettings.SameId(f.ItemId, itemId) && f.Scope == flag.Scope);
            if (shared is null)
            {
                if (config.BurnedIn.Count >= SettingsValidator.MaxBurnedIn)
                {
                    return BadRequest(new ApiProblem($"At most {SettingsValidator.MaxBurnedIn} shared burned-in flags are allowed.", Array.Empty<ValidationError>()) { Code = "burned-in-limit" });
                }

                shared = new BurnedInFlag { ItemId = itemId.ToString("N"), Scope = flag.Scope };
                config.BurnedIn.Add(shared);
            }

            shared.Name = flag.Name ?? shared.Name;
            shared.Languages = shared.Languages.Concat(flag.Languages).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            shared.SetAt = DateTime.UtcNow;
            shared.SetBy = user.Id.ToString("N");
            plugin.UpdateConfiguration(config);
            _resolver.Invalidate(null);
            Record(user.Id, $"An admin shared your burned-in subtitles flag on {shared.Name ?? "a title"} with everyone", itemId);
            return Ok(shared);
        }
    }

    private PersonSettings GetOrSeed(JellyfinUser user)
    {
        PersonStorageAccess.Require(_store, user.Id, writing: false);
        return _store.GetOrCreate(user.Id, () => PersonDocuments.Seed(user, _serverConfiguration));
    }
}
