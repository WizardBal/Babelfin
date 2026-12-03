using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Babelfin.Settings;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Storage;

/// <summary>
/// The per-person JSON files: <c>{dataFolder}/users/{userId:N}.json</c>, one
/// <see cref="PersonSettings"/> document each, written atomically through <see cref="AtomicJsonFile"/> and held in memory once read.
/// </summary>
/// <remarks>
/// Storage behavior:
/// <list type="bullet">
/// <item><see cref="Delete"/> preserves the original in a unique <c>{userId:N}.json.deleted-*</c> archive and drops the person from
/// <see cref="UserIds"/>, <see cref="TryGet"/> and the cache. A marker blocks later writes from recreating the document.</item>
/// <item><see cref="GetOrCreate"/> raises <see cref="Changed"/> when it created a document, like a save.</item>
/// <item>When the new document from <see cref="GetOrCreate"/> can't be written (disk full, permissions) it is logged and kept in
/// memory so playback still works; a later update can persist it. Updates throw when a write fails,
/// and the cache then keeps the last document that reached the disk.</item>
/// <item>A file that exists but can't be read right now (locked, permissions), or a corrupt file that couldn't be renamed, is never
/// overwritten by a seeded document: the seed is served from memory for one minute, then the file is tried again. An update
/// over a corrupt file that still can't be renamed fails rather than destroy it.</item>
/// <item>While damaged settings sit in an unacknowledged <c>.corrupt-*</c> archive and no readable file exists, <see cref="GetOrCreate"/> writes no seed
/// and raises no <see cref="Changed"/>: the seed is served from memory (retried each minute) and one warning per person is logged, so
/// <see cref="Conflict"/> keeps reporting the damage, also after a restart. A valid file restored at the path, or any successful write (an admin
/// import), repairs the account: the archive is kept and acknowledged in <c>.quarantine-ack</c>.</item>
/// <item>A readable document from a newer Babelfin is backed up before an explicit save. If its values cannot be decoded,
/// it is left at its original path: seeding, reset and all writes are refused until a compatible version can read it.</item>
/// <item>The document's <see cref="PersonSettings.UserId"/> always matches its file name; <see cref="Migrate"/> also repairs null
/// lists and null entries from hand-edited files. It drops overrides whose item id is empty, not a GUID or all zeros (a page could neither
/// apply nor remove such an entry) and says so once for the document, at information level.</item>
/// <item><see cref="Update"/> and <see cref="UpdateExplicit"/> read, change and write under one lock, so two writers can't overwrite each other. The change
/// runs inside the lock; one that throws saves nothing. <see cref="Changed"/> is raised after the lock is released.</item>
/// <item>A handler of <see cref="Changed"/> that throws is logged and doesn't fail the save.</item>
/// </list>
/// </remarks>
public sealed partial class PersonStore : IPersonStore, IExplicitPersonUpdates, IPersonStoreSafety, IPersonStoreInventory, IPersonRecordSalvage
{
    private const string DamagedMessage = "These settings were damaged. The original file or a recovery archive was retained. Restore a valid settings file for this account before exporting or resetting it; the original bytes were not overwritten.";

    private static readonly long RetryAfterMs = (long)TimeSpan.FromMinutes(1).TotalMilliseconds;

    private readonly ILogger<PersonStore> _logger;
    private readonly string _usersFolder;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<Guid, PersonSettings> _cache = new();
    private readonly ConcurrentDictionary<Guid, Fallback> _fallback = new();
    private readonly ConcurrentDictionary<Guid, int> _newerSchema = new();
    private readonly ConcurrentDictionary<Guid, CorruptRead> _corruptInPlace = new();
    private readonly ConcurrentDictionary<Guid, bool> _deletedUsers = new();
    private readonly ConcurrentDictionary<Guid, bool> _quarantineWarned = new();
    private readonly Dictionary<Guid, FileStamp> _unsupported = new();
    private readonly Dictionary<Guid, int> _pendingMigrations = new();
    private readonly Dictionary<Guid, FileStamp> _migrationBackups = new();
    private readonly Dictionary<Guid, Guid> _epochs = new();
    private readonly Dictionary<Guid, FileStamp> _cachedStamps = new();

