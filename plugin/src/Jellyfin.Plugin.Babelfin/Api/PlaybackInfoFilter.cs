using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Playback;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Api;

/// <summary>
/// Handles <c>POST /Items/{itemId}/PlaybackInfo</c>: records the play's expected tracks, tells a manual
/// choice from an app's own copy of the last episode's tracks, replaces the indices by the app's mode, remembers manual choices
/// and, in compatibility mode, writes the choice into Jellyfin's remembered selection. Never throws and never blocks the request.
/// </summary>
/// <remarks>
/// Behavior:
/// <list type="bullet">
/// <item>"Served" means media sources included in a successful response for this person, item and source. Internal lookups and
/// simulator results never populate that map; entries expire after 30 minutes. A request is compared with the picker serve
/// (<see cref="PickerServe"/>): a serve younger than <see cref="PickerUseTime"/> is the app's fetch right before PlaybackInfo, so the
/// serve before it counts, and with none there is no picker evidence (never a remembered pre-play choice).</item>
/// <item>A repeat during play is considered first. Apps opted into pre-play memory may preserve a fresh served-picker change
/// before autoplay replacement; during autoplay a picker counts as fresh only when served after the previous item stopped and at
/// least <see cref="PickerUseTime"/> before the request. Other apps only remember changes made during play.</item>
/// <item>The autoplay window counts only when the stopped item is another item (resuming the same item is not autoplay). A request
/// for another item while the session still plays one counts too: jellyfin-web asks for the next item before its stop report lands.</item>
/// <item>In replace-on-autoplay mode, every index inside the autoplay window that differs from Babelfin's choice is replaced, even one
/// naming a track of the same language and kind: the app copies the previous item's track by position, codec or language, which is
/// never a person's choice. A person's picks reach the next item through the changes Babelfin remembered for their memory scope.</item>
/// <item>A manual change during play (a repeat) updates the play's expected tracks at once and is held on the play: the
/// <see cref="PlaybackMonitor"/> remembers it once it has stayed selected for <see cref="PlaybackMonitor.SettlePeriod"/>. A manual
/// pre-play choice is remembered at once.</item>
/// <item>A request that names only one of the two indices is compared on that one; the other stays Babelfin's.</item>
/// <item>No session yet and no device id: the play is not registered (nothing to key it by); everything else still applies.</item>
/// <item>Babelfin had nothing to say (plugin or person switched off, nothing decided): the filter stays out entirely.</item>
/// <item>The per-app row of an unknown client is added once per client per process (with the configured mode for unknown apps);
/// Seen/LastSeen updates are saved at most once an hour across all clients, without raising the configuration event.</item>
/// <item>An app's own choice kept in Trust mode (indices differing from Babelfin's) gets a <see cref="ActivityKinds.ManualTrusted"/>
/// activity entry once per play.</item>
/// <item>With the server's PreferPlayableTracks on, the app's device profile (in the request's body, or the one it registered with
/// Jellyfin) can make Babelfin's choice a track this app plays without converting, next to the choice without its limits that item
/// pages show. A request naming either is Babelfin's own, and so is one that, before the play starts, names the app's track an earlier
/// request of the play received (whatever its own profile says); one naming the choice without the app's limits is asked for as the app's
/// track; compatibility mode writes the choice without the app's limits for a stream that came from Babelfin's choice. The action
/// decides with the profile only for a play registered under a session or device id.</item>
/// </list>
/// </remarks>
public sealed partial class PlaybackInfoFilter : IAsyncActionFilter
{
    /// <summary>A request within this long of the play's last progress report is a repeat during play.</summary>
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(2);

    /// <summary>During autoplay a served picker supports a fresh pre-play choice only when it was served after the previous item stopped
    /// and at least this long before the request: jellyfin-web fetches the next item immediately before an autoplay PlaybackInfo
    /// whose indices are ranked from the previous item's tracks.</summary>
    public static readonly TimeSpan PickerUseTime = TimeSpan.FromSeconds(5);

    // Jellyfin's names this filter relies on. They are read by name (Jellyfin.Api can't be referenced), so the startup contract
    // probe checks the same constants against the running server.

    /// <summary>The controller of Jellyfin's PlaybackInfo action (MediaInfoController).</summary>
    internal const string MediaInfoControllerName = "MediaInfo";

    /// <summary>Jellyfin's action for <c>POST /Items/{itemId}/PlaybackInfo</c>.</summary>
    internal const string PostedPlaybackInfoActionName = "GetPostedPlaybackInfo";

    /// <summary>The action's item id argument.</summary>
    internal const string ItemIdArgument = "itemId";

    /// <summary>The action's user id argument.</summary>
    internal const string UserIdArgument = "userId";

    /// <summary>The action's audio index argument.</summary>
    internal const string AudioStreamIndexArgument = "audioStreamIndex";

