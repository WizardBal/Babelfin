using System;
using System.Reflection;
using System.Text.Json;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>The missing-item report: honest route names beside the old "prune" routes, and the scheduled task's stable identity.</summary>
[Collection("Preservation safety globals")]
public sealed class MissingItemReportRouteTests
{
    [Fact]
    public void TheScheduledTaskKeepsItsTypeNameAndKey()
    {
        // Jellyfin derives the scheduled task's id from the type's full name (an MD5 of it): the admin's saved triggers (including
        // "no triggers" to turn it off), its last result and /ScheduledTasks/{id} all hang off that id, and the log category comes from
        // the type too. Renaming the type or moving its namespace would silently reset all of that, so the old name stays although the
        // task removes nothing. Key is how API consumers find the task by meaning, so it stays as well.
        Assert.Equal("Jellyfin.Plugin.Babelfin.Library.OverridePruneTask", typeof(OverridePruneTask).FullName);
        var task = new OverridePruneTask(null!, null!, null!, null!);
        Assert.Equal("BabelfinPruneDeletedOverrides", task.Key);
    }

    [Fact]
    public void TheNewRoutesAreReadOnlyGetsAndTheOldRoutesStay()
    {
        Assert.Equal("Overrides/Missing", Method<MeController>(nameof(MeController.ReportMissingOverrides)).GetCustomAttribute<HttpGetAttribute>()!.Template);
        Assert.Equal("Overrides/Prune", Method<MeController>(nameof(MeController.PruneOverrides)).GetCustomAttribute<HttpPostAttribute>()!.Template);
        Assert.Equal("Users/{userId}/Overrides/Missing", Method<AdminController>(nameof(AdminController.ReportMissingUserOverrides)).GetCustomAttribute<HttpGetAttribute>()!.Template);
        Assert.Equal("Users/{userId}/Overrides/Prune", Method<AdminController>(nameof(AdminController.PruneUserOverrides)).GetCustomAttribute<HttpPostAttribute>()!.Template);
    }

    [Fact]
    public void ThePersonsNewAndOldRoutesReturnTheSameReport()
    {
        using var host = new LocalStorageTestHost(); var store = host.Store; var user = ApiSafetyHost.Person();
        var missing = Guid.NewGuid(); var present = Guid.NewGuid();
        store.GetOrCreate(user.Id, () => new PersonSettings
        {
            Overrides = new() { new() { ItemId = missing.ToString("N") }, new() { ItemId = present.ToString("N") } },
            BurnedIn = new() { new() { ItemId = missing.ToString("N"), Languages = new() { "fr" } } },
        });
        var library = DeletedItemReportTests.ReadyLibrary(present, _ => new BaseItem[] { new Movie { Id = present } });
        var me = new MeController(library, ApiSafetyHost.Users(user), CallProxy.Create<ICollectionManager>().Proxy, store, CallProxy.Create<IProfileResolver>().Proxy, new FakeLibraryFacts(), new FakeContextBuilder())
            { ControllerContext = ApiSafetyHost.Me(store, user).ControllerContext };

        var current = Body(me.ReportMissingOverrides());
        var legacy = Body(me.PruneOverrides());

        Assert.Equal(legacy, current);
        using var json = JsonDocument.Parse(current);
        Assert.Equal(1, json.RootElement.GetProperty("missingOverrides").GetInt32());
        Assert.Equal(missing, json.RootElement.GetProperty("missingItemIds")[0].GetGuid());
        Assert.Equal(0, json.RootElement.GetProperty("removedOverrides").GetInt32());
        Assert.True(json.RootElement.GetProperty("reportOnly").GetBoolean());
    }

    [Fact]
    public void TheAdminsNewAndOldRoutesReturnTheSameReport()
    {
        using var host = new LocalStorageTestHost(); var store = host.Store; var user = ApiSafetyHost.Person();
        var missing = Guid.NewGuid(); var present = Guid.NewGuid();
        store.GetOrCreate(user.Id, () => new PersonSettings { Overrides = new() { new() { ItemId = missing.ToString("N") } } });
        var library = DeletedItemReportTests.ReadyLibrary(present, _ => Array.Empty<BaseItem>());
        var admin = new AdminController(library, ApiSafetyHost.Users(user), store, new FakeLibraryFacts(), CallProxy.Create<IProfileResolver>().Proxy)
            { ControllerContext = ApiSafetyHost.Me(store, user).ControllerContext };

        var current = Body(admin.ReportMissingUserOverrides(user.Id));
        var legacy = Body(admin.PruneUserOverrides(user.Id));

        Assert.Equal(legacy, current);
        using var json = JsonDocument.Parse(current);
        Assert.Equal(missing, json.RootElement.GetProperty("missingItemIds")[0].GetGuid());
        Assert.IsType<NotFoundResult>(admin.ReportMissingUserOverrides(Guid.NewGuid()));
        Assert.IsType<NotFoundResult>(admin.PruneUserOverrides(Guid.NewGuid()));
    }

    private static MethodInfo Method<T>(string name) => typeof(T).GetMethod(name, BindingFlags.Public | BindingFlags.Instance)!;

    private static string Body(ActionResult result)
        => JsonSerializer.Serialize(Assert.IsType<PruneOverridesReport>(Assert.IsType<OkObjectResult>(result).Value), BabelfinJson.Options);
}
