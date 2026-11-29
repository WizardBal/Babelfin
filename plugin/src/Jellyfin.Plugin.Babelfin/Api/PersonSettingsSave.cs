using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Storage;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using JellyfinUser = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.Babelfin.Api;

/// <summary>What differs between a person saving their own settings (<c>PUT Me/Settings</c>, <c>POST Me/Import</c>) and an admin saving someone's
/// (<c>PUT Admin/Users/{userId}/Settings</c>).</summary>
/// <param name="Admin">True for an admin save: admin-only fields in the field intent, the locks validated and taken from the body.</param>
/// <param name="Import">True for a person's import: the import wording, structure check, import preparation and lists absent from the body are not preserved.</param>
/// <param name="LibraryScopeRefusal">The answer to a body with a library-scope burned-in flag (without keepOverrides), checked before validation; null for no such check.</param>
/// <param name="HiddenItemsMessage">The 400's message when the body names items the person can't see.</param>
/// <param name="HideAdminActor">True to report a field conflict caused by an admin as "admin", without the admin's id or name.</param>
/// <param name="ActivityText">The activity entry written for the person after the save.</param>
internal sealed record PersonSaveRules(bool Admin, bool Import, Func<ActionResult>? LibraryScopeRefusal, string HiddenItemsMessage, bool HideAdminActor, string ActivityText);

/// <summary>The person-settings save shared by the person's own save and the admin's save of one person's document.</summary>
internal static class PersonSettingsSave
{
    /// <summary>The response header that carries the codes of a save's warnings (comma-separated), for answers whose body can't carry them.</summary>
    internal const string WarningHeader = "X-Babelfin-Warning";

