using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Jellyfin.Plugin.Babelfin.Settings;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Storage;

public sealed partial class PersonStore
{
    /// <summary>
    /// Brings a document read from disk (or imported) up to the current schema and repairs what a hand-edited file can break:
    /// null lists and settings become empty, null list entries are dropped, and so are overrides whose item id is not a usable id (empty, not a GUID or
    /// all zeros): they can never apply, and a page has no id to remove them by. Unknown JSON properties were already ignored by the reader.
    /// Schema 1 is the first version, so nothing moves yet; later versions add their steps here.
    /// </summary>
    /// <param name="settings">The document (changed in place).</param>
    /// <returns>The same document.</returns>
    public static PersonSettings Migrate(PersonSettings settings) => Migrate(settings, out _);

    private static PersonSettings Migrate(PersonSettings settings, out int droppedOverrides)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Everyday = Repair(settings.Everyday);
        settings.Locks = Repair(settings.Locks);
        settings.Libraries = (settings.Libraries ?? new List<LibraryLayer>()).Where(l => l is not null).ToList();
        var droppedLibraries = settings.Libraries.RemoveAll(row => !Guid.TryParse(row.LibraryId, out var id) || id == Guid.Empty);
        foreach (var library in settings.Libraries)
        {
            library.LibraryId ??= string.Empty;
            library.Settings = Repair(library.Settings);
        }

        settings.SmartRules = (settings.SmartRules ?? new List<SmartRule>()).Where(r => r is not null).ToList();
        foreach (var rule in settings.SmartRules)
        {
            rule.Id ??= string.Empty;
            rule.Name ??= string.Empty;
            rule.Settings = Repair(rule.Settings);
            rule.Conditions = (rule.Conditions ?? new List<RuleCondition>()).Where(c => c is not null).ToList();
            foreach (var condition in rule.Conditions)
            {
                condition.Values = (condition.Values ?? new List<string>()).Where(v => v is not null).ToList();
            }
        }

        settings.Overrides = (settings.Overrides ?? new List<ItemOverride>()).Where(o => o is not null).ToList();
        droppedOverrides = droppedLibraries + settings.Overrides.RemoveAll(o => !Guid.TryParse(o.ItemId, out var id) || id == Guid.Empty);
        foreach (var o in settings.Overrides)
        {
            o.Settings = Repair(o.Settings);
        }

        settings.CollectionOrder = (settings.CollectionOrder ?? new List<string>()).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
        settings.BurnedIn = (settings.BurnedIn ?? new List<BurnedInFlag>()).Where(b => b is not null).ToList();
        foreach (var flag in settings.BurnedIn)
        {
            flag.ItemId ??= string.Empty;
            flag.Languages = (flag.Languages ?? new List<string>()).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        }

        if (settings.Seed is not null)
        {
            settings.Seed.Assumed = (settings.Seed.Assumed ?? new List<AssumedLanguage>()).Where(a => a is not null).ToList();
        }

