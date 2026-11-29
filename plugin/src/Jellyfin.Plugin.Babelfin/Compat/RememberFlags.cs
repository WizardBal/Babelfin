using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Storage;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Compat;

/// <summary>
/// The person's "let Babelfin handle next-episode tracks" switch (on by default): turns off their Jellyfin
/// "remember audio selections" and "remember subtitle selections" (shown in Jellyfin as "Set audio track based on previous item" and
/// "Set subtitle track based on previous item"), keeping the old values in <see cref="PersonSettings.JellyfinChanges"/>,
/// and writes them back when the switch goes off, Babelfin is disabled for the person or the server, or the plugin is uninstalled.
/// </summary>
/// <remarks>
/// Behavior:
/// <list type="bullet">
/// <item>The old values are saved in the person's document before Jellyfin is changed, so a crash in between never loses them. When
/// <see cref="PersonSettings.JellyfinChanges"/> already exists (applied before), the stored values are kept: they are the person's own,
/// not Babelfin's "off".</item>
/// <item>Jellyfin returns detached copies of a user and an update overwrites every setting, so each call reads the person again inside the lock
/// (<see cref="IUserManager.GetUserById"/>) and records, compares and writes from that copy; a person who no longer exists is left alone.</item>
/// <item>Jellyfin is changed through <see cref="IUserManager.UpdateConfigurationAsync"/> with the configuration Jellyfin itself maps for the person
/// (<see cref="BuildConfiguration"/>), so only the two flags change, including settings a later Jellyfin adds. When both flags are already what
/// Babelfin wants, Jellyfin is not called.</item>
/// <item>A restore only ever turns a flag on: the value written is the current value or the recorded one, so a setting the person turned on in
/// Jellyfin since is never switched off. The record is then cleared. If Jellyfin can't be updated the record is kept, so a later restore (or the
/// uninstall) tries again.</item>
/// <item><see cref="RestoreAllAsync"/> closes admission to flag writes and leaves every person's
/// <see cref="PersonSettings.HandleNextEpisode"/> as stored, for uninstall and temporary disable alike, so a reinstall or a re-enable
/// resumes each person's saved preference. It also restores people whose damaged settings were set aside, from the record salvaged from
/// their recovery archive (<see cref="IPersonRecordSalvage"/>); that record stays in the archive.</item>
/// <item><see cref="ApplyAsync"/> and <see cref="RestoreAsync"/> report whether Jellyfin now holds what Babelfin intends (or nothing was needed):
/// false when Jellyfin's update failed, writes are stopped or the call was cancelled.</item>
/// <item>Each change is an activity entry (<c>jellyfin-setting-changed</c> / <c>restored</c>) for the person. Calls are serialised; nothing throws.</item>
/// </list>
/// </remarks>
public sealed class RememberFlags : IRememberFlags, IDisposable
{
    private readonly IUserManager _userManager;
    private readonly IPersonStore _store;
    private readonly IActivityLog _activity;
    private readonly ILogger<RememberFlags> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _writesStopped;

