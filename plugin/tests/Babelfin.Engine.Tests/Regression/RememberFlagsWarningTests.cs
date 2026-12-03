using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Engine.Languages;
using Jellyfin.Plugin.Babelfin.Resolution;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// A save whose Jellyfin remember flags could not be changed still succeeds, and says so: a <c>Warnings</c> list in the person's own answers and an
/// <c>X-Babelfin-Warning</c> header on the person's and the admin's saves. Both are absent when the flags were updated.
/// </summary>
[Collection("Babelfin process globals")]
public sealed class RememberFlagsWarningTests
{
    private static MeController Me(ApiSafetyStore store, User user, ApiSafetyFlags flags)
    {
        var library = CallProxy.Create<ILibraryManager>((method, _) => method.Name == "GetVirtualFolders" ? new List<VirtualFolderInfo>() : null).Proxy;
        var resolver = CallProxy.Create<IProfileResolver>((method, args) => method.Name == "Resolve" ? ProfileResolver.Resolve(store.TryGet(user.Id)!, new PluginConfiguration(), (ItemContext)args[1]!, LanguageTable.Default) : null).Proxy;
        return new MeController(library, ApiSafetyHost.Users(user), CallProxy.Create<ICollectionManager>().Proxy, store, resolver, new FakeLibraryFacts(), new FakeContextBuilder(), rememberFlags: flags)
        { ControllerContext = ApiSafetyHost.Me(store, user).ControllerContext };
    }

    private static (ApiSafetyStore Store, User User) SwitchedOff()
    {
        var store = new ApiSafetyStore();
        var user = ApiSafetyHost.Person();
        store.Inner.Save(new PersonSettings { UserId = user.Id, UserName = user.Username, HandleNextEpisode = false });
        return (store, user);
    }

    private static PersonSettings TurnOn(ApiSafetyStore store, Guid id)
    {
        var body = store.TryGet(id)!.Clone();
        body.HandleNextEpisode = true;
        return body;
    }

    private static string? Header(ControllerBase controller)
        => controller.ControllerContext.HttpContext.Response.Headers.TryGetValue(PersonSettingsSave.WarningHeader, out var value) ? value.ToString() : null;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APersonsSaveReportsFlagsThatCouldNotBeChangedWithA200(bool fail)
    {
        using var host = new LocalStorageTestHost();
        host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion });
        var (store, user) = SwitchedOff();
        var flags = new ApiSafetyFlags { ReportFailure = fail, Store = store };
        var me = Me(store, user, flags);

        var response = await me.PutSettings(TurnOn(store, user.Id), true);

        var body = Assert.IsType<MeSettingsResponse>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.True(store.TryGet(user.Id)!.HandleNextEpisode);
        Assert.Equal(new[] { user.Id }, flags.Applied);
        var json = JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (fail)
        {
            var warning = Assert.Single(body.Warnings!);
            Assert.Equal("remember-flags-not-changed", warning.Code);
            Assert.False(string.IsNullOrWhiteSpace(warning.Message));
            Assert.Equal("remember-flags-not-changed", Header(me));
            Assert.Contains("\"code\":\"remember-flags-not-changed\"", json, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(body.Warnings);
            Assert.Null(Header(me));
            Assert.DoesNotContain("warnings", json, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task APersonsImportReportsFlagsThatCouldNotBeChanged()
    {
        using var host = new LocalStorageTestHost();
        host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion });
        var (store, user) = SwitchedOff();
        var me = Me(store, user, new ApiSafetyFlags { ReportFailure = true });

        var response = await me.Import(new PersonSettings { UserId = user.Id, HandleNextEpisode = true });

        var body = Assert.IsType<MeSettingsResponse>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.Equal("remember-flags-not-changed", Assert.Single(body.Warnings!).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAdminsSaveReportsFlagsThatCouldNotBeRestoredInAHeader(bool fail)
    {
        using var host = new LocalStorageTestHost();
        host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion });
        var store = new ApiSafetyStore();
        var user = ApiSafetyHost.Person();
        store.Inner.Save(new PersonSettings { UserId = user.Id, HandleNextEpisode = true, JellyfinChanges = new JellyfinChanges { RememberAudioSelections = true } });
        var flags = new ApiSafetyFlags { ReportFailure = fail, Store = store };
        var admin = ApiSafetyHost.Admin(store, flags, user);
        admin.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        var body = store.TryGet(user.Id)!.Clone();
        body.HandleNextEpisode = false;

        var response = await admin.PutUserSettings(user.Id, body, true);

        Assert.IsType<PersonSettings>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.False(store.TryGet(user.Id)!.HandleNextEpisode);
        Assert.Equal(new[] { user.Id }, flags.Restored);
        Assert.Equal(fail ? "remember-flags-not-restored" : null, Header(admin));
    }

    [Fact]
    public async Task SyncReportsWhichWayTheFlagsFailed()
    {
        var user = ApiSafetyHost.Person();
        var off = new PersonSettings { UserId = user.Id, HandleNextEpisode = false };
        var on = new PersonSettings { UserId = user.Id, HandleNextEpisode = true };
        var recordedOn = new PersonSettings { UserId = user.Id, HandleNextEpisode = true, JellyfinChanges = new JellyfinChanges() };

        Assert.Null(await PersonDocuments.SyncRememberFlagsAsync(new ApiSafetyFlags(), user, off, on));
        Assert.Equal("remember-flags-not-changed", await PersonDocuments.SyncRememberFlagsAsync(new ApiSafetyFlags { ReportFailure = true }, user, off, on));
        Assert.Equal("remember-flags-not-restored", await PersonDocuments.SyncRememberFlagsAsync(new ApiSafetyFlags { ReportFailure = true }, user, recordedOn, off));
        Assert.Equal("remember-flags-not-restored", await PersonDocuments.SyncRememberFlagsAsync(new ApiSafetyFlags { FailRestore = true }, user, recordedOn, off));
        Assert.Null(await PersonDocuments.SyncRememberFlagsAsync(null, user, off, on));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task ASaveWithTheSwitchOnAppliesAgainWhileJellyfinsFlagsAreStillOn(bool stillOn, int applies)
    {
        // A failed apply leaves the record and the flags on; the next save retries instead of waiting for a restart.
        var user = ApiSafetyHost.Person();
        user.RememberAudioSelections = stillOn;
        user.RememberSubtitleSelections = false;
        var recordedOn = new PersonSettings { UserId = user.Id, HandleNextEpisode = true, JellyfinChanges = new JellyfinChanges() };
        var flags = new ApiSafetyFlags();

        Assert.Null(await PersonDocuments.SyncRememberFlagsAsync(flags, user, recordedOn, recordedOn.Clone()));

        Assert.Equal(applies, flags.Applied.Count);
    }

    [Fact]
    public async Task ResetAllReportsAnApplyThatFailed()
    {
        var (store, user) = SwitchedOff();
        var admin = ApiSafetyHost.Admin(store, new ApiSafetyFlags { ReportFailure = true }, user);

        var report = await admin.ResetPeopleAsync("backup.json");

        Assert.Equal(new[] { user.Username }, report.FailedNames);
        Assert.True(store.TryGet(user.Id)!.HandleNextEpisode);
    }
}
