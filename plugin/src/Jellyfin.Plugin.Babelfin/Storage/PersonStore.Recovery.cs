using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Babelfin.Settings;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Storage;

public sealed partial class PersonStore
{
    /// <inheritdoc />
    public string? Conflict(Guid userId, bool writing) => DescribeConflict(userId, writing)?.Message;

    /// <inheritdoc />
    public PersonStoreConflict? DescribeConflict(Guid userId, bool writing)
    {
        lock (_gate)
        {
            if (IsDeleted(userId))
                return new PersonStoreConflict(PersonStoreConflict.AccountArchived, "This account's settings are archived. Recreate the Jellyfin account or restart Jellyfin after restoring the account; stale writes remain blocked.");
            RefreshCache(userId);
            var outcome = JsonReadOutcome.Loaded;
            var settings = _cache.TryGetValue(userId, out var cached) ? cached : Load(userId, out outcome);
            if (outcome == JsonReadOutcome.Unreadable)
                return new PersonStoreConflict(PersonStoreConflict.StorageUnavailable, "The existing settings are temporarily unavailable and were not replaced. Check server storage locks and permissions, then retry.");
            if (_unsupported.ContainsKey(userId) || (writing && settings is { SchemaVersion: > PersonSettings.CurrentSchemaVersion }))
                return new PersonStoreConflict(PersonStoreConflict.NewerFormat, "These settings use a newer format. Upgrade Babelfin to read or change them. The original file was left untouched.");
            if (settings is null && (outcome == JsonReadOutcome.Corrupt || HasQuarantine(userId)))
            {
                // Only a damaged file that was set aside can be replaced by an import; one still at its path (rename blocked) stays untouched.
                return new PersonStoreConflict(PersonStoreConflict.DamagedSettings, DamagedMessage) { RepairableByImport = !File.Exists(FilePath(userId)) };
            }
            return null;
        }
    }

    /// <inheritdoc />
    public JellyfinChanges? TrySalvageRecord(Guid userId)
    {
        try
        {
            if (!Directory.Exists(_usersFolder)) return null;
            var prefix = userId.ToString("N", CultureInfo.InvariantCulture) + ".json.corrupt-";
            var newest = Directory.EnumerateFiles(_usersFolder, prefix + "*")
                .Select(path => (Path: path, Name: Path.GetFileName(path)))
                .OrderByDescending(archive => ArchiveTicks(archive.Name.Substring(prefix.Length)))
                .ThenByDescending(archive => archive.Name, StringComparer.Ordinal)
                .Select(archive => archive.Path)
                .FirstOrDefault();
            if (newest is null) return null;
            using var stream = new FileStream(newest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var record = SalvageRecord(stream);
            if (record is not null)
            {
                _logger.LogInformation("[Babelfin] Read the Jellyfin remember-flags record of {UserId} from the recovery archive {Archive}", userId, Path.GetFileName(newest));
            }

            return record;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Babelfin] Couldn't read the Jellyfin remember-flags record of {UserId} from its recovery archive", userId);
            return null;
        }
    }

