using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Compat;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Storage;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// The remember-flags record of a person whose settings were damaged and set aside survives the repair (an admin import) and the uninstall:
/// it comes from this account's own backup or from the recovery archive, never from another account.
/// </summary>
[Collection("Preservation safety globals")]
public sealed class RememberFlagsRepairTests
{
    private static readonly DateTime Recorded = new(2026, 10, 19, 20, 0, 0, DateTimeKind.Utc);

    /// <summary>A settings file whose record is intact but whose rest is damaged (cut off mid-document).</summary>
    private static string DamagedWithRecord(Guid id, bool audio, bool subtitles)
        => "{\n  \"schemaVersion\": 4,\n  \"userId\": \"" + id.ToString("N") + "\",\n  // hand edit\n  \"jellyfinChanges\": { \"rememberAudioSelections\": " + (audio ? "true" : "false")
           + ", \"rememberSubtitleSelections\": " + (subtitles ? "true" : "false") + ", \"changedAt\": \"2026-10-19T20:00:00Z\", },\n  \"everyday\": { \"understood\": [\"ja\"";

    private static void Quarantine(PersonStore store, Guid id, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath(id))!);
        File.WriteAllText(store.FilePath(id), content, new UTF8Encoding(false));
        Assert.Null(store.TryGet(id));
        Assert.False(File.Exists(store.FilePath(id)));
        Assert.True(store.DescribeConflict(id, writing: true)?.RepairableByImport);
    }

    private static AdminController Admin(PersonStore store, User user)
    {
        var users = CallProxy.Create<IUserManager>((method, args) => method.Name switch
        {
            "GetUsers" => new[] { user },
            "GetUserById" => (Guid)args[0]! == user.Id ? user : null,
            _ => null,
        }).Proxy;
        return new AdminController(ApiSafetyHost.Library(), users, store, new FakeLibraryFacts(), CallProxy.Create<IProfileResolver>().Proxy);
    }

    private static async Task Import(AdminController admin, PersonSettings entry)
    {
        var document = new ExportDocument { Users = new List<PersonSettings> { entry } };
        var applied = Assert.IsType<ImportPreview>(Assert.IsType<OkObjectResult>((await admin.Import(document, false)).Result).Value);
        Assert.True(applied.Applied, string.Join("; ", applied.Warnings));
    }

    [Fact]
    public async Task RepairFromThisAccountsOwnBackupKeepsTheBackupsRecord()
    {
        using var host = new LocalStorageTestHost();
        host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion });
        var store = host.Store;
        var person = ApiSafetyHost.Person("Damaged", Guid.NewGuid());
        Quarantine(store, person.Id, "{invalid");

        await Import(Admin(store, person), new PersonSettings
        {
            UserId = person.Id, UserName = person.Username,
            JellyfinChanges = new JellyfinChanges { RememberAudioSelections = true, RememberSubtitleSelections = false, ChangedAt = Recorded },
        });

        var record = store.TryGet(person.Id)!.JellyfinChanges!;
        Assert.True(record.RememberAudioSelections);
        Assert.False(record.RememberSubtitleSelections);
        Assert.Equal(Recorded, record.ChangedAt);
    }

    [Fact]
    public async Task RepairFromAnotherAccountsBackupUsesTheRecordSalvagedFromTheArchive()
    {
        using var host = new LocalStorageTestHost();
        host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion });
        var store = host.Store;
        var person = ApiSafetyHost.Person("Damaged", Guid.NewGuid());
        Quarantine(store, person.Id, DamagedWithRecord(person.Id, audio: true, subtitles: true));

        // Matched by name: the entry's own record belongs to another account and must not travel.
        await Import(Admin(store, person), new PersonSettings
        {
            UserId = Guid.NewGuid(), UserName = person.Username,
            JellyfinChanges = new JellyfinChanges { RememberAudioSelections = false, RememberSubtitleSelections = false, ChangedAt = DateTime.UtcNow },
        });

        var record = store.TryGet(person.Id)!.JellyfinChanges!;
        Assert.True(record.RememberAudioSelections);
        Assert.True(record.RememberSubtitleSelections);
        Assert.Equal(Recorded, record.ChangedAt);
    }

    [Fact]
    public async Task RepairWithNoRecordAnywhereRecordsNothing()
    {
        using var host = new LocalStorageTestHost();
        host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion });
        var store = host.Store;
        var person = ApiSafetyHost.Person("Damaged", Guid.NewGuid());
        person.RememberAudioSelections = false;
        Quarantine(store, person.Id, "{invalid");

        await Import(Admin(store, person), new PersonSettings
        {
            UserId = Guid.NewGuid(), UserName = person.Username,
            JellyfinChanges = new JellyfinChanges { RememberAudioSelections = true, RememberSubtitleSelections = true, ChangedAt = Recorded },
        });

        Assert.Null(store.TryGet(person.Id)!.JellyfinChanges);
        Assert.False(person.RememberAudioSelections);
    }

    [Fact]
    public async Task RestoreAllReachesAQuarantinedAccountThroughItsSalvagedRecord()
    {
        using var host = new LocalStorageTestHost();
        host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion });
        var store = host.Store;
        var user = new User("Damaged", "Default", "Default") { Id = Guid.NewGuid(), RememberAudioSelections = false, RememberSubtitleSelections = false, AudioLanguagePreference = "jpn" };
        Quarantine(store, user.Id, DamagedWithRecord(user.Id, audio: true, subtitles: false));
        var archive = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(store.FilePath(user.Id))!, user.Id.ToString("N") + ".json.corrupt-*"));
        var archived = File.ReadAllBytes(archive);
        var posted = new List<UserConfiguration>();
        var users = CallProxy.Create<IUserManager>((method, args) =>
        {
            if (method.Name == nameof(IUserManager.GetUserById)) return (Guid)args[0]! == user.Id ? JellyfinUserModel.Copy(user) : null;
            if (method.Name == nameof(IUserManager.GetUserDto)) return JellyfinUserModel.Dto((User)args[0]!);
            if (method.Name == nameof(IUserManager.UpdateConfigurationAsync))
            {
                posted.Add((UserConfiguration)args[1]!);
                JellyfinUserModel.Apply(user, (UserConfiguration)args[1]!);
                return Task.CompletedTask;
            }

            return null;
        }).Proxy;
        var flags = new RememberFlags(users, store, new ListActivityLog(), NullLogger<RememberFlags>.Instance);

        await flags.RestoreAllAsync(CancellationToken.None);

        Assert.True(user.RememberAudioSelections);
        Assert.False(user.RememberSubtitleSelections);
        Assert.Equal("jpn", user.AudioLanguagePreference);
        Assert.Single(posted);
        // The archive is evidence and stays as it was; the account stays reported as damaged.
        Assert.Equal(archived, File.ReadAllBytes(archive));
        Assert.Null(store.TryGet(user.Id));
    }

    [Theory]
    [InlineData("{\"jellyfinChanges\":{\"rememberAudioSelections\":true,\"rememberSubtitleSelections\":null,\"changedAt\":\"2026-10-19T20:00:00Z\"},\"everyday\":[", true, null)]
    [InlineData("{\"overrides\":[{\"jellyfinChanges\":{\"rememberAudioSelections\":false}}],\"JellyfinChanges\":{\"RememberAudioSelections\":false,\"RememberSubtitleSelections\":true}}", false, true)]
    public void SalvageReadsOnlyTheTopLevelRecord(string content, bool? audio, bool? subtitles)
    {
        var record = PersonStore.SalvageRecord(new MemoryStream(Encoding.UTF8.GetBytes(content)))!;
        Assert.Equal(audio, record.RememberAudioSelections);
        Assert.Equal(subtitles, record.RememberSubtitleSelections);
    }

    [Theory]
    [InlineData("{invalid")]
    [InlineData("{\"everyday\":{\"understood\":[\"ja\"")]
    [InlineData("{\"jellyfinChanges\":{\"rememberAudioSelections\":tr")]
    [InlineData("{\"jellyfinChanges\":null}")]
    [InlineData("[{\"jellyfinChanges\":{\"rememberAudioSelections\":true}}]")]
    [InlineData("")]
    public void SalvageFindsNothingInDamageBeforeTheRecordOrWithoutOne(string content)
    {
        Assert.Null(PersonStore.SalvageRecord(new MemoryStream(Encoding.UTF8.GetBytes(content))));
    }

    [Fact]
    public void SalvageReadsARecordAfterALargeDocumentPart()
    {
        var filler = "{\"overrides\":[" + string.Join(",", Enumerable.Range(0, 5000).Select(i => "{\"itemId\":\"" + Guid.NewGuid().ToString("N") + "\"}")) + "],";
        var content = filler + "\"jellyfinChanges\":{\"rememberAudioSelections\":true,\"rememberSubtitleSelections\":true},\"everyday\":{";
        var record = PersonStore.SalvageRecord(new MemoryStream(Encoding.UTF8.GetBytes(content)))!;
        Assert.True(record.RememberAudioSelections);
    }

    [Fact]
    public void SalvageNeverThrowsAndUsesTheNewestArchive()
    {
        using var host = new LocalStorageTestHost();
        var store = host.Store;
        Assert.Null(store.TrySalvageRecord(Guid.NewGuid()));
        var id = Guid.NewGuid();
        var folder = Path.GetDirectoryName(store.FilePath(id))!;
        Directory.CreateDirectory(folder);
        File.WriteAllText(store.FilePath(id) + ".corrupt-100", DamagedWithRecord(id, audio: true, subtitles: true), new UTF8Encoding(false));
        File.WriteAllText(store.FilePath(id) + ".corrupt-200", DamagedWithRecord(id, audio: false, subtitles: true), new UTF8Encoding(false));
        Assert.False(store.TrySalvageRecord(id)!.RememberAudioSelections);
    }
}
