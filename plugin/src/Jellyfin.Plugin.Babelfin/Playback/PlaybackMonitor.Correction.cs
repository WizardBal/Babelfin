using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Playback;

public sealed partial class PlaybackMonitor
{
    private void SendCorrection(SessionInfo session, Guid userId, BaseItem item, PlayRecord entry, ReportPlan plan)
    {
        if (plan.SendAudio is { } audio)
        {
            _ = SendAsync(session.Id, userId, GeneralCommandType.SetAudioStreamIndex, audio, item.Name);
        }

        if (plan.SendSubtitle is { } subtitle)
        {
            _ = SendAsync(session.Id, userId, GeneralCommandType.SetSubtitleStreamIndex, subtitle, item.Name);
        }

        try
        {
            var details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ReportedAudioIndex"] = entry.LastReportedAudio?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                ["ReportedSubtitleIndex"] = entry.LastReportedSubtitle?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            };
            if (plan.SendAudio.HasValue)
            {
                details["AudioIndex"] = plan.SendAudio.Value.ToString(CultureInfo.InvariantCulture);
            }

            if (plan.SendSubtitle.HasValue)
            {
                details["SubtitleIndex"] = plan.SendSubtitle.Value.ToString(CultureInfo.InvariantCulture);
            }

            if (!string.IsNullOrWhiteSpace(session.Client))
            {
                details["Client"] = session.Client;
            }

            var app = string.IsNullOrWhiteSpace(session.Client) ? "the app" : session.Client;
            _activity.Add(new ActivityEntry(_registry.Now, ActivityKinds.CorrectionSent, userId, item.Id, "Switched " + item.Name + " to the chosen tracks in " + app, details));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Babelfin] Couldn't write an activity entry");
        }

        _logger.LogInformation(
            "[Babelfin] {Client} started {Item} with {Audio}/{Subtitle}; asked it to switch to {NewAudio}/{NewSubtitle}",
            session.Client,
            item.Name,
            entry.LastReportedAudio,
            entry.LastReportedSubtitle,
            plan.SendAudio,
            plan.SendSubtitle);
    }

    private async Task SendAsync(string sessionId, Guid userId, GeneralCommandType type, int index, string? itemName)
    {
        try
        {
            var command = new GeneralCommand
            {
                Name = type,
                ControllingUserId = userId,
                Arguments = { ["Index"] = index.ToString(CultureInfo.InvariantCulture) },
            };
            await _sessionManager.SendGeneralCommand(sessionId, sessionId, command, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Babelfin] Couldn't send {Command} for {Item}", type, itemName);
        }
    }

    // Never throws: it runs before a report's own work (a play replaced without a stop), so a failure to remember the previous
    // play must not leave the next one untracked.
    private void RememberSettled(SettledChange change, User? user, BaseItem? item)
    {
        try
        {
            RememberSettledCore(change, user, item);
        }
        catch (Exception ex)
        {
            var name = item is not null && item.Id == change.ItemId ? item.Name : change.ItemId?.ToString("N");
            _logger.LogWarning(ex, "[Babelfin] Couldn't remember a track change on {Item}", name);
        }
    }

    private void RememberSettledCore(SettledChange change, User? user, BaseItem? item)
    {
        user = user?.Id == change.UserId ? user : _userManager.GetUserById(change.UserId);
        item = item is not null && item.Id == change.ItemId ? item : change.ItemId is { } itemId ? _libraryManager.GetItemById(itemId) : null;
        if (user is null || item is null)
        {
            _logger.LogDebug("[Babelfin] A settled track change has no person or item any more; not remembered");
            return;
        }

        var source = Source(user, item, change.MediaSourceId);
        if (source is null)
        {
            _logger.LogDebug("[Babelfin] A track change on {Item} has no single media source to describe; not remembered", item.Name);
            return;
        }

        // The app keeps the numbering the play started with: a rescan since then (an external subtitle added) renumbered the
        // source's streams, so the indices are described against the play's snapshot of them when there is one.
        var streams = change.Streams is { } snapshot && snapshot.IsFor(source.Id) ? snapshot : null;
        if (streams is not null && streams.Fingerprint != PlayStreams.FingerprintOf(source))
        {
            _logger.LogDebug("[Babelfin] The streams of {Item} were renumbered during play; the track change is described as the play numbered them", item.Name);
        }

        // Each stream keeps the order in which its own change was observed.
        if (change.Audio is { } together && change.Subtitle is { } alongside && together.Order == alongside.Order)
        {
            _recorder.Record(user, item, source, together.Index, alongside.Index, together.Previous, alongside.Previous, change.Client, together.Order, streams);
            return;
        }

        if (change.Audio is { } audio)
        {
            _recorder.Record(user, item, source, audio.Index, null, audio.Previous, null, change.Client, audio.Order, streams);
        }

        if (change.Subtitle is { } subtitle)
        {
            _recorder.Record(user, item, source, null, subtitle.Index, null, subtitle.Previous, change.Client, subtitle.Order, streams);
        }
    }

}