    /// <summary>
    /// Reads the top-level <c>jellyfinChanges</c> object from a settings document, forward only and a buffer at a time, stopping at the record:
    /// it never loads the whole document, and damage after the record (a truncated or edited file) does not matter. Comments and trailing
    /// commas are accepted and property names are matched case-insensitively, like the settings reader.
    /// </summary>
    /// <param name="stream">The document.</param>
    /// <returns>The record, or null when there is none, it is <c>null</c>, or it can't be read completely.</returns>
    internal static JellyfinChanges? SalvageRecord(Stream stream)
    {
        const int MaxBuffer = 1 << 20;
        var buffer = new byte[16 * 1024];
        var length = 0;
        var final = false;
        var state = new JsonReaderState(new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var phase = 0; // 0: looking for the property, 1: its value, 2: inside the record, 3: a field's value
        string? field = null;
        var record = new JellyfinChanges();
        while (true)
        {
            if (!final)
            {
                if (length == buffer.Length)
                {
                    // One token larger than the buffer: grow, within reason.
                    if (buffer.Length >= MaxBuffer) return null;
                    Array.Resize(ref buffer, buffer.Length * 2);
                }

                var read = stream.Read(buffer, length, buffer.Length - length);
                if (read == 0) final = true;
                else length += read;
            }

            var reader = new Utf8JsonReader(buffer.AsSpan(0, length), final, state);
            try
            {
                while (reader.Read())
                {
                    switch (phase)
                    {
                        case 0:
                            if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1
                                && string.Equals(reader.GetString(), "jellyfinChanges", StringComparison.OrdinalIgnoreCase))
                            {
                                phase = 1;
                            }

                            break;
                        case 1:
                            if (reader.TokenType != JsonTokenType.StartObject) return null;
                            phase = 2;
                            break;
                        case 2:
                            if (reader.TokenType == JsonTokenType.EndObject) return record;
                            if (reader.TokenType != JsonTokenType.PropertyName) return null;
                            field = reader.GetString();
                            phase = 3;
                            break;
                        default:
                            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) return null;
                            bool? flag = reader.TokenType switch { JsonTokenType.True => true, JsonTokenType.False => false, _ => null };
                            if (string.Equals(field, "rememberAudioSelections", StringComparison.OrdinalIgnoreCase)) record.RememberAudioSelections = flag;
                            else if (string.Equals(field, "rememberSubtitleSelections", StringComparison.OrdinalIgnoreCase)) record.RememberSubtitleSelections = flag;
                            else if (string.Equals(field, "changedAt", StringComparison.OrdinalIgnoreCase) && reader.TokenType == JsonTokenType.String
                                && reader.TryGetDateTime(out var changedAt)) record.ChangedAt = changedAt;
                            phase = 2;
                            break;
                    }
                }
            }
            catch (JsonException)
            {
                // Damaged before the record was complete.
                return null;
            }

            if (final) return null;
            var consumed = (int)reader.BytesConsumed;
            state = reader.CurrentState;
            Buffer.BlockCopy(buffer, consumed, buffer, 0, length - consumed);
            length -= consumed;
        }
    }

    private static long ArchiveTicks(string suffix)
    {
        var end = suffix.IndexOf('-', StringComparison.Ordinal);
        return long.TryParse(end < 0 ? suffix : suffix[..end], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ? ticks : 0;
    }

    private string? QuarantineFingerprint(Guid id)
    {
        try
        {
            if (!Directory.Exists(_usersFolder)) return null;
            var archives = Directory.EnumerateFiles(_usersFolder, id.ToString("N") + ".json.corrupt-*")
                .Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            // A set fingerprint, rather than the newest timestamp, also detects quarantine after a clock correction.
            return archives.Length == 0 ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", archives))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "[Babelfin] Couldn't inspect quarantine archives for person {UserId}", id);
            return null;
        }
    }

    private string? QuarantineAcknowledgement(Guid id)
    {
        var path = FilePath(id) + ".quarantine-ack";
        try
        {
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > 4096) return null;
            return JsonSerializer.Deserialize<string>(File.ReadAllBytes(path), BabelfinJson.Options);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    private bool HasQuarantine(Guid id) => QuarantineFingerprint(id) is { } latest && latest != QuarantineAcknowledgement(id);

    /// <summary>Records that the current recovery archives were dealt with (valid settings exist, or the account was recreated). Archives are kept.</summary>
    private void AcknowledgeQuarantine(Guid id)
    {
        var latest = QuarantineFingerprint(id);
        if (latest is null || latest == QuarantineAcknowledgement(id)) return;
        try { AtomicJsonFile.Write(FilePath(id) + ".quarantine-ack", latest, BabelfinJson.Options); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "[Babelfin] The settings of {UserId} are usable again, but their quarantine acknowledgement could not be saved; recovery archives were retained", id);
        }
    }

}