    /// <summary>The action's subtitle index argument.</summary>
    internal const string SubtitleStreamIndexArgument = "subtitleStreamIndex";

    /// <summary>The action's media source id argument.</summary>
    internal const string MediaSourceIdArgument = "mediaSourceId";

    /// <summary>The action's request body argument (Jellyfin's PlaybackInfoDto).</summary>
    internal const string PlaybackInfoDtoArgument = "playbackInfoDto";

    /// <summary>PlaybackInfoDto's user id property.</summary>
    internal const string DtoUserIdProperty = "UserId";

    /// <summary>PlaybackInfoDto's audio index property.</summary>
    internal const string DtoAudioStreamIndexProperty = "AudioStreamIndex";

    /// <summary>PlaybackInfoDto's subtitle index property.</summary>
    internal const string DtoSubtitleStreamIndexProperty = "SubtitleStreamIndex";

    /// <summary>PlaybackInfoDto's media source id property.</summary>
    internal const string DtoMediaSourceIdProperty = "MediaSourceId";

    /// <summary>PlaybackInfoDto's device profile property.</summary>
    internal const string DtoDeviceProfileProperty = "DeviceProfile";

    /// <summary>PlaybackInfoDto's maximum streaming bitrate property.</summary>
    internal const string DtoMaxStreamingBitrateProperty = "MaxStreamingBitrate";

    /// <summary>PlaybackInfoDto's direct play property.</summary>
    internal const string DtoEnableDirectPlayProperty = "EnableDirectPlay";

    /// <summary>PlaybackInfoDto's direct stream property.</summary>
    internal const string DtoEnableDirectStreamProperty = "EnableDirectStream";

    /// <summary>PlaybackInfoDto's allow video stream copy property.</summary>
    internal const string DtoAllowVideoStreamCopyProperty = "AllowVideoStreamCopy";

    /// <summary>PlaybackInfoDto's allow audio stream copy property.</summary>
    internal const string DtoAllowAudioStreamCopyProperty = "AllowAudioStreamCopy";

    /// <summary>The action's maximum streaming bitrate argument (obsolete in Jellyfin; read when present).</summary>
    internal const string MaxStreamingBitrateArgument = "maxStreamingBitrate";

    /// <summary>The action's direct play argument (obsolete in Jellyfin; read when present).</summary>
    internal const string EnableDirectPlayArgument = "enableDirectPlay";

    /// <summary>The action's direct stream argument (obsolete in Jellyfin; read when present).</summary>
    internal const string EnableDirectStreamArgument = "enableDirectStream";

    /// <summary>The action's allow video stream copy argument (obsolete in Jellyfin; read when present).</summary>
    internal const string AllowVideoStreamCopyArgument = "allowVideoStreamCopy";

    /// <summary>The action's allow audio stream copy argument (obsolete in Jellyfin; read when present).</summary>
    internal const string AllowAudioStreamCopyArgument = "allowAudioStreamCopy";

    /// <summary>Every PlaybackInfoDto property the filter reads for the app's device profile and the request's limits. Unlike
    /// <see cref="DtoPropertyNames"/>, a missing one only turns off (or reduces) preferring tracks the app can play.</summary>
    internal static readonly IReadOnlyList<string> DeviceDtoPropertyNames = new[]
    {
        DtoDeviceProfileProperty, DtoMaxStreamingBitrateProperty, DtoEnableDirectPlayProperty,
        DtoEnableDirectStreamProperty, DtoAllowVideoStreamCopyProperty, DtoAllowAudioStreamCopyProperty,
    };

    /// <summary>Every action argument the filter reads or writes.</summary>
    internal static readonly IReadOnlyList<string> ActionArgumentNames = new[]
    {
        ItemIdArgument, UserIdArgument, AudioStreamIndexArgument, SubtitleStreamIndexArgument, MediaSourceIdArgument, PlaybackInfoDtoArgument,
    };

    /// <summary>Every PlaybackInfoDto property the filter reads or writes.</summary>
    internal static readonly IReadOnlyList<string> DtoPropertyNames = new[]
    {
        DtoUserIdProperty, DtoAudioStreamIndexProperty, DtoSubtitleStreamIndexProperty, DtoMediaSourceIdProperty,
    };

    private static readonly TimeSpan SeenInterval = TimeSpan.FromHours(1);
    private static int _staticSourcesChangedWarned;
    private static readonly ConcurrentDictionary<string, DateTime> SeenMarks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object FallbackConfigLock = new();
    private static readonly ConditionalWeakTable<PluginConfiguration, DiscoverySave> DiscoverySaves = new();

