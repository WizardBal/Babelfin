using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Storage;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// Damaged (quarantined) settings stay reported until a real repair: playback runs on temporary defaults without reseeding,
/// an admin import of a valid document repairs the account, and every other writer stays blocked.
/// </summary>
[Collection("Preservation safety globals")]
public sealed class QuarantinedSettingsPolicyTests
{
    private const string Broken = "{invalid";

    [Fact]
    public void PlaybackOnQuarantinedAccountServesDefaultsWithoutReseedingOrClearingTheReport()
    {
        using var host = new LocalStorageTestHost();
        var logger = new StorageTestLogger<PersonStore>();
        var store = new PersonStore(host.Folder, logger);
        var id = Guid.NewGuid();
        Quarantine(store, id);
        var changed = 0;
        store.Changed += (_, _) => changed++;

        var factoryCalls = 0;
        var first = store.GetOrCreate(id, () => { factoryCalls++; return new PersonSettings { Everyday = new SettingsLayer { Understood = new[] { "en" } } }; });
        var second = store.GetOrCreate(id, () => new PersonSettings());

        Assert.Equal(id, first.UserId);
        Assert.Equal(new[] { "en" }, first.Everyday.Understood);
        Assert.Same(first, second);
        Assert.Equal(1, factoryCalls);
        Assert.Equal(0, changed);
        Assert.False(File.Exists(store.FilePath(id)));
        Assert.False(File.Exists(store.FilePath(id) + ".quarantine-ack"));
        Assert.Null(store.TryGet(id));
        Assert.Equal(Broken, File.ReadAllText(Archive(store, id), Encoding.UTF8));
        Assert.Equal(PersonStoreConflict.DamagedSettings, store.DescribeConflict(id, writing: false)?.Code);
        Assert.Equal(PersonStoreConflict.DamagedSettings, store.DescribeConflict(id, writing: true)?.Code);
        Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("temporary defaults", StringComparison.Ordinal));

