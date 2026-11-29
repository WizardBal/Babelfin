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

/// <summary>
/// The admin's Babelfin API, under {BaseUrl}/Babelfin/Admin. Requires elevation. Endpoints that act on one person check
/// item ids as that person.
/// </summary>
/// <remarks>
/// Behavior:
/// <list type="bullet">
/// <item><c>PUT Admin/Settings</c> validates with a language table built from the body's own aliases (so a new alias can be used in the same save),
/// keeps <see cref="PluginConfiguration.ConfigVersion"/> current and drops the retired probe fields; <see cref="PluginConfiguration.LastUpgradeNote"/>
/// is taken from the body when the body names it (sending it empty dismisses the note). Without <c>fields</c>, only the top-level properties the
/// body names change; every omitted one keeps its stored value, and validation runs on the merged result.</item>
/// <item><c>PUT Admin/Users/{userId}/Settings</c> takes the editable layers and the locks from the body; the id, name, seed facts (except "confirmed")
/// and remembered manual changes for unchanged audio/subtitle choices stay as stored, exactly as for the person's own save. A library-scope flag in a person's document is a 400:
/// whole-library flags belong in the admin configuration. The body is merged into the document the store holds when its lock is taken
/// (<see cref="IPersonStore.Update"/>), not a copy read earlier, so an override removed, a "remove all" or a track change recorded meanwhile is neither undone nor lost.</item>
/// <item>Approving a burned-in flag merges its languages into an existing shared flag for the same item and scope; the shared flag records the person
/// who set it in <see cref="BurnedInFlag.SetBy"/>. The person's own flag is kept (nothing is deleted). Without <c>scope</c>, the person's first flag on
/// the item is approved.</item>
/// <item><c>Admin/Libraries</c> lists every library (no visibility filter) with its computed facts; folder locations are not included.</item>
/// <item>The export carries each person's current Jellyfin name, so a file moved to another server can be matched by name.</item>
/// <item>every admin save writes a <c>settings-changed</c> activity entry: server-wide changes with no person, changes to one person's document for that
/// person (worded so it names no other person). <c>PUT Admin/Users/{userId}/Settings</c> applies or restores the person's Jellyfin remember flags when
/// "let Babelfin handle next-episode tracks" changes, like the person's own save. After an applied import, each imported person keeps the record of Jellyfin
/// changes this server had (a file never brings one in), and the remember flags follow the imported switch.</item>
/// <item>Turning compatibility mode off in <c>PUT Admin/Settings</c> (or through an applied <c>Admin/Import</c> or <c>Admin/ResetAll</c>) starts
/// <see cref="ICompatibilityWriter.UndoAllAsync"/> once, in the background, from the plugin's ConfigurationChanged handler (installed at startup, and also
/// covering Jellyfin's generic plugin-configuration endpoint); the answer doesn't wait.</item>
/// <item><c>Admin/Import</c> and <c>Admin/ResetAll</c> refuse to save the server settings when an admin change landed since they read them; the apps
/// that playback requests discover and stamp as seen meanwhile are not admin changes and are ignored by that check.</item>
/// <item><c>POST Admin/Users/{userId}/CopyTo/{targetUserId}</c> copies the everyday layer, "use my everyday settings everywhere", libraries, smart rules, the
/// explicit settings of overrides and the collection order. The target keeps their locks, remembered track changes, burned-in flags, seed, on/off switch and
/// "handle next-episode tracks". Entries naming items or libraries the target can't see are left out and listed in the answer; copying to oneself is a 400.</item>
/// <item><c>GET Admin/Users/{userId}/Overrides</c> lists the person's overrides like <c>GET Me/Overrides</c> (items looked up as that person; none for a person with no
/// file, and no file is created). <c>DELETE Admin/Users/{userId}/Overrides/All</c> removes them all and <c>DELETE Admin/Users/{userId}/Overrides/{itemId}</c> one, by the
/// stored id (the item need not exist; <c>scope</c> is accepted and not needed). Each answers 204 whether or not something was there, and writes an activity entry for
/// the person only when something was removed: "An admin removed your override for {name}" (the name as the person sees it, else the stored one, else "a title") and
/// "An admin removed all your show and movie overrides". Each reads and writes the person's document as one step under the store's lock
/// (<see cref="IPersonStore.Update"/>), so a track change recorded meanwhile isn't overwritten.</item>
/// <item><c>PUT Admin/Users/{userId}/Settings?keepOverrides=true</c> keeps the person's stored overrides exactly and does not validate or access-check the body's;
/// without it nothing changes.</item>
/// <item><c>GET Admin/Activity</c>: 100 entries by default, at most <see cref="ActivityLog.RingSize"/>. <c>GET Admin/Playback</c> is empty when no play registry is running.</item>
/// <item><c>POST Admin/ResetAll</c> first writes the <c>GET Admin/Export</c> document to <c>{DataPath}/babelfin/backups/babelfin-settings-before-reset-{UTC
/// yyyyMMdd-HHmmss}.json</c> (never over an existing file: <c>-2</c>, <c>-3</c>… are added); when that fails it answers 500 and changes nothing. Each person
/// whose Jellyfin user still exists then gets what a new person gets (their locks go too); the record of Jellyfin changes is kept and "handle next-episode
/// tracks" is on, its default, so the remember flags stay off (or are turned off when they were on). Documents of users who no longer exist are left alone (the backup holds them),
/// and one person's failure is logged without stopping the others. Last, the admin settings become the shipped defaults, so turning compatibility mode off
/// puts back the remembered selections it wrote.</item>
/// </list>
/// </remarks>
[ApiController]
[StorageApiErrors]
[Route("Babelfin/Admin")]
[Authorize(Policy = Policies.RequiresElevation)]
[Produces("application/json")]
[ProducesResponseType(StatusCodes.Status409Conflict)]
public partial class AdminController : ControllerBase
{
    /// <summary>
    /// The largest request body <c>POST Admin/Import</c> accepts, in bytes. A full backup holds every person's document (each may carry many uncapped
    /// remembered track changes) and the server settings, so this is set well above the person routes' <see cref="MeController.MaxPersonBodyBytes"/>,
    /// and above the web server's 30 MB default, while still bounding what one request can hold in memory. Only an administrator can send it.
    /// </summary>
    internal const long MaxImportBodyBytes = 128 * 1024 * 1024;

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IPersonStore _store;
    private readonly ILibraryFacts _facts;
    private readonly IProfileResolver _resolver;
    private readonly IServerConfigurationManager? _serverConfiguration;
    private readonly IActivityLog? _activity;
    private readonly IRememberFlags? _rememberFlags;
    private readonly IPlayRegistry? _playRegistry;
    private readonly ILogger _logger;