    /// <summary>Initializes a new instance of the <see cref="PersonStore"/> class.</summary>
    /// <param name="dataFolder">Babelfin's data folder (<c>{DataPath}/babelfin</c>); person files go in its <c>users</c> folder, created on the first write.</param>
    /// <param name="logger">Logger.</param>
    public PersonStore(string dataFolder, ILogger<PersonStore> logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataFolder);
        ArgumentNullException.ThrowIfNull(logger);
        DataFolder = dataFolder;
        _usersFolder = Path.Combine(dataFolder, "users");
        _logger = logger;
    }

    /// <inheritdoc />
    public event EventHandler<PersonStoreChangedEventArgs>? Changed;

    /// <inheritdoc />
    public event Action<Guid>? Reactivating;

    /// <inheritdoc />
    public void Activate(Guid userId)
    {
        if (userId == Guid.Empty) throw new ArgumentException("The person has no id", nameof(userId));
        lock (UserLifecycleTransitions.For(this))
        {
            lock (_gate)
            {
                if (!IsDeleted(userId)) return;
            }
            // Preserve a source left behind by a failed deletion before reopening this id.
            // Delete and lifecycle callbacks must run outside the document lock, like every Changed notification.
            Delete(userId);
            Reactivating?.Invoke(userId);
            lock (_gate)
            {
                File.Delete(FilePath(userId) + ".deleted");
                _epochs.Remove(userId);
                _deletedUsers.TryRemove(userId, out _);
                // The recreated account starts fresh: damage archived from the deleted account must not hold it on temporary defaults.
                AcknowledgeQuarantine(userId);
            }
        }
        RaiseChanged(userId);
    }

    /// <inheritdoc />
    public string DataFolder { get; }

    /// <summary>Gets the path of a person's file (admin diagnostics and tests only; never sent to a non-admin).</summary>
    /// <param name="userId">The person.</param>
    /// <returns>The path.</returns>
    public string FilePath(Guid userId) => Path.Combine(_usersFolder, userId.ToString("N", CultureInfo.InvariantCulture) + ".json");

    /// <inheritdoc />
    public PersonSettings? TryGet(Guid userId)
    {
        if (_deletedUsers.ContainsKey(userId)) return null;
        if (_cache.TryGetValue(userId, out var cached))
        {
            return cached;
        }

        lock (_gate)
        {
            if (_cache.TryGetValue(userId, out cached))
            {
                return cached;
            }

            return Load(userId, out _);
        }
    }

    /// <inheritdoc />
    public PersonSettings GetOrCreate(Guid userId, Func<PersonSettings> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        if (_deletedUsers.ContainsKey(userId)) throw new IOException("This person's settings have been archived after user deletion.");
        if (_cache.TryGetValue(userId, out var cached))
        {
            return cached;
        }

        if (_fallback.TryGetValue(userId, out var fallback) && Environment.TickCount64 < fallback.RetryAt)
        {
            return fallback.Settings;
        }

        PersonSettings created;
        lock (_gate)
        {
            if (_cache.TryGetValue(userId, out cached))
            {
                return cached;
            }

            if (IsDeleted(userId)) throw new IOException("This person's settings have been archived after user deletion.");
            var loaded = Load(userId, out var outcome);
            if (outcome == JsonReadOutcome.Unsupported)
            {
                throw new IOException("These settings were written by a newer Babelfin and cannot be read by this version. Upgrade Babelfin; the file was left untouched.");
            }

            if (loaded is not null)
            {
                return loaded;
            }

            var candidate = create() ?? throw new InvalidOperationException("The settings factory returned null");
            if (candidate.StorageEpoch != Guid.Empty && candidate.StorageEpoch != Epoch(userId))
                throw new IOException("The account was recreated. Reload its settings before trying again.");
            created = Migrate(candidate, out var dropped);
            created.UserId = userId;
            created.StorageEpoch = Epoch(userId);
            created.UpdatedAt = DateTime.UtcNow;
            LogDropped(userId, dropped);

            var path = FilePath(userId);
            if (outcome == JsonReadOutcome.Unreadable || (outcome == JsonReadOutcome.Corrupt && File.Exists(path)))
            {
                // The file is there but unusable right now: never write a seed over it.
                _fallback[userId] = new Fallback(created, Environment.TickCount64 + RetryAfterMs);
                return created;
            }

            if (outcome == JsonReadOutcome.Corrupt || HasQuarantine(userId))
            {
                // Damaged settings were set aside and not yet repaired: a seed would end the damage report with no notice, so serve
                // temporary defaults from memory and keep reporting until a valid document is restored or imported.
                _fallback[userId] = new Fallback(created, Environment.TickCount64 + RetryAfterMs);
                if (_quarantineWarned.TryAdd(userId, true))
                    _logger.LogWarning("[Babelfin] The settings of person {UserId} were damaged and set aside; the account runs on temporary defaults until its damaged settings are repaired by restoring a valid settings file or importing a backup", userId);
                return created;
            }

            try
            {
                var pending = created.Clone();
                using (PersonWriteActor.System()) PersonWriteActor.Stamp(pending, pending.UpdatedAt);
                AtomicJsonFile.Write(path, pending, BabelfinJson.Options);
                created = pending;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "[Babelfin] Couldn't save the new settings of person {UserId}; they are kept in memory until the next save", userId);
            }

            _fallback.TryRemove(userId, out _);
            _cache[userId] = created;
            _cachedStamps[userId] = Stamp(path);
        }

        RaiseChanged(userId);
        return created;
    }

    /// <inheritdoc />
    public bool Update(Guid userId, Func<PersonSettings?, PersonSettings?> change) => UpdateCore(userId, change, allowNewerSchema: false);

    /// <inheritdoc />
    public bool UpdateExplicit(Guid userId, Func<PersonSettings?, PersonSettings?> change) => UpdateCore(userId, change, allowNewerSchema: true);

    private bool UpdateCore(Guid userId, Func<PersonSettings?, PersonSettings?> change, bool allowNewerSchema)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("The person has no id", nameof(userId));
        }

        lock (_gate)
        {
            if (IsDeleted(userId)) return false;
            RefreshCache(userId);
            var outcome = JsonReadOutcome.Loaded;
            var current = _cache.TryGetValue(userId, out var cached) ? cached : Load(userId, out outcome);
            if (outcome == JsonReadOutcome.Unsupported) return false;
            if (!allowNewerSchema && current is { SchemaVersion: > PersonSettings.CurrentSchemaVersion }) return false;
            var changed = change(current);
            if (changed is null)
            {
                return false;
            }

            if (changed.UserId != userId)
            {
                throw new ArgumentException("The changed settings are for another person", nameof(change));
            }

            if (changed.StorageEpoch != Guid.Empty && changed.StorageEpoch != Epoch(userId)) return false;

            Write(changed);
        }

        RaiseChanged(userId);
        return true;
    }

    /// <inheritdoc />
    public bool Delete(Guid userId)
    {
        if (userId == Guid.Empty) throw new ArgumentException("The person has no id", nameof(userId));
        var existed = false;
        try
        {
            lock (_gate)
            {
                var path = FilePath(userId);
                existed = File.Exists(path) || _cache.ContainsKey(userId) || _fallback.ContainsKey(userId);
                // Stop late writers before any I/O can fail. A failed archive must not leave the account writable.
                _deletedUsers[userId] = true;
                _cache.TryRemove(userId, out _);
                _fallback.TryRemove(userId, out _);
                _newerSchema.TryRemove(userId, out _);
                _corruptInPlace.TryRemove(userId, out _);
                _quarantineWarned.TryRemove(userId, out _);
                _unsupported.Remove(userId);
                _pendingMigrations.Remove(userId);
                _migrationBackups.Remove(userId);
                _epochs.Remove(userId);
                _cachedStamps.Remove(userId);
                if (!File.Exists(path + ".deleted")) AtomicJsonFile.Write(path + ".deleted", userId, BabelfinJson.Options);
                if (File.Exists(path))
                {
                    var kept = path + ".deleted-" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
                    File.Move(path, kept);
                    _logger.LogInformation("[Babelfin] Settings of deleted person {UserId} archived as {Kept}; recovery copies require manual review and removal", userId, kept);
                    BackupRetention.PruneNewest(_usersFolder, Path.GetFileName(path) + ".deleted-*", logger: _logger);
                }
            }
        }
        finally
        {
            // Resolver invalidation must also happen when preservation fails; the original file stays untouched.
            if (existed) RaiseChanged(userId);
        }
        return existed;
    }

    private bool IsDeleted(Guid userId)
    {
        if (_deletedUsers.ContainsKey(userId)) return true;
        var marker = FilePath(userId) + ".deleted";
        if (!File.Exists(marker) && !Directory.Exists(marker)) return false;
        _deletedUsers[userId] = true;
        return true;
    }

    /// <inheritdoc />
    public IReadOnlyList<Guid> UserIds()
    {
        var ids = new HashSet<Guid>(_cache.Keys);
        try
        {
            if (Directory.Exists(_usersFolder))
            {
                foreach (var file in Directory.EnumerateFiles(_usersFolder, "*.json"))
                {
                    var name = Path.GetFileName(file);
                    if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                        && Guid.TryParse(name.AsSpan(0, name.Length - ".json".Length), out var id))
                    {
                        ids.Add(id);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "[Babelfin] Couldn't list the person files in {Folder}", _usersFolder);
        }

        return ids.Where(id => !IsDeleted(id)).OrderBy(id => id).ToArray();
    }

    /// <inheritdoc />
    public IReadOnlyList<Guid> KnownUserIds()
    {
        lock (_gate)
        {
            var ids = UserIds().ToHashSet();
            try
            {
                if (Directory.Exists(_usersFolder))
                {
                    foreach (var path in Directory.EnumerateFiles(_usersFolder, "*.json.corrupt-*"))
                    {
                        var name = Path.GetFileName(path);
                        var boundary = name.IndexOf(".json.corrupt-", StringComparison.OrdinalIgnoreCase);
                        if (boundary > 0 && Guid.TryParse(name.AsSpan(0, boundary), out var id) && !IsDeleted(id) && HasQuarantine(id)) ids.Add(id);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "[Babelfin] Couldn't list quarantine archives in {Folder}", _usersFolder);
            }

            return ids.OrderBy(id => id).ToArray();
        }
    }

    private void RaiseChanged(Guid userId)
    {
        var handlers = Changed;
        if (handlers is null)
        {
            return;
        }

        var args = new PersonStoreChangedEventArgs(userId);
        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<PersonStoreChangedEventArgs>>())
        {
            try
            {
                handler(this, args);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Babelfin] A settings-changed handler failed for person {UserId}", userId);
            }
        }
    }

    private Guid Epoch(Guid userId)
    {
        if (!_epochs.TryGetValue(userId, out var epoch)) _epochs[userId] = epoch = Guid.NewGuid();
        return epoch;
    }

}