    /// <summary>
    /// Exists for tests only: forgets the process-wide state this filter keeps between requests (the per-app "seen" marks, the
    /// discovery save times and the once-only changed-member warning), so one test's requests can't change what the next one sees.
    /// The server never calls it.
    /// </summary>
    internal static void ResetForTests()
    {
        SeenMarks.Clear();
        DiscoverySaves.Clear();
        Interlocked.Exchange(ref _staticSourcesChangedWarned, 0);
    }

    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly DecoratorStats _stats;
    private readonly PlayRegistry _registry;
    private readonly TrackChangeRecorder _recorder;
    private readonly ISessionManager _sessionManager;
    private readonly IActivityLog _activity;
    private readonly ICompatibilityWriter _compatibility;
    private readonly ILogger<PlaybackInfoFilter> _logger;
    private readonly IDeviceManager? _deviceManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlaybackInfoFilter"/> class.
    /// </summary>
    /// <param name="userManager">User manager.</param>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="mediaSourceManager">Media source manager (Babelfin's decorator when wrapped).</param>
    /// <param name="stats">Babelfin's counters and recent decisions (the "served" indices).</param>
    /// <param name="registry">The play registry.</param>
    /// <param name="recorder">Remembers manual choices.</param>
    /// <param name="sessionManager">Jellyfin's sessions (to find the requesting app's session).</param>
    /// <param name="activity">Babelfin's activity log.</param>
    /// <param name="compatibility">Compatibility mode's writer.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="deviceManager">Jellyfin's device manager (the profile an app registered), or null when none is registered: optional,
    /// so a server without it still gets the filter.</param>
    public PlaybackInfoFilter(
        IUserManager userManager,
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSourceManager,
        DecoratorStats stats,
        PlayRegistry registry,
        TrackChangeRecorder recorder,
        ISessionManager sessionManager,
        IActivityLog activity,
        ICompatibilityWriter compatibility,
        ILogger<PlaybackInfoFilter> logger,
        IDeviceManager? deviceManager = null)
    {
        _userManager = userManager;
        _libraryManager = libraryManager;
        _mediaSourceManager = mediaSourceManager;
        _stats = stats;
        _registry = registry;
        _recorder = recorder;
        _sessionManager = sessionManager;
        _activity = activity;
        _compatibility = compatibility;
        _logger = logger;
        _deviceManager = deviceManager;
    }

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        // The scopes are set in this flow (here and in the synchronous Handle), so the action, which MVC runs inline in it, sees them;
        // both end with the request.
        PlaybackDevice.Scope? playback = null, device = null;
        var holder = new DeviceScopeHolder();
        try
        {
            if (context.ActionDescriptor is ControllerActionDescriptor action
                && action.ActionName == PostedPlaybackInfoActionName
                && action.ControllerName == MediaInfoControllerName)
            {
                if (Plugin.Instance?.Configuration is { PreferPlayableTracks: true })
                {
                    // A playback request: today's decisions unless a device profile applies.
                    playback = PlaybackDevice.Open(null, PlaybackLimits.None, null, null);
                }

                device = Handle(context, holder);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Babelfin] Couldn't handle a PlaybackInfo request; the app's request is used unchanged");

            // A failure after the play was registered keeps the device for the action: the play expects the app's tracks.
            device = holder.Keep ? holder.Scope : null;
        }

        try
        {
            await next().ConfigureAwait(false);
        }
        finally
        {
            device?.Dispose();
            playback?.Dispose();
        }
    }

    // Read the request, look up Babelfin's choice and what it served, decide, then apply the outcome. Each step that can find
    // nothing to do returns null, and the request is left unchanged. With the app's device profile (sent or registered), the lookup
    // and, when the play is registered, the action decide for that app: the returned scope stays open until the action has run.
    private PlaybackDevice.Scope? Handle(ActionExecutingContext context, DeviceScopeHolder holder)
    {
        var request = ReadRequest(context);
        if (request is null)
        {
            return null;
        }

        try
        {
            if (request.Config.PreferPlayableTracks && ReadDeviceProfile(context, request) is { } profile)
            {
                holder.Profile = profile;
                holder.Limits = ReadLimits(request);
                holder.Scope = PlaybackDevice.Open(profile, holder.Limits, request.Item.Id, request.MediaSourceId);
            }

            var choice = LookUpChoice(request, out var keepDeviceForMultiSource);
            if (choice is null)
            {
                holder.Keep = keepDeviceForMultiSource && holder.Scope is not null;
                return holder.Keep ? holder.Scope : null;
            }

            if (holder.Scope is not null && choice.SetSourceId)
            {
                // Narrowed to the one source the filter resolved: a source added later in the action is decided without the device.
                holder.Scope.Dispose();
                holder.Scope = PlaybackDevice.Open(holder.Profile, holder.Limits, request.Item.Id, choice.MediaSourceId);
            }

            var assessment = Assess(request, choice);
            ApplyOutcome(request, choice, assessment, holder);
            return holder.Keep ? holder.Scope : null;
        }
        finally
        {
            if (!holder.Keep)
            {
                holder.Scope?.Dispose();
            }
        }
    }

}