        // A restart keeps the report, and playback in the new process still writes nothing.
        var restarted = new PersonStore(host.Folder, NullLogger<PersonStore>.Instance);
        Assert.Equal(PersonStoreConflict.DamagedSettings, restarted.DescribeConflict(id, writing: true)?.Code);
        Assert.Equal(id, restarted.GetOrCreate(id, () => new PersonSettings()).UserId);
        Assert.False(File.Exists(store.FilePath(id)));
        Assert.NotNull(new PersonStore(host.Folder, NullLogger<PersonStore>.Instance).Conflict(id, writing: true));
        Assert.Contains(id, new PersonStore(host.Folder, NullLogger<PersonStore>.Instance).KnownUserIds());
    }

    [Fact]
    public void FirstReadThroughPlaybackQuarantinesAndStillWritesNoSeed()
    {
        using var host = new LocalStorageTestHost();
        var store = host.Store;
        var id = Guid.NewGuid();
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath(id))!);
        File.WriteAllText(store.FilePath(id), Broken, new UTF8Encoding(false));

        Assert.Equal(id, store.GetOrCreate(id, () => new PersonSettings()).UserId);

        Assert.False(File.Exists(store.FilePath(id)));
        Assert.Equal(Broken, File.ReadAllText(Archive(store, id), Encoding.UTF8));
        Assert.Equal(PersonStoreConflict.DamagedSettings, host.Store.DescribeConflict(id, writing: true)?.Code);
    }

    [Fact]
    public void HealthyNewAccountIsStillSeededSavedAndAnnounced()
    {
        using var host = new LocalStorageTestHost();
        var store = host.Store;
        var id = Guid.NewGuid();
        var changed = new List<Guid?>();
        store.Changed += (_, e) => changed.Add(e.UserId);

        var created = store.GetOrCreate(id, () => new PersonSettings { Everyday = new SettingsLayer { Reads = new[] { "fr" } } });

        Assert.Equal(id, created.UserId);
        Assert.True(File.Exists(store.FilePath(id)));
        Assert.Equal(new Guid?[] { id }, changed);
        Assert.Same(created, store.TryGet(id));
        Assert.Equal(new[] { "fr" }, host.Store.TryGet(id)!.Everyday.Reads);
        Assert.Null(store.DescribeConflict(id, writing: true));
    }

    [Fact]
    public void RestoredValidFileStillRepairsAndPlaybackThenUsesIt()
    {
        using var host = new LocalStorageTestHost();
        var store = host.Store;
        var id = Guid.NewGuid();
        Quarantine(store, id);
        store.GetOrCreate(id, () => new PersonSettings());
        File.WriteAllText(store.FilePath(id), JsonSerializer.Serialize(new PersonSettings { UserId = id, Everyday = new SettingsLayer { Reads = new[] { "fr" } } }, BabelfinJson.Options), new UTF8Encoding(false));

        Assert.Null(store.Conflict(id, writing: true));
        Assert.Equal(new[] { "fr" }, store.GetOrCreate(id, () => new PersonSettings()).Everyday.Reads);
        Assert.True(File.Exists(store.FilePath(id) + ".quarantine-ack"));
        Assert.Equal(Broken, File.ReadAllText(Archive(store, id), Encoding.UTF8));
    }

    [Fact]
    public async Task AdminImportRepairsQuarantineWhileOtherWritersStayBlocked()
    {
        using var host = new LocalStorageTestHost();
        host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion });
        var store = host.Store;
        var bad = ApiSafetyHost.Person("Damaged", Guid.NewGuid());
        Quarantine(store, bad.Id);
        store.GetOrCreate(bad.Id, () => new PersonSettings()); // playback before the repair changes nothing

        var me = ApiSafetyHost.Me(store, bad);
        var users = CallProxy.Create<IUserManager>((method, args) => method.Name switch
        {
            "GetUsers" => new[] { bad },
            "GetUserById" => (Guid)args[0]! == bad.Id ? bad : null,
            _ => null,
        }).Proxy;
        var admin = new AdminController(ApiSafetyHost.Library(), users, store, new FakeLibraryFacts(), CallProxy.Create<IProfileResolver>().Proxy);
        var blocked = new (ControllerBase Controller, Func<Task<IActionResult?>> Action)[]
        {
            (me, async () => (await me.PutSettings(new PersonSettings { Everyday = new SettingsLayer { Reads = new[] { "de" } } }, true, "everyday.reads")).Result),
            (admin, async () => (await admin.PutUserSettings(bad.Id, new PersonSettings { Everyday = new SettingsLayer { Reads = new[] { "de" } } }, true, "everyday.reads")).Result),
            (admin, async () => (await admin.ResetAll()).Result),
        };
        foreach (var (controller, action) in blocked)
        {
            var response = Assert.IsAssignableFrom<ObjectResult>(await StorageApiSafetyTests.InvokeApi(controller, action));
            Assert.Equal(409, response.StatusCode);
            Assert.Equal("damaged-settings", Assert.IsType<ApiProblem>(response.Value).Code);
            Assert.False(File.Exists(store.FilePath(bad.Id)));
        }

        var document = new ExportDocument
        {
            Users = new List<PersonSettings> { new() { UserId = bad.Id, UserName = bad.Username, Everyday = new SettingsLayer { Reads = new[] { "fr" } } } },
        };
        var preview = Assert.IsType<ImportPreview>(Assert.IsType<OkObjectResult>((await admin.Import(document)).Result).Value);
        Assert.False(preview.StorageBlocked);
        Assert.Equal(ImportUserPreview.Create, Assert.Single(preview.Users).Action);
        Assert.Contains(preview.Warnings, warning => warning.Contains("recovery archive", StringComparison.Ordinal));
        Assert.False(File.Exists(store.FilePath(bad.Id)));

        var applied = Assert.IsType<ImportPreview>(Assert.IsType<OkObjectResult>((await admin.Import(document, false)).Result).Value);
        Assert.True(applied.Applied);
        Assert.True(File.Exists(store.FilePath(bad.Id)));
        Assert.Equal(Broken, File.ReadAllText(Archive(store, bad.Id), Encoding.UTF8));
        Assert.True(File.Exists(store.FilePath(bad.Id) + ".quarantine-ack"));
        Assert.Null(store.Conflict(bad.Id, writing: true));
        Assert.Equal(new[] { "fr" }, store.GetOrCreate(bad.Id, () => new PersonSettings()).Everyday.Reads);
        var restarted = new PersonStore(host.Folder, NullLogger<PersonStore>.Instance);
        Assert.Null(restarted.Conflict(bad.Id, writing: true));
        Assert.Equal(new[] { "fr" }, restarted.TryGet(bad.Id)!.Everyday.Reads);
    }

    [Fact]
    public void StoreConflictsCarryTheCodesClientsReceive()
    {
        using var host = new LocalStorageTestHost();
        var store = host.Store;
        var damaged = Guid.NewGuid();
        Quarantine(store, damaged);
        var future = Guid.NewGuid();
        File.WriteAllText(store.FilePath(future), "{\"schemaVersion\":999,\"everyday\":\"future-layout\"}", new UTF8Encoding(false));
        var archived = Guid.NewGuid();
        store.GetOrCreate(archived, () => new PersonSettings());
        store.Delete(archived);

        foreach (var (id, code) in new[] { (damaged, "damaged-settings"), (future, "newer-format"), (archived, "account-archived") })
        {
            var conflict = store.DescribeConflict(id, writing: true);
            Assert.Equal(code, conflict?.Code);
            Assert.Equal(store.Conflict(id, writing: true), conflict?.Message);
            var thrown = Assert.ThrowsAny<IOException>(() => PersonStorageAccess.Require(store, id, writing: true));
            Assert.Equal(conflict?.Message, thrown.Message);
            Assert.Equal(code, ((PersonStorageConflictException)thrown).Code);
            // Only damaged settings that were set aside can be repaired by an import.
            Assert.Equal(code == "damaged-settings", conflict!.Value.RepairableByImport);
            if (code != "damaged-settings") Assert.ThrowsAny<IOException>(() => PersonStorageAccess.Require(store, id, writing: true, repairing: true));
        }

        PersonStorageAccess.Require(store, damaged, writing: true, repairing: true);
        Assert.Null(store.DescribeConflict(Guid.NewGuid(), writing: true));
    }

    private static void Quarantine(PersonStore store, Guid id)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath(id))!);
        File.WriteAllText(store.FilePath(id), Broken, new UTF8Encoding(false));
        Assert.Null(store.TryGet(id));
        Assert.False(File.Exists(store.FilePath(id)));
    }

    private static string Archive(PersonStore store, Guid id)
        => Assert.Single(Directory.GetFiles(Path.GetDirectoryName(store.FilePath(id))!, id.ToString("N") + ".json.corrupt-*"));
}
