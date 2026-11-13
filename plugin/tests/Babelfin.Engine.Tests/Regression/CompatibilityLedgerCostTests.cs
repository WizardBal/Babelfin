using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin.Compat;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>Undo and prune save the compatibility ledger once per run, look entries up in O(1) and look each person up once.</summary>
[Collection("Preservation safety globals")]
public sealed class CompatibilityLedgerCostTests : IDisposable
{
    private readonly LocalStorageTestHost _host = new();
    private readonly List<User> _users = new();
    private readonly Dictionary<Guid, BaseItem> _items = new();
    private readonly Dictionary<Guid, UserItemData> _data = new();
    private int _saves;
    private int _userLookups;
    private Action? _onSave;

    public CompatibilityLedgerCostTests()
    {
        _host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion, CompatibilityMode = true });
        _users.Add(new User("Ledger cost", "Default", "Default") { Id = Guid.NewGuid() });
    }

    private string LedgerPath => Path.Combine(_host.Folder, CompatibilityWriter.FileName);

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task AnUndoOfAHundredEntriesSavesTheLedgerOnce()
    {
        SaveLedger(Enumerable.Range(0, 100).Select(_ => Entry(_users[0], AddItem(2, 4))));
        var writer = Writer();

        await writer.UndoAllAsync(CancellationToken.None);

        Assert.Equal(1, writer.LedgerSaves);
        Assert.Equal(100, _saves);
        Assert.Equal(0, writer.LedgerCount);
        Assert.Empty(ReadLedger().Entries);
        Assert.All(_data.Values, d => Assert.Equal((1, 3), (d.AudioStreamIndex, d.SubtitleStreamIndex)));
    }

    [Fact]
    public async Task ACancelledUndoStillPersistsTheRemovalsItMade()
    {
        SaveLedger(Enumerable.Range(0, 100).Select(_ => Entry(_users[0], AddItem(2, 4))));
        using var cancel = new CancellationTokenSource();
        _onSave = () => { if (_saves == 40) cancel.Cancel(); };
        var writer = Writer();

        await writer.UndoAllAsync(cancel.Token);

        Assert.Equal(40, _saves);
        Assert.Equal(1, writer.LedgerSaves);
        Assert.Equal(60, writer.LedgerCount);
        var onDisk = ReadLedger().Entries;
        Assert.Equal(60, onDisk.Count);
        // Exactly the entries whose Jellyfin value was not restored are kept.
        Assert.All(onDisk, e => Assert.Equal((2, 4), (_data[e.ItemId].AudioStreamIndex, _data[e.ItemId].SubtitleStreamIndex)));
    }

    [Fact]
    public async Task ReRunningAnUndoAfterItsSaveWasLostIsIdempotent()
    {
        SaveLedger(Enumerable.Range(0, 70).Select(i => Entry(_users[0], AddItem(2, 4))));
        var lostSave = File.ReadAllBytes(LedgerPath);
        await Writer().UndoAllAsync(CancellationToken.None);
        Assert.All(_data.Values, d => Assert.Equal((1, 3), (d.AudioStreamIndex, d.SubtitleStreamIndex)));

        // A crash before the final save: the ledger on disk still lists every restored entry.
        File.WriteAllBytes(LedgerPath, lostSave);
        var saves = _saves;
        var rerun = Writer();
        await rerun.UndoAllAsync(CancellationToken.None);

        Assert.Equal(saves, _saves);
        Assert.All(_data.Values, d => Assert.Equal((1, 3), (d.AudioStreamIndex, d.SubtitleStreamIndex)));
        Assert.Equal(0, rerun.LedgerCount);
        Assert.Empty(ReadLedger().Entries);
        Assert.Equal(1, rerun.LedgerSaves);
    }

    [Fact]
    public async Task PruneLooksEachPersonUpOnceAndSavesOnce()
    {
        _users.Add(new User("Ledger cost two", "Default", "Default") { Id = Guid.NewGuid() });
        // Changed since: every entry is left alone and dropped.
        SaveLedger(_users.SelectMany(u => Enumerable.Range(0, 40).Select(_ => Entry(u, AddItem(8, 9)))));
        var writer = Writer();

        await writer.PruneAsync(CancellationToken.None);

        Assert.Equal(_users.Count, _userLookups);
        Assert.Equal(1, writer.LedgerSaves);
        Assert.Equal(0, writer.LedgerCount);
        Assert.Empty(ReadLedger().Entries);
        Assert.Equal(0, _saves);
    }

    [Fact]
    public async Task APruneWithNothingToRemoveDoesNotSave()
    {
        SaveLedger(Enumerable.Range(0, 40).Select(_ => Entry(_users[0], AddItem(2, 4))));
        var before = File.ReadAllBytes(LedgerPath);
        var writer = Writer();

        await writer.PruneAsync(CancellationToken.None);

        Assert.Equal(0, writer.LedgerSaves);
        Assert.Equal(40, writer.LedgerCount);
        Assert.Equal(before, File.ReadAllBytes(LedgerPath));
    }

    [Fact]
    public async Task WritesStartThePruneAtMostOnceADay()
    {
        var stale = AddItem(2, 4);
        SaveLedger(new[] { Entry(_users[0], stale) });
        var writer = Writer();
        var first = AddItem(1, 3);
        var second = AddItem(1, 3);

        await writer.WriteAsync(_users[0], _items[first], 5, 6, CancellationToken.None);
        Assert.Equal(1, _userLookups);
        await writer.WriteAsync(_users[0], _items[second], 5, 6, CancellationToken.None);

        Assert.Equal(1, _userLookups);
        Assert.Equal(3, writer.LedgerCount);
        Assert.Equal(TimeSpan.FromDays(1), CompatibilityWriter.PruneInterval);
    }

    private Guid AddItem(int audio, int subtitle)
    {
        var item = new Movie { Id = Guid.NewGuid(), Name = "Synthetic ledger title" };
        _items[item.Id] = item;
        _data[item.Id] = new UserItemData { Key = item.Id.ToString("N"), AudioStreamIndex = audio, SubtitleStreamIndex = subtitle };
        return item.Id;
    }

    private static CompatEntry Entry(User user, Guid itemId) => new()
    {
        UserId = user.Id, ItemId = itemId, PreviousAudio = 1, PreviousSubtitle = 3, WrittenAudio = 2, WrittenSubtitle = 4,
        WrittenAt = DateTime.UtcNow.AddDays(-90), FirstWrittenAt = DateTime.UtcNow.AddDays(-90),
    };

    private void SaveLedger(IEnumerable<CompatEntry> entries)
        => AtomicJsonFile.Write(LedgerPath, new CompatLedger { Entries = entries.ToList() }, BabelfinJson.Options);

    private CompatLedger ReadLedger()
    {
        Assert.Equal(JsonReadOutcome.Loaded, AtomicJsonFile.Read<CompatLedger>(LedgerPath, BabelfinJson.Options, NullLogger.Instance, out var ledger));
        return ledger!;
    }

    private CompatibilityWriter Writer()
    {
        var users = CallProxy.Create<IUserManager>((method, args) =>
        {
            if (method.Name != nameof(IUserManager.GetUserById)) return null;
            Interlocked.Increment(ref _userLookups);
            return _users.FirstOrDefault(u => u.Id == (Guid)args[0]!);
        }).Proxy;
        var library = CallProxy.Create<ILibraryManager>((method, args) =>
            method.Name == nameof(ILibraryManager.GetItemById) && args[0] is Guid id && _items.TryGetValue(id, out var item) ? item : null).Proxy;
        var data = CallProxy.Create<IUserDataManager>((method, args) =>
        {
            if (method.Name == nameof(IUserDataManager.GetUserData)) return _data[((BaseItem)args[1]!).Id];
            if (method.Name == nameof(IUserDataManager.SaveUserData))
            {
                _saves++;
                _onSave?.Invoke();
            }

            return null;
        }).Proxy;
        return new CompatibilityWriter(_host.Folder, data, users, library, new ListActivityLog(), NullLogger<CompatibilityWriter>.Instance);
    }
}