    /// <summary>Initializes a new instance of the <see cref="AdminController"/> class.</summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="userManager">User manager.</param>
    /// <param name="store">The per-person store.</param>
    /// <param name="facts">Library facts.</param>
    /// <param name="resolver">The profile resolver (its cache is dropped after a save).</param>
    /// <param name="serverConfiguration">Server configuration (the metadata language used when seeding), when available.</param>
    /// <param name="activity">Babelfin's activity log, when available.</param>
    /// <param name="rememberFlags">The people's remember-flags switch, when available.</param>
    /// <param name="playRegistry">The live play registry, when available.</param>
    /// <param name="logger">Logger, when available.</param>
    public AdminController(
        ILibraryManager libraryManager,
        IUserManager userManager,
        IPersonStore store,
        ILibraryFacts facts,
        IProfileResolver resolver,
        IServerConfigurationManager? serverConfiguration = null,
        IActivityLog? activity = null,
        IRememberFlags? rememberFlags = null,
        IPlayRegistry? playRegistry = null,
        ILogger<AdminController>? logger = null)
    {
        _activity = activity;
        _rememberFlags = rememberFlags;
        _playRegistry = playRegistry;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _store = store;
        _facts = facts;
        _resolver = resolver;
        _serverConfiguration = serverConfiguration;
    }

    /// <summary>Gets the admin configuration.</summary>
    /// <returns>The configuration.</returns>
    [HttpGet("Settings")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<PluginConfiguration> GetSettings()
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return NotRunning();
        }