        settings.Retired = settings.Retired?.Clone() ?? new RetiredPersonSettings();
        settings.MigrationNotes ??= new List<string>();
        PersonMigrations.Upgrade(settings);
        return settings;
    }

    private static SettingsLayer Repair(SettingsLayer? layer)
    {
        layer ??= new SettingsLayer();
        layer.Understood = layer.Understood?.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        layer.Reads = layer.Reads?.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        layer.SubtitleLanguages = layer.SubtitleLanguages?.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        layer.AudioChain = layer.AudioChain?.Where(s => s is not null).ToArray();
        return layer;
    }

    /// <summary>Writes a document and caches the saved copy. Call while holding the store's lock.</summary>
    private void Write(PersonSettings settings)
    {
        var userId = settings.UserId;
        if (IsDeleted(userId)) throw new IOException("This person's settings have been archived after user deletion.");
        var now = DateTime.UtcNow;
        settings.UpdatedAt = now;
        var copy = Migrate(settings.Clone(), out var dropped);
        copy.StorageEpoch = Epoch(userId);
        copy.SchemaVersion = PersonSettings.CurrentSchemaVersion;
        copy.UpdatedAt = now;
        PersonWriteActor.Stamp(copy, now);
        LogDropped(userId, dropped);

        var path = FilePath(userId);
        var hadDocument = _cache.ContainsKey(userId);
        if (_pendingMigrations.TryGetValue(userId, out var oldSchema)) PreserveMigration(userId, path, oldSchema);
        if (!_cache.ContainsKey(userId) && File.Exists(path))
        {
            var outcome = AtomicJsonFile.Read<PersonSettings>(path, BabelfinJson.Options, _logger, out var onDisk, PersonSettings.CurrentSchemaVersion);
            if (outcome is JsonReadOutcome.Unreadable or JsonReadOutcome.Unsupported)
            {
                throw new IOException("The existing settings could not be read and were not overwritten");
            }

            if (onDisk is not null && onDisk.SchemaVersion != PersonSettings.CurrentSchemaVersion)
            {
                AtomicJsonFile.CopyDurably(path, path + ".schema-" + onDisk.SchemaVersion.ToString(CultureInfo.InvariantCulture) + "-" + BackupSuffix(now.Ticks) + ".bak");
                BackupRetention.PruneNewest(_usersFolder, Path.GetFileName(path) + ".schema-*.bak", logger: _logger);
            }
        }

        if (_corruptInPlace.ContainsKey(userId) && File.Exists(path)
            && AtomicJsonFile.QuarantineCorrupt(path, null, _logger) is null)
        {
            throw new IOException("The person's settings file is damaged and couldn't be set aside, so it wasn't overwritten");
        }

        if (_newerSchema.TryGetValue(userId, out var newer) && File.Exists(path))
        {
            var backup = path + ".schema-" + newer.ToString(CultureInfo.InvariantCulture) + "-" + BackupSuffix(now.Ticks) + ".bak";
            AtomicJsonFile.CopyDurably(path, backup);
            BackupRetention.PruneNewest(_usersFolder, Path.GetFileName(path) + ".schema-*.bak", logger: _logger);
            _logger.LogWarning("[Babelfin] Settings of person {UserId} were written by a newer Babelfin (schema {Version}); a copy was kept as {Backup}", userId, newer, backup);
        }

        try
        {
            AtomicJsonFile.Write(path, copy, BabelfinJson.Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "[Babelfin] Couldn't save the settings of person {UserId}", userId);
            throw;
        }

        _newerSchema.TryRemove(userId, out _);
        _pendingMigrations.Remove(userId);
        _migrationBackups.Remove(userId);
        _corruptInPlace.TryRemove(userId, out _);
        _fallback.TryRemove(userId, out _);
        _quarantineWarned.TryRemove(userId, out _);
        _cache[userId] = copy;
        _cachedStamps[userId] = Stamp(path);
        // Valid settings now exist where none could be read (an import over a quarantined account): the damage report ends. Archives are kept.
        if (!hadDocument) AcknowledgeQuarantine(userId);
    }

    /// <summary>Says once, for one document, that overrides with no usable item id were dropped.</summary>
    private void LogDropped(Guid userId, int dropped)
    {
        if (dropped > 0)
        {
            _logger.LogInformation("[Babelfin] Settings of person {UserId} held {Count} override(s) or library reference(s) with no usable id; those entries were dropped after preserving any original file", userId, dropped);
        }
    }

    /// <summary>Reads a person's file into the cache. Call while holding the store's lock.</summary>
    private PersonSettings? Load(Guid userId, out JsonReadOutcome outcome)
    {
        if (IsDeleted(userId))
        {
            outcome = JsonReadOutcome.Missing;
            return null;
        }
        var path = FilePath(userId);
        if (_unsupported.TryGetValue(userId, out var stamp))
        {
            if (stamp == Stamp(path))
            {
                outcome = JsonReadOutcome.Unsupported;
                return null;
            }
            _unsupported.Remove(userId);
        }
        var sourceStamp = Stamp(path);
        if (_corruptInPlace.TryGetValue(userId, out var corrupt))
        {
            // Suppress repeated errors only for the same source, and retry a transient rename blocker after a minute.
            if (corrupt.Stamp == sourceStamp && Environment.TickCount64 < corrupt.RetryAt)
            {
                outcome = JsonReadOutcome.Corrupt;
                return null;
            }
            _corruptInPlace.TryRemove(userId, out _);
        }

        outcome = AtomicJsonFile.Read<PersonSettings>(path, BabelfinJson.Options, _logger, out var settings, PersonSettings.CurrentSchemaVersion);
        if (outcome == JsonReadOutcome.Unsupported) _unsupported[userId] = Stamp(path);
        if (outcome == JsonReadOutcome.Corrupt && File.Exists(path))
        {
            _corruptInPlace[userId] = new CorruptRead(sourceStamp, Environment.TickCount64 + RetryAfterMs);
        }

        if (outcome != JsonReadOutcome.Loaded || settings is null)
        {
            return null;
        }

        if (settings.SchemaVersion > PersonSettings.CurrentSchemaVersion)
        {
            _newerSchema[userId] = settings.SchemaVersion;
            _logger.LogWarning("[Babelfin] Settings of person {UserId} were written by a newer Babelfin (schema {Version}); settings it doesn't know are ignored", userId, settings.SchemaVersion);
        }

        var oldSchema = settings.SchemaVersion;
        var migrationNeeded = oldSchema < PersonSettings.CurrentSchemaVersion;
        var needsRepair = (settings.Overrides?.Any(row => row is null || !Guid.TryParse(row.ItemId, out var id) || id == Guid.Empty) == true)
            || (settings.Libraries?.Any(row => row is null || !Guid.TryParse(row.LibraryId, out var id) || id == Guid.Empty) == true);
        if (needsRepair)
        {
            try
            {
                var original = File.ReadAllBytes(path);
                var hash = SHA256.HashData(original);
                var kept = Directory.EnumerateFiles(_usersFolder, userId.ToString("N") + ".json.repaired-*.bak")
                    .Any(backup => HasSameHash(backup, hash));
                if (!kept)
                {
                    AtomicJsonFile.CopyDurably(path, path + ".repaired-" + BackupSuffix(DateTime.UtcNow.Ticks) + ".bak");
                    BackupRetention.PruneNewest(_usersFolder, Path.GetFileName(path) + ".repaired-*.bak", logger: _logger);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "[Babelfin] Couldn't back up person {UserId} before dropping invalid entries; original file is retained on disk", userId);
            }
        }
        Migrate(settings, out var dropped);
        settings.UserId = userId;
        settings.StorageEpoch = Epoch(userId);
        if (migrationNeeded)
        {
            _pendingMigrations[userId] = oldSchema;
            try
            {
                PreserveMigration(userId, path, oldSchema);
                var migrated = settings.Clone();
                using (PersonWriteActor.System()) PersonWriteActor.Stamp(migrated, DateTime.UtcNow);
                AtomicJsonFile.Write(path, migrated, BabelfinJson.Options);
                settings = migrated;
                _pendingMigrations.Remove(userId);
                _migrationBackups.Remove(userId);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Serve the decoded document without repeating backups or writes on every read. A save retries under the lock.
                _logger.LogWarning(ex, "[Babelfin] Migration of person {UserId} could not be saved; original data is retained. Check storage permissions and retry a settings save", userId);
            }
        }
        LogDropped(userId, dropped);
        _fallback.TryRemove(userId, out _);
        _quarantineWarned.TryRemove(userId, out _);
        _cache[userId] = settings;
        _cachedStamps[userId] = Stamp(path);
        if (settings.SchemaVersion <= PersonSettings.CurrentSchemaVersion) AcknowledgeQuarantine(userId);
        return settings;
    }

    private sealed record Fallback(PersonSettings Settings, long RetryAt);

    private sealed record CorruptRead(FileStamp Stamp, long RetryAt);

    private void RefreshCache(Guid userId)
    {
        if (_cachedStamps.TryGetValue(userId, out var stamp) && stamp != Stamp(FilePath(userId)))
        {
            _cache.TryRemove(userId, out _);
            _cachedStamps.Remove(userId);
            _pendingMigrations.Remove(userId);
            _migrationBackups.Remove(userId);
            _newerSchema.TryRemove(userId, out _);
        }
    }

    private void PreserveMigration(Guid userId, string path, int schema)
    {
        var stamp = Stamp(path);
        if (_migrationBackups.TryGetValue(userId, out var kept) && kept == stamp) return;
        AtomicJsonFile.CopyDurably(path, path + ".schema-" + schema.ToString(CultureInfo.InvariantCulture) + "-" + BackupSuffix(DateTime.UtcNow.Ticks) + ".bak");
        BackupRetention.PruneNewest(_usersFolder, Path.GetFileName(path) + ".schema-*.bak", logger: _logger);
        _migrationBackups[userId] = stamp;
    }

    private static string BackupSuffix(long ticks)
        => ticks.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8];

    private static bool HasSameHash(string path, byte[] hash)
    {
        try
        {
            return SHA256.HashData(File.ReadAllBytes(path)).SequenceEqual(hash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static FileStamp Stamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? new FileStamp(file.Length, file.LastWriteTimeUtc) : new FileStamp(-1, default);
    }

    private sealed record FileStamp(long Length, DateTime WrittenAt);

}