    /// <summary>
    /// Validates, access-checks and stores a body for a person whose Jellyfin user exists (the caller looked it up and opened any write actor), then drops
    /// the resolver's cache, records the activity entry and syncs the remember flags.
    /// </summary>
    /// <typeparam name="T">The answer's type.</typeparam>
    /// <param name="store">The person store.</param>
    /// <param name="libraryManager">The library manager (access checks).</param>
    /// <param name="resolver">The profile resolver.</param>
    /// <param name="rememberFlags">The remember-flags switch, when available.</param>
    /// <param name="user">The person whose document is saved.</param>
    /// <param name="request">The HTTP request, when there is one (the <c>fields</c> query and expected values).</param>
    /// <param name="getOrSeed">Reads the person's document, seeding it when there is none.</param>
    /// <param name="record">Writes an activity entry for the person.</param>
    /// <param name="view">Builds the 200 answer from what was saved and the save's warnings (null when there are none).</param>
    /// <param name="rules">What differs between the callers.</param>
    /// <param name="settings">The decoded body.</param>
    /// <param name="keepOverrides">True to keep the stored overrides and burned-in flags.</param>
    /// <param name="fields">The field intent, when given.</param>
    /// <param name="expectedValues">The expected field values, when given.</param>
    /// <param name="requestBody">The body as sent, when there is one.</param>
    /// <returns>The answer.</returns>
    internal static async Task<ActionResult<T>> SaveAsync<T>(
        IPersonStore store,
        ILibraryManager libraryManager,
        IProfileResolver resolver,
        IRememberFlags? rememberFlags,
        JellyfinUser user,
        HttpRequest? request,
        Func<PersonSettings> getOrSeed,
        Action<string> record,
        Func<MergeResult, IReadOnlyList<ApiWarning>?, T> view,
        PersonSaveRules rules,
        PersonSettings settings,
        bool keepOverrides,
        string? fields,
        JsonElement? expectedValues,
        JsonElement? requestBody)
    {
        var import = rules.Import;
        PersonStorageAccess.Require(store, user.Id, writing: true);

        if (settings is null)
        {
            return new BadRequestObjectResult(new ApiProblem(import ? "The file is empty." : "The settings are missing.", Array.Empty<ValidationError>()) { Code = import ? "empty-import" : "missing-settings" });
        }

        if (fields is null && request?.Query.ContainsKey("fields") == true) fields = string.Empty;
        if (!SettingsIntent.TryParse(fields, admin: rules.Admin, server: false, out var intent, out var intentError))
            return new BadRequestObjectResult(intentError);
        intent?.ReadExpected(request, expectedValues);
        var intentSnapshot = intent is null ? null : getOrSeed();
        if (intent is not null)
        {
            settings = intent.Apply(intentSnapshot!, settings);
            keepOverrides = true; // Neither reference list is part of field intent; keep it exactly as stored.
        }

        if (rules.LibraryScopeRefusal is { } refuse && !keepOverrides && settings.BurnedIn?.Any(b => b is not null && b.Scope == OverrideScope.Library) == true)
        {
            return refuse();
        }

        if (import)
        {
            var structureErrors = ImportStructure.Validate(settings);
            if (structureErrors.Count > 0)
                return new BadRequestObjectResult(new ApiProblem("The import file is not valid.", structureErrors) { Code = "invalid-import" });
        }

        SettingsValidator.PreparePerson(settings);
        if (import)
        {
            PersonDocuments.StripForImport(settings);
            if (settings.SchemaVersion < PersonSettings.CurrentSchemaVersion)
            {
                // The local archives stay server-owned; legacy fields from a personal import must never become active again.
                PersonStore.Migrate(settings);
            }
        }

        if (keepOverrides)
        {
            // This page saves neither overrides nor burned-in flags. Ignore both before validation and access checks.
            settings.Overrides = new List<ItemOverride>();
            settings.BurnedIn = new List<BurnedInFlag>();
        }

        var errors = intent is null ? SettingsValidator.ValidatePerson(settings, EngineServices.Current.Languages, includeLocks: rules.Admin)
            : intent.Validate(settings, EngineServices.Current.Languages, includeLocks: rules.Admin, intentSnapshot);
        if (errors.Count > 0)
        {
            return new BadRequestObjectResult(new ApiProblem("The settings are not valid.", errors));
        }

        // The ids already stored are not checked again, so the access check can use the copy read here; it is slow (library lookups) and stays outside the store's lock.
        var stored = intentSnapshot ?? getOrSeed();
        var hidden = PersonDocuments.InaccessibleIds(libraryManager, intent?.ReferencesToCheck(settings) ?? settings, user, stored);
        if (hidden.Count > 0)
        {
            return new BadRequestObjectResult(new ApiProblem(rules.HiddenItemsMessage, Array.Empty<ValidationError>(), hidden) { Code = "item-unavailable" });
        }

        // Merged into the document the store holds when its lock is taken, not into the copy read above: an override removed, a "remove all" or a recorded track
        // change landing in between is neither undone nor lost.
        MergeResult saved;
        try
        {
            saved = PersonDocuments.SaveMerged(store, stored, settings, takeLocks: rules.Admin, user, keepOverrides, intent, preserveAbsentLists: !import, requestBody: requestBody);
        }
        catch (SettingsConflictException conflict) when (rules.HideAdminActor && MeController.IsAdminActor(conflict.Problem.LastChangedBy))
        {
            throw new SettingsConflictException(conflict.Problem with { LastChangedBy = "admin", LastChangedByName = null });
        }
        resolver.Invalidate(user.Id);
        record(rules.ActivityText);
        // The settings are saved either way; a flags failure is reported with the 200 (header, and the body where the view carries it).
        var code = await PersonDocuments.SyncRememberFlagsAsync(rememberFlags, user, saved.Before, saved.Merged, store).ConfigureAwait(false);
        IReadOnlyList<ApiWarning>? warnings = null;
        if (code is not null)
        {
            warnings = new[] { new ApiWarning(code, PersonDocuments.WarningText(code)) };
            if (request is not null)
            {
                request.HttpContext.Response.Headers[WarningHeader] = code;
            }
        }

        return new OkObjectResult(view(saved, warnings));
    }
}