        lock (plugin.ConfigLock)
        {
            return Ok(ImportPlanner.CloneAdmin(plugin.Configuration));
        }
    }

    /// <summary>Gets the shipped settings (a fresh configuration): what the admin page shows when nothing is stored and what
    /// "Restore defaults" puts back.</summary>
    /// <returns>The shipped configuration.</returns>
    [HttpGet("Defaults")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<PluginConfiguration> GetShippedDefaults() => Ok(ShippedDefaults());

    /// <summary>Validates and saves the admin configuration (admin regex patterns must compile with the non-backtracking engine).</summary>
    /// <param name="body">The flat configuration body and optional expected field values.</param>
    /// <returns>The saved configuration.</returns>
    /// <param name="fields">Optional comma-separated editable fields; everyday requires leaf paths. Omitted, only the top-level properties the body
    /// names change and every other one keeps its stored value.</param>
    [HttpPut("Settings")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<PluginConfiguration> PutSettingsRequest([FromBody] JsonElement body, [FromQuery] string? fields = null)
        => SettingsUpdateRequest.TryRead<PluginConfiguration>(body, fields, out var config, out var expected, out var error, ControllerContext.HttpContext)
            ? PutSettingsCore(config!, fields, expected, body)
            : BadRequest(error);

    /// <summary>Saves an already decoded configuration. Without <paramref name="fields"/> the decoded object replaces the configuration as a whole
    /// (there is no body to tell which properties were sent).</summary>
    [NonAction]
    public ActionResult<PluginConfiguration> PutSettings(PluginConfiguration config, string? fields = null)
        => PutSettingsCore(config, fields, null);

    private ActionResult<PluginConfiguration> PutSettingsCore(PluginConfiguration config, string? fields, JsonElement? expectedValues, JsonElement? requestBody = null)
    {
        using var writeActor = PersonWriteActor.Admin(ControllerContext.HttpContext?.User);
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return NotRunning();
        }

        if (config is null)
        {
            return BadRequest(new ApiProblem("The settings are missing.", Array.Empty<ValidationError>()) { Code = "missing-settings" });
        }

        lock (plugin.ConfigLock)
        {
            if (fields is null && ControllerContext.HttpContext?.Request.Query.ContainsKey("fields") == true) fields = string.Empty;
            if (!SettingsIntent.TryParse(fields, admin: true, server: true, out var intent, out var intentError))
                return BadRequest(intentError);
            intent?.ReadExpected(ControllerContext.HttpContext?.Request, expectedValues);
            intent?.CheckExpected(plugin.Configuration);
            if (intent is not null) config = intent.Apply(plugin.Configuration, config);
            else if (requestBody is { } present) config = MergePresent(plugin.Configuration, config, present);
            SettingsValidator.PrepareAdmin(config);
            var languages = new EngineServices(config).Languages;
            var errors = intent is null ? SettingsValidator.ValidateAdmin(config, languages) : intent.Validate(config, languages, plugin.Configuration);
            if (errors.Count > 0)
            {
                return BadRequest(new ApiProblem("The settings are not valid.", errors));
            }

            config.ConfigVersion = PluginConfiguration.CurrentVersion;
            config.ProbeAudioLanguage = null;
            config.ProbeSubtitleLanguage = null;
            config.ProbeReplaceRequestIndices = null;
            config.ReplaceRequestIndices = null;
            plugin.UpdateConfiguration(config);
            _resolver.Invalidate(null);
            Record(null, "An admin changed Babelfin's server settings");
            return Ok(ImportPlanner.CloneAdmin(plugin.Configuration));
        }
    }

    /// <summary>
    /// The configuration a save without field intent stores: the stored configuration with only the top-level properties the request body names
    /// (matched case-insensitively, as the person routes do) taken from the decoded body. A named property set to <c>null</c> is taken too, so
    /// <see cref="SettingsValidator.PrepareAdmin"/> restores an empty list and a nullable switch becomes automatic.
    /// </summary>
    /// <param name="stored">The stored configuration (not changed).</param>
    /// <param name="body">The decoded body.</param>
    /// <param name="requestBody">The body as sent.</param>
    /// <returns>A new configuration.</returns>
    internal static PluginConfiguration MergePresent(PluginConfiguration stored, PluginConfiguration body, JsonElement requestBody)
    {
        var named = requestBody.ValueKind == JsonValueKind.Object
            ? requestBody.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = ImportPlanner.CloneAdmin(stored);
        foreach (var property in typeof(PluginConfiguration).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            // The XML-only twins of the lists are not part of the JSON body.
            if (!property.CanRead || !property.CanWrite || property.GetIndexParameters().Length > 0
                || property.IsDefined(typeof(JsonIgnoreAttribute), inherit: true) || !named.Contains(property.Name))
            {
                continue;
            }

            property.SetValue(merged, property.GetValue(body));
        }

        return merged;
    }

    /// <summary>Lists the per-app mode table: every app with its mode, and whether and when it was seen.</summary>
    /// <returns>The rows.</returns>
    [HttpGet("Apps")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<IReadOnlyList<AppModeDto>> GetApps()
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return NotRunning();
        }

        lock (plugin.ConfigLock)
        {
            return Ok(AppRows(plugin.Configuration));
        }
    }

    internal static IReadOnlyList<AppModeDto> AppRows(PluginConfiguration config)
        => (config.AppModes ?? new List<AppMode>())
            .Where(a => a is not null)
            .Select(a => new AppModeDto(a.Client ?? string.Empty, a.Mode, a.Seen, a.LastSeen, config.RemembersPrePlayChoices(a.Client), a.SeenOnly))
            .ToList();

    private static PluginConfiguration ShippedDefaults()
    {
        var shipped = new PluginConfiguration();
        shipped.Upgrade();
        return shipped;
    }
}