    /// <summary>Initializes a new instance of the <see cref="RememberFlags"/> class.</summary>
    /// <param name="userManager">Jellyfin's user manager.</param>
    /// <param name="store">The per-person store.</param>
    /// <param name="activity">Babelfin's activity log.</param>
    /// <param name="logger">Logger.</param>
    public RememberFlags(IUserManager userManager, IPersonStore store, IActivityLog activity, ILogger<RememberFlags> logger)
    {
        _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    private enum RestoreOutcome
    {
        NothingRecorded,
        Restored,
        Failed,
    }

    /// <summary>
    /// Builds a Jellyfin user configuration from Jellyfin's own mapping of the person (<see cref="IUserManager.GetUserDto"/>, the configuration
    /// Jellyfin sends to the apps) with only the two remember flags replaced, so every other setting, including any a later Jellyfin adds,
    /// goes back unchanged.
    /// </summary>
    /// <param name="userManager">Jellyfin's user manager.</param>
    /// <param name="user">The person, as just read from Jellyfin.</param>
    /// <param name="rememberAudio">The "remember audio selections" value to set.</param>
    /// <param name="rememberSubtitles">The "remember subtitle selections" value to set.</param>
    /// <returns>The configuration.</returns>
    /// <exception cref="InvalidOperationException">Jellyfin returned no configuration for the person.</exception>
    public static UserConfiguration BuildConfiguration(IUserManager userManager, User user, bool rememberAudio, bool rememberSubtitles)
    {
        ArgumentNullException.ThrowIfNull(userManager);
        ArgumentNullException.ThrowIfNull(user);
        var config = userManager.GetUserDto(user)?.Configuration
            ?? throw new InvalidOperationException("Jellyfin returned no configuration for " + user.Username);
        config.RememberAudioSelections = rememberAudio;
        config.RememberSubtitleSelections = rememberSubtitles;
        // The mapping shows the server's first cast receiver when the person has none, and an update would store it: keep the person's own value.
        config.CastReceiverId = user.CastReceiverId;
        return config;
    }

    /// <inheritdoc />
    public async Task<bool> ApplyAsync(User user, CancellationToken cancellationToken)
    {
        if (user is null)
        {
            return true;
        }

        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        try
        {
            if (Volatile.Read(ref _writesStopped) != 0) return false;

            // The caller's copy may predate another change: record, compare and write from the person as Jellyfin holds them now.
            var fresh = _userManager.GetUserById(user.Id);
            if (fresh is null)
            {
                _logger.LogInformation("[Babelfin] {User} no longer exists in Jellyfin; their remember flags were left as they are", user.Username);
                return true;
            }

            var hasDocument = false;
            var shouldApply = false;
            _store.Update(fresh.Id, current =>
            {
                hasDocument = current is not null;
                if (current is null || !current.Enabled || !current.HandleNextEpisode || Plugin.Instance?.Configuration.Enabled == false)
                {
                    return null;
                }

                // A queued request must use the latest switch, particularly after shutdown restoration turned it off.
                shouldApply = true;
                if (current.JellyfinChanges is not null) return null;
                var doc = current.Clone();
                doc.JellyfinChanges = new JellyfinChanges
                {
                    RememberAudioSelections = fresh.RememberAudioSelections,
                    RememberSubtitleSelections = fresh.RememberSubtitleSelections,
                    ChangedAt = DateTime.UtcNow,
                };
                return doc;
            });
            if (!hasDocument)
            {
                _logger.LogWarning("[Babelfin] {User} has no Babelfin settings; their Jellyfin remember flags were left as they are", fresh.Username);
                return true;
            }

            if (!shouldApply) return true;
            if (!fresh.RememberAudioSelections && !fresh.RememberSubtitleSelections)
            {
                _logger.LogInformation("[Babelfin] {User}'s Jellyfin remember flags are already off", fresh.Username);
                return true;
            }

            var before = (Audio: fresh.RememberAudioSelections, Subtitles: fresh.RememberSubtitleSelections);
            await _userManager.UpdateConfigurationAsync(fresh.Id, BuildConfiguration(_userManager, fresh, false, false)).ConfigureAwait(false);
            _logger.LogInformation("[Babelfin] Turned off Jellyfin's remember flags for {User} (they were audio {Audio}, subtitles {Subtitles})", fresh.Username, before.Audio, before.Subtitles);
            _activity.Add(new ActivityEntry(
                DateTime.UtcNow,
                ActivityKinds.JellyfinSettingChanged,
                fresh.Id,
                null,
                "Babelfin turned off Jellyfin's \"Set audio track based on previous item\" and \"Set subtitle track based on previous item\" for you, so Babelfin's choices apply to every episode",
                new Dictionary<string, string>
                {
                    ["rememberAudioSelections"] = Format(before.Audio),
                    ["rememberSubtitleSelections"] = Format(before.Subtitles),
                }));
            return true;
        }
        catch (OperationCanceledException)
        {
            // Nothing more to do; the record (if written) lets a later restore put things back.
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Babelfin] Couldn't turn off Jellyfin's remember flags for {User}", user.Username);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> RestoreAsync(User user, CancellationToken cancellationToken)
    {
        if (user is null)
        {
            return true;
        }

        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        try
        {
            return await RestoreCoreAsync(user.Id, null).ConfigureAwait(false) != RestoreOutcome.Failed;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void StopWrites() => Interlocked.Exchange(ref _writesStopped, 1);

    /// <inheritdoc />
    public async Task RestoreAllAsync(CancellationToken cancellationToken)
    {
        StopWrites();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var count = 0;
            foreach (var id in PersonStoreInventory.KnownIds(_store))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning("[Babelfin] Restoring Jellyfin's remember flags was stopped before every person was done");
                    break;
                }

                JellyfinChanges? salvaged = null;
                var doc = _store.TryGet(id);
                if (doc is null)
                {
                    // Damaged settings that were set aside: their record survives only in the recovery archive.
                    if (_store is not IPersonRecordSalvage salvage || salvage.TrySalvageRecord(id) is not { } record)
                    {
                        continue;
                    }

                    salvaged = record;
                }
                else if (doc.JellyfinChanges is null)
                {
                    continue;
                }

                if (await RestoreCoreAsync(id, salvaged).ConfigureAwait(false) == RestoreOutcome.Restored)
                {
                    count++;
                }
            }

            _logger.LogInformation("[Babelfin] Restored Jellyfin's remember flags for {Count} person(s)", count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Babelfin] Couldn't restore every person's Jellyfin remember flags");
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string Format(bool value) => value.ToString(CultureInfo.InvariantCulture).ToLowerInvariant();

    /// <summary>Restores one person's flags from their stored record, or from <paramref name="salvaged"/> (read from a recovery archive, where it stays).</summary>
    private async Task<RestoreOutcome> RestoreCoreAsync(Guid userId, JellyfinChanges? salvaged)
    {
        var name = userId.ToString("N", CultureInfo.InvariantCulture);
        try
        {
            // The caller's copy may predate an apply that committed since: compare and write from the person as Jellyfin holds them now.
            var user = _userManager.GetUserById(userId);
            if (user is null)
            {
                return RestoreOutcome.NothingRecorded;
            }

            name = user.Username;
            var changes = salvaged ?? _store.TryGet(userId)?.JellyfinChanges;
            if (changes is null)
            {
                return RestoreOutcome.NothingRecorded;
            }

            // Babelfin only ever turns these settings off, so one that is on now was turned on by someone else: a restore never turns one off.
            var audio = user.RememberAudioSelections || changes.RememberAudioSelections == true;
            var subtitles = user.RememberSubtitleSelections || changes.RememberSubtitleSelections == true;
            var restored = false;
            if (audio != user.RememberAudioSelections || subtitles != user.RememberSubtitleSelections)
            {
                await _userManager.UpdateConfigurationAsync(user.Id, BuildConfiguration(_userManager, user, audio, subtitles)).ConfigureAwait(false);
                restored = true;
            }

            _logger.LogInformation(
                "[Babelfin] Restored Jellyfin's remember flags for {User} (audio {Audio}, subtitles {Subtitles}){Source}",
                user.Username,
                audio,
                subtitles,
                salvaged is null ? string.Empty : " from the record kept in their damaged settings' recovery archive");
            _activity.Add(new ActivityEntry(
                DateTime.UtcNow,
                ActivityKinds.Restored,
                user.Id,
                null,
                "Babelfin put back your Jellyfin \"Set audio track based on previous item\" and \"Set subtitle track based on previous item\" settings",
                new Dictionary<string, string>
                {
                    ["rememberAudioSelections"] = Format(audio),
                    ["rememberSubtitleSelections"] = Format(subtitles),
                    ["changed"] = Format(restored),
                }));

            if (salvaged is null)
            {
                _store.Update(user.Id, current =>
                {
                    if (current is null)
                    {
                        return null;
                    }

                    var latest = current.JellyfinChanges;
                    if (latest is not null && (latest.ChangedAt != changes.ChangedAt
                        || latest.RememberAudioSelections != changes.RememberAudioSelections
                        || latest.RememberSubtitleSelections != changes.RememberSubtitleSelections))
                    {
                        // Another writer installed a new recovery record while Jellyfin was being updated.
                        return null;
                    }

                    var doc = current.Clone();
                    doc.JellyfinChanges = null;
                    return doc;
                });
            }

            return RestoreOutcome.Restored;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Babelfin] Couldn't restore Jellyfin's remember flags for {User}; the record is kept for a later try", name);
            return RestoreOutcome.Failed;
        }
    }
}
