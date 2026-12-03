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
    /// <summary>Reads Babelfin's activity log, newest first.</summary>
    /// <param name="limit">At most this many (default 100).</param>
    /// <param name="kind">Only this kind ("override-created", "correction-sent", "settings-changed"…).</param>
    /// <param name="userId">Only this person.</param>
    /// <returns>The entries.</returns>
    [HttpGet("Activity")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<ActivityEntry>> GetActivity([FromQuery] int? limit, [FromQuery] string? kind, [FromQuery] Guid? userId)
    {
        var count = Math.Clamp(limit ?? 100, 1, ActivityLog.RingSize);
        var filterKind = string.IsNullOrWhiteSpace(kind) ? null : kind.Trim();
        var filterUser = userId is { } id && id != Guid.Empty ? id : (Guid?)null;
        IReadOnlyList<ActivityEntry> entries = _activity?.Query(count, filterKind, filterUser) ?? Array.Empty<ActivityEntry>();
        return Ok(entries);
    }

    /// <summary>Lists the plays Babelfin is following now (the dashboard's "what's playing" card).</summary>
    /// <returns>The live entries.</returns>
    [HttpGet("Playback")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<PlayEntry>> GetPlayback()
    {
        IReadOnlyList<PlayEntry> entries = _playRegistry?.Snapshot() ?? Array.Empty<PlayEntry>();
        return Ok(entries);
    }

    /// <summary>Reports a bounded page of one person's missing item references without changing settings or recovery files.</summary>
    /// <param name="userId">The existing Jellyfin person.</param>
    /// <param name="after">The previous report's continuation id, or null for the first page.</param>
    /// <returns>Report-only counts, readiness or skipped reason, and the next continuation id, if any.</returns>
    [HttpGet("Users/{userId}/Overrides/Missing")]
    public ActionResult ReportMissingUserOverrides([FromRoute] Guid userId, [FromQuery] Guid? after = null) => MissingUserOverridesReport(userId, after);

    /// <summary>Deprecated alias of <c>GET Admin/Users/{userId}/Overrides/Missing</c>, kept for older clients: the same report, which removes nothing.</summary>
    /// <param name="userId">The existing Jellyfin person.</param>
    /// <param name="after">The previous report's continuation id, or null for the first page.</param>
    /// <returns>Report-only counts, readiness or skipped reason, and the next continuation id, if any.</returns>
    [HttpPost("Users/{userId}/Overrides/Prune")]
    public ActionResult PruneUserOverrides([FromRoute] Guid userId, [FromQuery] Guid? after = null) => MissingUserOverridesReport(userId, after);

    private ActionResult MissingUserOverridesReport(Guid userId, Guid? after)
    {
        using var writeActor = PersonWriteActor.Admin(ControllerContext.HttpContext?.User);
        if (userId == Guid.Empty || _userManager.GetUserById(userId) is null) return NotFound();
        var report = MissingItemReporter.Report(_store, _libraryManager, userId, after,
            HttpContext?.RequestAborted ?? default, services: HttpContext?.RequestServices);
        return Ok(report);
    }

    /// <summary>Lists every library with its computed facts and the admin's original-audio choice.</summary>
    /// <returns>The libraries.</returns>
    [HttpGet("Libraries")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<AdminLibraryDto>> GetLibraries()
    {
        var config = Plugin.Instance?.Configuration;
        var list = new List<AdminLibraryDto>();
        foreach (var folder in LibraryQueries.Read(() => _libraryManager.GetVirtualFolders()))
        {
            if (!Guid.TryParse(folder.ItemId, out var id) || id == Guid.Empty)
            {
                continue;
            }

            var fact = _facts.Get(id);
            var choice = config?.FindLibrary(id)?.OriginalAudio ?? OriginalAudioChoice.Auto;
            list.Add(new AdminLibraryDto(
                id.ToString("N"),
                folder.Name ?? string.Empty,
                folder.CollectionType?.ToString(),
                choice,
                LibraryView.IsOriginalAudio(choice, fact, folder.Name, config?.Starter),
                fact?.UsualOriginalLanguage,
                fact));
        }

        return Ok(list);
    }

    /// <summary>Asks for the library facts to be recomputed soon (in the background).</summary>
    /// <returns>Accepted.</returns>
    [HttpPost("Libraries/Refresh")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public ActionResult RefreshLibraries()
    {
        using var writeActor = PersonWriteActor.Admin(ControllerContext.HttpContext?.User);
        _facts.RequestRefresh();
        return Accepted();
    }

    private void Record(Guid? userId, string text, Guid? itemId = null)
    {
        _activity?.Add(new ActivityEntry(DateTime.UtcNow, ActivityKinds.SettingsChanged, userId, itemId, text));
        _logger.LogInformation("[Babelfin] Settings changed for {Person}: {Text}", userId?.ToString() ?? "the server", text);
    }

    private ObjectResult NotRunning()
        => StatusCode(StatusCodes.Status503ServiceUnavailable, new ApiProblem("Babelfin is not running.", Array.Empty<ValidationError>()) { Code = "not-running" });
}
