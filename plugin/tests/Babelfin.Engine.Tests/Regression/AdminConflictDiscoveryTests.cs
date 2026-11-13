using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Engine.Languages;
using Jellyfin.Plugin.Babelfin.Settings;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// Import and Reset All refuse to overwrite server settings an admin changed meanwhile, but the apps playback discovers and stamps as seen are not admin
/// changes; and when an import's server-settings save is refused, the real reason and code reach the caller.
/// </summary>
[Collection("Preservation safety globals")]
public sealed class AdminConflictDiscoveryTests
{
    private static readonly DateTime Seen = new(2026, 11, 12, 20, 45, 10, DateTimeKind.Utc);
    private static readonly IReadOnlyList<ImportTargetUser> Users = new[] { new ImportTargetUser(Ids.Person, "Alice") };

    private static PluginConfiguration Current() => new() { ConfigVersion = PluginConfiguration.CurrentVersion };

    [Fact]
    public void TheComparisonIgnoresSeenStampsAndDiscoveredApps_ButNotAdminChanges()
    {
        var before = Current();
        var observed = AdminController.ComparableAdmin(before);

        var stamped = ImportPlanner.CloneAdmin(before);
        Assert.True(stamped.NoteAppSeen("Jellyfin Web", Seen));
        Assert.True(stamped.NoteAppSeen("Brand New App", Seen));
        Assert.Equal(observed, AdminController.ComparableAdmin(stamped));

        var changedMode = ImportPlanner.CloneAdmin(before);
        changedMode.FindAppMode("Jellyfin Web")!.Mode = AppModeKind.Trust;
        Assert.NotEqual(observed, AdminController.ComparableAdmin(changedMode));

        var addedRow = ImportPlanner.CloneAdmin(before);
        addedRow.AppModes.Add(new AppMode { Client = "Admin Row", Mode = AppModeKind.ReplaceUnlessManual });
        Assert.NotEqual(observed, AdminController.ComparableAdmin(addedRow));

        var changedSwitch = ImportPlanner.CloneAdmin(before);
        changedSwitch.DryRun = true;
        Assert.NotEqual(observed, AdminController.ComparableAdmin(changedSwitch));
    }

    [Fact]
    public void AnImportWhoseServerSettingsSaveMeetsAConflict_ReportsThatConflict_AndStillImportsPeople()
    {
        var incoming = Current();
        incoming.PerLibraryDefaults = true;
        var store = new ApiSafetyStore();
        const string Message = "Server settings changed during the import. Reload the preview and retry.";

        var result = ImportPlanner.Run(new ExportDocument { Admin = incoming, Users = new List<PersonSettings> { new() { UserId = Ids.Person } } }, Current(), Users, store,
            LanguageTable.Default, _ => throw new PersonStorageConflictException(Message), false);

        Assert.True(result.Applied);
        Assert.Contains(Message, result.Warnings);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("Check storage availability", StringComparison.Ordinal));
        Assert.Equal(Message, result.Admin.Reason);
        Assert.Equal("settings-changed", result.Admin.Code);
        Assert.NotNull(store.TryGet(Ids.Person));
    }

    [Fact]
    public void AnImportWhoseServerSettingsCanNotBeWritten_KeepsTheStorageAdvice()
    {
        var incoming = Current();
        incoming.PerLibraryDefaults = true;

        var result = ImportPlanner.Run(new ExportDocument { Admin = incoming }, Current(), Users, new ApiSafetyStore(),
            LanguageTable.Default, _ => throw new IOException("Test failure"), false);

        Assert.Contains(result.Warnings, w => w.Contains("admin settings could not be saved", StringComparison.Ordinal));
        Assert.Equal("storage-unavailable", result.Admin.Code);
    }

    [Fact]
    public void ASuccessfulImportCarriesNoAdminProblem()
    {
        var incoming = Current();
        incoming.PerLibraryDefaults = true;

        var result = ImportPlanner.Run(new ExportDocument { Admin = incoming }, Current(), Users, new ApiSafetyStore(), LanguageTable.Default, _ => { }, false);

        Assert.True(result.Applied);
        Assert.Null(result.Admin.Reason);
        Assert.Null(result.Admin.Code);
    }

    [Fact]
    public async Task ResetAllStillResetsServerSettingsWhenPlaybackOnlyStampedApps()
    {
        using var host = new LocalStorageTestHost();
        var plugin = host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion, DryRun = true });
        var inner = host.Store; var user = ApiSafetyHost.Person();
        inner.GetOrCreate(user.Id, () => new PersonSettings());
        var store = new ConcurrentUpdateHookStore(inner)
        {
            BeforeUpdate = () =>
            {
                // What the playback filter does in place, under its own lock, while the people are being reset.
                plugin.Configuration.NoteAppSeen("Android TV", Seen);
                plugin.Configuration.NoteAppSeen("Brand New App", Seen);
            },
        };

        var response = await ApiSafetyHost.Admin(store, null, user).ResetAll(true);

        var report = Assert.IsType<ResetAllReport>(Assert.IsAssignableFrom<ObjectResult>(response.Result).Value);
        Assert.True(report.AdminReset);
        Assert.Null(report.AdminResetReason);
        Assert.DoesNotContain("Babelfin server settings", report.FailedNames);
        Assert.False(plugin.Configuration.DryRun);
        Assert.Equal(1, report.People);
    }

    [Fact]
    public async Task ResetAllStillKeepsServerSettingsAnAdminChangedAfterTheBackup()
    {
        using var host = new LocalStorageTestHost();
        var plugin = host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion });
        var inner = host.Store; var user = ApiSafetyHost.Person();
        inner.GetOrCreate(user.Id, () => new PersonSettings());
        var store = new ConcurrentUpdateHookStore(inner)
        {
            BeforeUpdate = () =>
            {
                var changed = ImportPlanner.CloneAdmin(plugin.Configuration);
                changed.FindAppMode("Swiftfin")!.Mode = AppModeKind.ReplaceUnlessManual;
                plugin.UpdateConfiguration(changed);
            },
        };

        var response = await ApiSafetyHost.Admin(store, null, user).ResetAll(true);

        var report = Assert.IsType<ResetAllReport>(Assert.IsAssignableFrom<ObjectResult>(response.Result).Value);
        Assert.False(report.AdminReset);
        Assert.NotNull(report.AdminResetReason);
        Assert.Equal(AppModeKind.ReplaceUnlessManual, plugin.Configuration.FindAppMode("Swiftfin")!.Mode);
    }
}
