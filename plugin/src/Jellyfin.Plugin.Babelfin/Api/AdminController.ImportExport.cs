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
    /// <summary>Downloads every Babelfin setting (admin and every person) as one JSON file.</summary>
    /// <returns>The file.</returns>
    /// <param name="allowPartial">True to export readable accounts and explicitly name omitted accounts; false retains the full-backup storage preflight.</param>
    [HttpGet("Export")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult Export([FromQuery] bool allowPartial = false)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return NotRunning();
        }

        var now = DateTime.UtcNow;
        var skipped = new List<SkippedAccount>();
        var people = StoredPeople(allowPartial ? skipped : null, writing: true);
        PluginConfiguration adminSnapshot;
        lock (plugin.ConfigLock)
        {
            adminSnapshot = ImportPlanner.CloneAdmin(plugin.Configuration);
        }

        var document = ImportPlanner.BuildExport(adminSnapshot, people, Plugin.VersionString, now);
        document.SkippedUsers = skipped;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, BabelfinJson.Options);
        return File(bytes, "application/json", "babelfin-settings-" + now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".json");
    }

    /// <summary>
    /// Resets every Babelfin setting: the admin settings become the shipped defaults (what <c>GET Admin/Defaults</c> returns), and every person whose
    /// Jellyfin user still exists starts again from a fresh seed of their Jellyfin preferences, without the admin's locks. Everything is first saved
    /// to a new file in Babelfin's backups folder, in the <c>GET Admin/Export</c> format, so <c>POST Admin/Import</c> can restore it; when that file
    /// can't be written, nothing is reset.
    /// </summary>
    /// <returns>The backup file and how many people were reset.</returns>
    /// <param name="allowPartial">Explicitly allow resetting readable accounts while reporting skipped accounts. False preserves the all-or-nothing storage preflight.</param>
    [HttpPost("ResetAll")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ResetAllReport>> ResetAll([FromQuery] bool allowPartial = false)
    {
        using var writeActor = PersonWriteActor.Admin(ControllerContext.HttpContext?.User);
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return NotRunning();
        }

        // A stable durable inventory survives read-side quarantine and cannot silently lose omitted accounts.
        var candidates = PersonStoreInventory.KnownIds(_store).ToArray();
        if (!allowPartial)
            foreach (var id in candidates) PersonStorageAccess.Require(_store, id, writing: true);

        string backupPath;
        var skipped = new List<SkippedAccount>();
        List<PersonSettings> backedUp;
        string adminObserved;
        try
        {
            var now = DateTime.UtcNow;
            backedUp = StoredPeople(allowPartial ? skipped : null, writing: true, candidates);
            PluginConfiguration adminSnapshot;
            lock (plugin.ConfigLock)
            {
                adminObserved = ComparableAdmin(plugin.Configuration);
                adminSnapshot = ImportPlanner.CloneAdmin(plugin.Configuration);
            }
            var document = ImportPlanner.BuildExport(adminSnapshot, backedUp, Plugin.VersionString, now);
            document.SkippedUsers = skipped;
            var name = "babelfin-settings-before-reset-" + now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            backupPath = AtomicJsonFile.WriteNew(plugin.BackupsFolder, name, document, BabelfinJson.Options);
            BackupRetention.PruneNewest(plugin.BackupsFolder, "babelfin-settings-before-reset-*.json", logger: _logger);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Babelfin] Couldn't back up the settings before resetting them; nothing was reset");
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new ApiProblem("The current settings couldn't be backed up, so nothing was reset. The server log has the details.", Array.Empty<ValidationError>()) { Code = "backup-failed" });
        }

        _logger.LogInformation("[Babelfin] Resetting every Babelfin setting; the previous settings were saved to {Backup}", backupPath);
        var report = await ResetPeopleAsync(backupPath, backedUp.ToDictionary(p => p.UserId), skipped).ConfigureAwait(false);

        lock (plugin.ConfigLock)
        {
            if (adminObserved == ComparableAdmin(plugin.Configuration))
            {
                plugin.UpdateConfiguration(ShippedDefaults());
                report = report with { AdminReset = true };
            }
            else
            {
                report = report with
                {
                    FailedNames = report.FailedNames.Append("Babelfin server settings").ToArray(),
                    AdminResetReason = "Server settings changed after the recovery backup and were not reset. Retry to create a current backup.",
                };
            }
        }
        _resolver.Invalidate(null);
        Record(null, report.FailedNames.Count == 0 ? "An admin reset all Babelfin settings" : "An admin reset " + report.People + " people's settings; server reset: " + report.AdminReset + "; problems: " + string.Join(", ", report.FailedNames));
        return ResetResult(report);
    }

    /// <summary>Imports a settings file: a preview by default; with <c>dryRun=false</c> the admin settings and the matched people's documents are replaced.</summary>
    /// <param name="document">The file's content.</param>
    /// <param name="dryRun">True (the default) to preview only.</param>
    /// <returns>The preview (or report).</returns>
    [HttpPost("Import")]
    [RequestSizeLimit(MaxImportBodyBytes)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ImportPreview>> ImportFile([FromBody] JsonElement document, [FromQuery] bool dryRun = true)
    {
        using var writeActor = PersonWriteActor.Admin(ControllerContext.HttpContext?.User);
        if (!ImportFileFormat.TryRead<ExportDocument>(document, personal: false, out var decoded, out var error)) return BadRequest(error! with { Applied = false });
        return await Import(decoded!, dryRun).ConfigureAwait(false);
    }

    /// <summary>Validates and imports an already decoded file. The HTTP boundary uses the plugin file format explicitly.</summary>
    [NonAction]
    public async Task<ActionResult<ImportPreview>> Import(ExportDocument document, bool dryRun = true)
    {
        using var writeActor = PersonWriteActor.Admin(ControllerContext.HttpContext?.User);
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return NotRunning();
        }

        if (document is null)
        {
            return BadRequest(new ApiProblem("The file is missing.", Array.Empty<ValidationError>(), Applied: false) { Code = "empty-import" });
        }

        var structureErrors = ImportStructure.Validate(document);
        if (structureErrors.Count > 0)
            return BadRequest(new ApiProblem("The import file is not valid.", structureErrors, Applied: false) { Code = "invalid-import" });

        if (document.Admin is null && document.Users.Count == 0)
            return BadRequest(new ApiProblem("The file contains no importable settings.", Array.Empty<ValidationError>(), Applied: false) { Code = "empty-import" });

        var users = _userManager.GetUsers().Select(u => new ImportTargetUser(u.Id, u.Username)).ToList();
        var imported = new Dictionary<Guid, (PersonSettings? Before, PersonSettings After)>();

        PluginConfiguration adminSnapshot;
        string adminObserved;
        lock (plugin.ConfigLock)
        {
            adminObserved = ComparableAdmin(plugin.Configuration);
            adminSnapshot = ImportPlanner.CloneAdmin(plugin.Configuration);
        }
        // Reading, preserving and writing person documents must not hold the configuration lock.
        var preview = ImportPlanner.Run(
            document,
            adminSnapshot,
            users,
            _store,
            new EngineServices(adminSnapshot).Languages,
            config =>
            {
                lock (plugin.ConfigLock)
                {
                    if (adminObserved != ComparableAdmin(plugin.Configuration))
                        throw new PersonStorageConflictException("Server settings changed during the import. Reload the preview and retry.");
                    plugin.UpdateConfiguration(config);
                }
            },
            dryRun,
            (before, after) => imported[after.UserId] = (before, after));
        if (preview.Applied)
        {
            _resolver.Invalidate(null);
            Record(null, "An admin imported Babelfin settings");
            foreach (var row in preview.Users.Where(r => r.Action != ImportUserPreview.Skip))
            {
                if (imported.TryGetValue(row.UserId, out var saved)
                    && !await AfterImportAsync(row.UserId, saved.Before, saved.After).ConfigureAwait(false))
                {
                    preview.Warnings.Add($"{row.UserName}: The settings were imported, but the Jellyfin remember flags could not be updated. Check the server log and retry.");
                }
            }
        }

        if (!dryRun && preview.StorageBlocked)
            return Conflict(new ApiProblem("Some existing settings use an unsupported format or belong to an archived account. Upgrade Babelfin or restore the Jellyfin account and restart, then preview the import again. "
                + (preview.Applied ? "Some settings were imported; review the failed accounts before retrying." : "Nothing was imported."),
                preview.Users.Where(row => row.Action == ImportUserPreview.Skip).Select(row => new ValidationError("users." + row.UserId.ToString("N"), row.Reason ?? "The settings could not be imported.")).ToArray(), Applied: preview.Applied, Import: preview)
            { Code = "import-blocked" });

        if (!dryRun && !preview.Applied)
            return BadRequest(new ApiProblem("No settings were applied from this file. Review the preview and account matching before retrying.",
                preview.Users.Where(row => row.Action == ImportUserPreview.Skip).Select(row => new ValidationError("users." + row.SourceUserId.ToString("N"), row.Reason ?? "This account could not be imported.")).ToArray(), Applied: false, Import: preview)
            { Code = "import-not-applied" });

        return Ok(preview);
    }

    /// <summary>Every stored person document, copied, with each person's current Jellyfin name (the people of an export).</summary>
    private List<PersonSettings> StoredPeople(List<SkippedAccount>? skipped = null, bool writing = true, IReadOnlyList<Guid>? candidates = null)
    {
        var people = new List<PersonSettings>();
        foreach (var id in candidates ?? PersonStoreInventory.KnownIds(_store))
        {
            var name = id.ToString("N");
            try
            {
                var user = _userManager.GetUserById(id);
                name = user?.Username ?? name;
                PersonStorageAccess.Require(_store, id, writing);
                var doc = _store.TryGet(id);
                if (doc is null) throw new IOException("The stored settings could not be read.");
                var copy = doc.Clone();
                copy.UserName = user?.Username ?? copy.UserName;
                people.Add(copy);
            }
            catch (Exception ex) when (skipped is not null)
            {
                _logger.LogWarning(ex, "[Babelfin] Skipped {UserId} in admin backup/export; original settings were retained", id);
                skipped.Add(new SkippedAccount(id, name, ex is PersonStorageConflictException ? ex.Message : "The existing settings could not be read safely. Check server storage and retry."));
            }
        }
        return people;
    }

    /// <summary>Resets stored documents of existing Jellyfin people; missing users are skipped, failures are named.</summary>
    internal async Task<ResetAllReport> ResetPeopleAsync(string backupPath, IReadOnlyDictionary<Guid, PersonSettings>? backedUp = null, IReadOnlyList<SkippedAccount>? skipped = null)
    {
        var people = 0;
        var failed = skipped?.Select(p => p.UserName).ToList() ?? new List<string>();
        var problems = skipped?.ToList() ?? new List<SkippedAccount>();
        foreach (var userId in backedUp?.Keys.ToArray() ?? _store.UserIds())
        {
            var name = userId.ToString("N");
            try
            {
                var user = _userManager.GetUserById(userId);
                if (user is null)
                {
                    continue;
                }

                name = user.Username;
                var fresh = PersonDocuments.Seed(user, _serverConfiguration);
                PersonSettings? before = null;
                if (!PersonStorageAccess.Update(_store, userId, current =>
                {
                    if (current is null)
                    {
                        return null;
                    }

                    if (backedUp is not null)
                    {
                        var snapshot = backedUp[userId];
                        PersonStorageAccess.RequireSnapshot(snapshot, current);
                        var comparable = current.Clone(); comparable.UserName = user.Username;
                        if (JsonSerializer.Serialize(comparable, BabelfinJson.Options) != JsonSerializer.Serialize(snapshot, BabelfinJson.Options))
                            throw new PersonStorageConflictException("These settings changed after the reset backup. They were not reset; retry to create a current backup.");
                    }
                    before = current;
                    fresh.StorageEpoch = current.StorageEpoch;
                    fresh.JellyfinChanges = current.JellyfinChanges?.Clone();
                    return fresh;
                }))
                {
                    throw new IOException("The stored settings were unavailable and were not reset.");
                }

                _resolver.Invalidate(userId);
                Record(userId, "An admin reset your Babelfin settings");
                if (await PersonDocuments.SyncRememberFlagsAsync(_rememberFlags, user, before, fresh, _store).ConfigureAwait(false) is not null)
                {
                    failed.Add(name);
                    problems.Add(new SkippedAccount(userId, name, "The settings were reset, but Jellyfin remember flags could not be restored. Check the server log and retry restoration."));
                    continue;
                }

                people++;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Babelfin] Couldn't reset the settings of {UserId}", userId);
                failed.Add(name);
                problems.Add(new SkippedAccount(userId, name, ex is PersonStorageConflictException ? ex.Message : "The settings could not be reset safely. Their previous data was retained; check server storage and retry."));
            }
        }

        return new ResetAllReport(Path.GetFileName(backupPath), "backups/" + Path.GetFileName(backupPath), people, failed) { SkippedUsers = skipped ?? Array.Empty<SkippedAccount>(), FailedUsers = problems };
    }

    internal ObjectResult ResetResult(ResetAllReport report)
        => report.People == 0 && report.FailedNames.Count > 0
            ? StatusCode(StatusCodes.Status500InternalServerError, report)
            : Ok(report);

    /// <summary>
    /// The server settings as the concurrent-change checks of Import and Reset All compare them. Discovery metadata is left out: the playback filter adds
    /// discovered app rows and stamps <see cref="AppMode.Seen"/> and <see cref="AppMode.LastSeen"/> in place, at any time and under its own lock, and
    /// none of that is an admin change.
    /// </summary>
    /// <param name="config">The configuration.</param>
    /// <returns>Its comparable JSON.</returns>
    internal static string ComparableAdmin(PluginConfiguration config)
    {
        var node = JsonSerializer.SerializeToNode(config, BabelfinJson.Options)!.AsObject();
        if (node["appModes"] is JsonArray rows)
        {
            for (var i = rows.Count - 1; i >= 0; i--)
            {
                if (rows[i] is not JsonObject row || row["seenOnly"]?.GetValue<bool>() == true)
                {
                    rows.RemoveAt(i);
                    continue;
                }

                row.Remove("seen");
                row.Remove("lastSeen");
            }
        }

        return node.ToJsonString();
    }

    private async Task<bool> AfterImportAsync(Guid userId, PersonSettings? before, PersonSettings imported)
    {
        try
        {
            Record(userId, "An admin imported your Babelfin settings");
            var user = _userManager.GetUserById(userId);
            return user is null || await PersonDocuments.SyncRememberFlagsAsync(_rememberFlags, user, before, imported, _store).ConfigureAwait(false) is null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Babelfin] Couldn't finish importing the settings of {UserId}", userId);
            return false;
        }
    }
}

/// <summary>The reset backup, successful person count, and names whose settings or remember flags could not be reset.</summary>
public sealed record ResetAllReport(string BackupFile, string BackupPath, int People, IReadOnlyList<string> FailedNames)
{
    /// <summary>Gets whether the server configuration was reset as part of this operation.</summary>
    public bool AdminReset { get; init; }

    /// <summary>Gets why the server configuration was left intact, when it changed after its backup.</summary>
    public string? AdminResetReason { get; init; }

    /// <summary>Gets every failed account with a reason, including incomplete Jellyfin flag restoration after a document reset.</summary>
    public IReadOnlyList<SkippedAccount> FailedUsers { get; init; } = Array.Empty<SkippedAccount>();

    /// <summary>Gets the accounts skipped during backup preflight; their files were never reset.</summary>
    public IReadOnlyList<SkippedAccount> SkippedUsers { get; init; } = Array.Empty<SkippedAccount>();
    /// <summary>Gets the result summary, including failures for API clients.</summary>
    public string Message => FailedNames.Count == 0 ? "All settings were reset." : "Reset with problems: " + string.Join(", ", FailedNames);
}
