using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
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

/// <summary>What Babelfin does with the indices of one PlaybackInfo request.</summary>
public enum PlaybackInfoOutcome
{
    /// <summary>Keep the request as it is (no indices, Babelfin's own indices, or the app's choice trusted).</summary>
    Trust,

    /// <summary>Replace the indices (and, for a single source, the media source id) with Babelfin's choice.</summary>
    Replace,

    /// <summary>Keep the request: it is a manual choice, which is remembered (a change during play once it has settled).</summary>
    Manual,
}

/// <summary>The facts the PlaybackInfo decision table reads.</summary>
/// <param name="HasExplicitIndices">The request carries an audio or a subtitle index.</param>
/// <param name="RepeatDuringPlay">The same session is playing the same item; replace-unless-manual also preserves long pauses.</param>
/// <param name="DiffersFromExpected">The indices differ from the play's expected tracks (only meaningful for a repeat).</param>
/// <param name="DiffersFromServed">Babelfin served this person indices for the item within the served window, and the request's differ.</param>
/// <param name="DiffersFromChoice">The request's indices differ from Babelfin's current choice.</param>
/// <param name="Mode">The app's mode.</param>
/// <param name="AutoplayWindowHit">The same session's previous (other) item stopped within the autoplay window.</param>
/// <param name="RememberPrePlayChoices">Whether this app's differing pre-play picks may be remembered.</param>
/// <param name="FreshServedChoice">A served picker newer than the last stop and at least <see cref="PlaybackInfoFilter.PickerUseTime"/> before the request, with no other item still playing, or a request outside autoplay.</param>
public readonly record struct PlaybackInfoFacts(
    bool HasExplicitIndices,
    bool RepeatDuringPlay,
    bool DiffersFromExpected,
    bool DiffersFromServed,
    bool DiffersFromChoice,
    AppModeKind Mode,
    bool AutoplayWindowHit,
    bool RememberPrePlayChoices = true,
    bool FreshServedChoice = false);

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
public sealed class PlaybackInfoFilter : IAsyncActionFilter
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

    /// <summary>The action's maximum streaming bitrate argument (obsolete in Jellyfin; read when present).</summary>
    internal const string MaxStreamingBitrateArgument = "maxStreamingBitrate";

    /// <summary>The action's direct play argument (obsolete in Jellyfin; read when present).</summary>
    internal const string EnableDirectPlayArgument = "enableDirectPlay";

    /// <summary>Every PlaybackInfoDto property the filter reads for the app's device profile and the request's limits. Unlike
    /// <see cref="DtoPropertyNames"/>, a missing one only turns off (or reduces) preferring tracks the app can play.</summary>
    internal static readonly IReadOnlyList<string> DeviceDtoPropertyNames = new[] { DtoDeviceProfileProperty, DtoMaxStreamingBitrateProperty, DtoEnableDirectPlayProperty };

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

    private sealed class DiscoverySave
    {
        public DateTime At { get; set; }
    }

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

    // A PlaybackInfo request as read (ReadRequest), before any slow lookup. ObservedAudio and ObservedSubtitle are the indices
    // the app asked for, exactly as asked; Entry is the snapshot of the play the request belongs to, when it is this person's.
    private sealed record PlaybackInfoRequest(
        PluginConfiguration Config,
        IDictionary<string, object?> Args,
        object? Dto,
        string? Client,
        string? DeviceId,
        SessionInfo? Session,
        DateTime Now,
        ManualChangeOrder Order,
        PlayRecord? SessionSnapshot,
        PlayRecord? PendingSnapshot,
        PlayRecord? Entry,
        User User,
        BaseItem Item,
        AppModeKind Mode,
        int? ObservedAudio,
        int? ObservedSubtitle,
        string? MediaSourceId);

    // The media source, Babelfin's choice and what it served (LookUpChoice). AskedAudio and AskedSubtitle are the request's
    // indices without the streams left to the video; MediaSourceId is the request's, or the only source's when SetSourceId.
    // SubtitleUnlabelled: the subtitles are left to the video only because nothing but unlabelled tracks could fit (SubtitleLeft is
    // set too); ChoiceSubtitle is then Jellyfin's own default. Served is the picker serve (PickerServe). ChoiceAudio and
    // ChoiceSubtitle are the choice for this app; BaseAudio and BaseSubtitle the choice without its limits, equal to the choice when
    // the app's limits changed nothing.
    private sealed record PlaybackInfoChoice(
        MediaSourceInfo Source,
        string? MediaSourceId,
        bool SetSourceId,
        bool AudioLeft,
        bool SubtitleLeft,
        bool SubtitleUnlabelled,
        int? AskedAudio,
        int? AskedSubtitle,
        int? ChoiceAudio,
        int? ChoiceSubtitle,
        DecisionRecord? Served,
        int? ServedAudio,
        int? ServedSubtitle,
        int? BaseAudio,
        int? BaseSubtitle);

    // The decision (Assess): the indices compared (a repeat's command echoes and subtitle resets left out) and the outcome.
    // EchoAudio and EchoSubtitle: the request repeats the track for this app that an earlier PlaybackInfo of the same play, not
    // yet playing, already received (never a pick in the app's picker, which shows the choice without the app's limits).
    private sealed record PlaybackInfoAssessment(
        int? AskedAudio,
        int? AskedSubtitle,
        bool Repeat,
        bool Switching,
        bool HasExplicit,
        bool DiffersFromChoice,
        PlaybackInfoOutcome Outcome,
        bool EchoAudio,
        bool EchoSubtitle);

    // The device scope one request may keep for its action: opened before the lookup, narrowed to the resolved source, and kept
    // only when the play is registered under a session or device id (Keep); otherwise disposed before the action runs.
    private sealed class DeviceScopeHolder
    {
        internal DeviceProfile? Profile;
        internal PlaybackLimits Limits = PlaybackLimits.None;
        internal PlaybackDevice.Scope? Scope;
        internal bool Keep;
    }

    // What one request registers on its play (Register): its identity and snapshots, the outcome, and each stream's tracks.
    // ExpectedAudioForApp and ExpectedSubtitleForApp: the expected track is the choice for this app, which its limits changed.
    private sealed record PlaybackInfoRegistration(
        SessionInfo? Session,
        string? DeviceId,
        string? Client,
        User User,
        BaseItem Item,
        MediaSourceInfo Source,
        PlayRecord? SessionSnapshot,
        PlayRecord? PendingSnapshot,
        bool Repeat,
        bool Switching,
        PlaybackInfoOutcome Outcome,
        bool Trusted,
        bool ManualAudio,
        bool ManualSubtitle,
        int? ExpectedAudio,
        int? ExpectedSubtitle,
        int? PreviousAudio,
        int? PreviousSubtitle,
        int? ChoiceAudio,
        int? ChoiceSubtitle,
        bool ExpectedAudioForApp,
        bool ExpectedSubtitleForApp,
        bool SubtitleNoCorrection,
        int? ObservedAudio,
        int? ObservedSubtitle,
        DateTime Now,
        ManualChangeOrder Order);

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

    /// <summary>
    /// No indices are trusted. In-play repeats compare with expected indices. An opted-in app's fresh pre-play choice is
    /// remembered before autoplay replacement. Otherwise indices that differ from Babelfin's choice are replaced in
    /// replace-unless-manual mode and, inside the autoplay window, in replace-on-autoplay mode; all others are trusted.
    /// </summary>
    /// <param name="facts">The facts.</param>
    /// <returns>The outcome.</returns>
    public static PlaybackInfoOutcome Decide(PlaybackInfoFacts facts)
    {
        if (!facts.HasExplicitIndices)
        {
            return PlaybackInfoOutcome.Trust;
        }

        if (facts.RepeatDuringPlay)
        {
            return facts.DiffersFromExpected ? PlaybackInfoOutcome.Manual : PlaybackInfoOutcome.Trust;
        }

        if (facts.RememberPrePlayChoices && facts.DiffersFromServed
            && (facts.FreshServedChoice || (!facts.AutoplayWindowHit && facts.DiffersFromChoice)))
        {
            return PlaybackInfoOutcome.Manual;
        }

        if (!facts.DiffersFromChoice)
        {
            return PlaybackInfoOutcome.Trust;
        }

        return facts.Mode == AppModeKind.ReplaceUnlessManual || (facts.Mode == AppModeKind.ReplaceOnAutoplay && facts.AutoplayWindowHit)
            ? PlaybackInfoOutcome.Replace
            : PlaybackInfoOutcome.Trust;
    }

    /// <summary>Whether requested indices differ from a reference choice; only the indices present in the request are compared (a subtitle below 0 is "off").</summary>
    /// <param name="audio">The requested audio index, or null.</param>
    /// <param name="subtitle">The requested subtitle index, or null.</param>
    /// <param name="refAudio">The reference audio index.</param>
    /// <param name="refSubtitle">The reference subtitle index.</param>
    /// <returns>True when they differ.</returns>
    public static bool Differs(int? audio, int? subtitle, int? refAudio, int? refSubtitle)
        => TrackIndices.Differs(audio, subtitle, refAudio, refSubtitle);

    /// <summary>Whether requested indices differ from both of Babelfin's own choices: the one for the app and the one without its limits.
    /// Only the indices present in the request are compared (a subtitle below 0 is "off"); with both choices equal this is
    /// <see cref="Differs"/>.</summary>
    /// <param name="audio">The requested audio index, or null.</param>
    /// <param name="subtitle">The requested subtitle index, or null.</param>
    /// <param name="choiceAudio">The audio index chosen for the app.</param>
    /// <param name="choiceSubtitle">The subtitle index chosen for the app.</param>
    /// <param name="baseAudio">The audio index chosen without the app's limits.</param>
    /// <param name="baseSubtitle">The subtitle index chosen without the app's limits.</param>
    /// <returns>True when a requested stream is neither choice.</returns>
    internal static bool DiffersFromOwn(int? audio, int? subtitle, int? choiceAudio, int? choiceSubtitle, int? baseAudio, int? baseSubtitle)
        => (audio.HasValue && audio != choiceAudio && audio != baseAudio)
            || (subtitle.HasValue && TrackIndices.Sub(subtitle) != TrackIndices.Sub(choiceSubtitle) && TrackIndices.Sub(subtitle) != TrackIndices.Sub(baseSubtitle));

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

    private static T? Get<T>(IDictionary<string, object?> args, string name)
        => args.TryGetValue(name, out var value) && value is T typed ? typed : default;

    // PlaybackInfoDto lives in Jellyfin.Api, which plugins can't reference, so its properties are read by name.
    private static T? GetDtoValue<T>(object? dto, string property)
    {
        var info = dto?.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance);
        return info?.GetValue(dto) is T typed ? typed : default;
    }

    private static void SetDtoValue(object? dto, string property, object? value)
    {
        var info = dto?.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance);
        if (info is not null && info.CanWrite)
        {
            info.SetValue(dto, value);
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

            var choice = LookUpChoice(request);
            if (choice is null)
            {
                return null;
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

    // The profile in the request's body, else the one the app registered with Jellyfin (Jellyfin's own order). Null when there is
    // none or it can't be read: the request is then handled as one without a profile.
    private DeviceProfile? ReadDeviceProfile(ActionExecutingContext context, PlaybackInfoRequest request)
    {
        try
        {
            // The untrimmed claim, as Jellyfin's own lookup uses it.
            return GetDtoValue<DeviceProfile>(request.Dto, DtoDeviceProfileProperty) ?? RegisteredProfile(ClaimsHelper.GetDeviceId(context.HttpContext.User));
        }
        catch (Exception)
        {
            return null;
        }
    }

    // The call into Jellyfin's interface is bound when this method is compiled; kept apart so a member Jellyfin changed throws
    // MissingMethodException at the caller's try instead of failing the method that handles the request.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private DeviceProfile? RegisteredProfile(string? deviceId) => _deviceManager?.GetCapabilities(deviceId)?.DeviceProfile;

    // Jellyfin's own order: the query argument, else the body.
    private static PlaybackLimits ReadLimits(PlaybackInfoRequest request)
        => new(
            (Get<bool?>(request.Args, EnableDirectPlayArgument) ?? GetDtoValue<bool?>(request.Dto, DtoEnableDirectPlayProperty)) == false,
            Get<int?>(request.Args, MaxStreamingBitrateArgument) ?? GetDtoValue<int?>(request.Dto, DtoMaxStreamingBitrateProperty),
            (Get<bool?>(request.Args, "enableDirectStream") ?? GetDtoValue<bool?>(request.Dto, "EnableDirectStream")) == false
                || (Get<bool?>(request.Args, "allowVideoStreamCopy") ?? GetDtoValue<bool?>(request.Dto, "AllowVideoStreamCopy")) == false
                || (Get<bool?>(request.Args, "allowAudioStreamCopy") ?? GetDtoValue<bool?>(request.Dto, "AllowAudioStreamCopy")) == false);

    // Who asks for which item, with the indices it names and the play it belongs to as it stood before any slow lookup.
    private PlaybackInfoRequest? ReadRequest(ActionExecutingContext context)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null || !config.Enabled)
        {
            return null;
        }

        var args = context.ActionArguments;
        if (!args.TryGetValue(ItemIdArgument, out var itemIdValue) || itemIdValue is not Guid itemId || itemId == Guid.Empty)
        {
            return null;
        }

        var principal = context.HttpContext.User;
        var userId = ClaimsHelper.GetUserId(principal);
        if (userId is null)
        {
            return null;
        }

        args.TryGetValue(PlaybackInfoDtoArgument, out var dto);

        // An admin asking on someone else's behalf: Jellyfin answers for that person, so stay out.
        var requestedUser = Get<Guid?>(args, UserIdArgument) ?? GetDtoValue<Guid?>(dto, DtoUserIdProperty);
        if (requestedUser.HasValue && requestedUser.Value != Guid.Empty && requestedUser.Value != userId.Value)
        {
            return null;
        }

        // Snapshot before source/resolver I/O: a request delayed there must not become a
        // newer manual choice merely because it resumes after a progress report.
        var client = ClaimsHelper.GetClient(principal)?.Trim();
        var deviceId = ClaimsHelper.GetDeviceId(principal)?.Trim();
        var session = FindSession(deviceId, client, userId.Value);
        var now = _registry.Now;
        var order = ManualChangeOrder.Next();
        var sessionSnapshot = session is null ? null : _registry.Get(session.Id);
        var pendingSnapshot = string.IsNullOrEmpty(deviceId) ? null : _registry.GetPending(deviceId, client, itemId);
        var entry = session is null ? pendingSnapshot : sessionSnapshot;
        if (entry is not null && entry.UserId != userId.Value) entry = null;

        var user = _userManager.GetUserById(userId.Value);
        if (user is null)
        {
            return null;
        }

        var item = _libraryManager.GetItemById<BaseItem>(itemId, user);
        if (item is null || !TrackChoiceApplier.CanChooseTracks(item))
        {
            return null;
        }

        var mode = AppModeFor(config, client);

        var askedAudio = Get<int?>(args, AudioStreamIndexArgument) ?? GetDtoValue<int?>(dto, DtoAudioStreamIndexProperty);
        var askedSubtitle = Get<int?>(args, SubtitleStreamIndexArgument) ?? GetDtoValue<int?>(dto, DtoSubtitleStreamIndexProperty);
        var mediaSourceId = Get<string>(args, MediaSourceIdArgument);
        if (string.IsNullOrEmpty(mediaSourceId))
        {
            mediaSourceId = GetDtoValue<string>(dto, DtoMediaSourceIdProperty);
        }

        return new PlaybackInfoRequest(
            Config: config,
            Args: args,
            Dto: dto,
            Client: client,
            DeviceId: deviceId,
            Session: session,
            Now: now,
            Order: order,
            SessionSnapshot: sessionSnapshot,
            PendingSnapshot: pendingSnapshot,
            Entry: entry,
            User: user,
            Item: item,
            Mode: mode,
            ObservedAudio: askedAudio,
            ObservedSubtitle: askedSubtitle,
            MediaSourceId: mediaSourceId);
    }

    // The media source the request plays, Babelfin's choice for it, and the indices Babelfin served this person for it.
    private PlaybackInfoChoice? LookUpChoice(PlaybackInfoRequest request)
    {
        var config = request.Config;
        var user = request.User;
        var item = request.Item;
        var askedAudio = request.ObservedAudio;
        var askedSubtitle = request.ObservedSubtitle;
        var mediaSourceId = request.MediaSourceId;

        // This internal lookup changes diagnostic decisions, never the map of actual responses.
        IReadOnlyList<MediaSourceInfo>? sources;
        try
        {
            sources = StaticSources(item, user);
        }
        catch (Exception ex) when (ex is MissingMethodException || ex is MissingMemberException || ex is TypeLoadException)
        {
            // Jellyfin changed the member: no sources, so the request is left unchanged, as for any failed lookup.
            if (Interlocked.Exchange(ref _staticSourcesChangedWarned, 1) == 0)
            {
                _logger.LogWarning(ex, "[Babelfin] Jellyfin changed IMediaSourceManager.GetStaticMediaSources; PlaybackInfo requests are left unchanged until Babelfin is updated");
            }

            return null;
        }

        if (sources is null || sources.Count == 0)
        {
            return null;
        }

        var setSourceId = false;
        if (string.IsNullOrEmpty(mediaSourceId) && sources.Count == 1)
        {
            mediaSourceId = sources[0].Id;
            setSourceId = true;
        }

        var source = string.IsNullOrEmpty(mediaSourceId)
            ? null
            : sources.FirstOrDefault(s => string.Equals(s.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase));
        if (source is null)
        {
            _logger.LogDebug("[Babelfin] PlaybackInfo for {Item}: no single media source to choose for; request left unchanged", item.Name);
            return null;
        }

        // The decision made for this very source object: another app's request may have recorded one under the same key since.
        var decision = (_stats.DecisionFor(source) ?? _stats.GetDecision(user.Id, item.Id, source.Id))?.Decision;
        if (decision is null)
        {
            // Babelfin had nothing to say for this person or item: Jellyfin's behaviour stands.
            return null;
        }

        // A track left to the video (Babelfin set nothing for it) belongs to the app and Jellyfin: it is never compared, replaced,
        // expected after start, remembered as a manual change or written in compatibility mode.
        var audioLeft = decision.AudioIndex is null;
        var subtitleLeft = decision.SubtitleIndex is null;
        // Subtitles left only because nothing but tracks without a language could fit: still never compared, replaced, corrected or
        // written in compatibility mode, but Jellyfin's own default (or off) is the play's choice, so a change during play is remembered.
        var subtitleUnlabelled = subtitleLeft && decision.SubtitleLeftUnlabelled;
        if (audioLeft)
        {
            askedAudio = null;
        }

        if (subtitleLeft)
        {
            askedSubtitle = null;
        }

        // Babelfin's choice: what the wrapper wrote into the source (in a dry run, the planned decision).
        int? choiceAudio = audioLeft ? null : config.DryRun ? decision.AudioIndex ?? source.DefaultAudioStreamIndex : source.DefaultAudioStreamIndex;
        int? choiceSubtitle = subtitleUnlabelled
            ? (config.DryRun ? decision.JellyfinSubtitleIndex ?? source.DefaultSubtitleStreamIndex : source.DefaultSubtitleStreamIndex) ?? -1
            : subtitleLeft ? null : config.DryRun ? decision.SubtitleIndex ?? source.DefaultSubtitleStreamIndex : source.DefaultSubtitleStreamIndex;

        // The choice without the app's limits (the one item pages show); the same as the choice when the app's limits changed nothing.
        // Which tracks are left to the video is the same in both.
        int? baseAudio = audioLeft ? null : decision.DeviceChanged ? decision.BaseAudioIndex : choiceAudio;
        int? baseSubtitle = subtitleLeft ? choiceSubtitle : decision.DeviceChanged ? decision.BaseSubtitleIndex : choiceSubtitle;

        var windowStart = request.Now.AddMinutes(-Math.Max(0, config.ServedWindowMinutes));
        var served = _stats.GetServed(user.Id, item.Id, source.Id, request.DeviceId, request.Client);
        if (served is not null && served.At < windowStart)
        {
            served = null;
        }

        served = PickerServe(served, request.Now, windowStart);

        int? servedAudio = null, servedSubtitle = null;
        if (served is not null)
        {
            var applied = served.Outcome == DecisionOutcome.Applied && served.Decision is not null;
            servedAudio = applied ? served.Decision!.AudioIndex ?? served.JellyfinAudioIndex : served.JellyfinAudioIndex;
            servedSubtitle = applied ? served.Decision!.SubtitleIndex ?? served.JellyfinSubtitleIndex : served.JellyfinSubtitleIndex;
        }

        return new PlaybackInfoChoice(
            Source: source,
            MediaSourceId: mediaSourceId,
            SetSourceId: setSourceId,
            AudioLeft: audioLeft,
            SubtitleLeft: subtitleLeft,
            SubtitleUnlabelled: subtitleUnlabelled,
            AskedAudio: askedAudio,
            AskedSubtitle: askedSubtitle,
            ChoiceAudio: choiceAudio,
            ChoiceSubtitle: choiceSubtitle,
            Served: served,
            ServedAudio: servedAudio,
            ServedSubtitle: servedSubtitle,
            BaseAudio: baseAudio,
            BaseSubtitle: baseSubtitle);
    }

    // The facts of the decision table and its outcome. A repeat's command echoes and audio-driven subtitle resets are left out
    // of the compared indices (checked on a private copy of the snapshot, so neither the snapshot nor the registry's entry changes).
    private static PlaybackInfoAssessment Assess(PlaybackInfoRequest request, PlaybackInfoChoice choice)
    {
        var config = request.Config;
        var entry = request.Entry;
        var item = request.Item;
        var now = request.Now;
        var askedAudio = choice.AskedAudio;
        var askedSubtitle = choice.AskedSubtitle;

        var repeat = IsRepeat(entry, item.Id, request.Mode, now);
        var sameSource = entry?.MediaSourceId is null || string.Equals(entry.MediaSourceId, choice.Source.Id, StringComparison.OrdinalIgnoreCase);
        if (repeat && sameSource)
        {
            // Exclude command echoes and audio-driven subtitle resets from memory comparisons,
            // while leaving the app's actual request untouched. A different stream can still be manual.
            var probe = entry!.Clone();
            probe.ObserveAudio(request.ObservedAudio, now);
            if (probe.IsAudioCommandEcho(askedAudio, now)) askedAudio = null;
            if (probe.IsSubtitleCommandEcho(askedSubtitle, now) || probe.IsSubtitleReset(askedSubtitle, now)) askedSubtitle = null;
        }

        // Moving to the next item: the previous one stopped within the window, or the session is still playing another item
        // (jellyfin-web asks for the next item's playback info before its "stopped" report for the previous one arrives).
        var switching = IsActivePlay(entry, now) && entry!.ItemId is { } playingItem && playingItem != Guid.Empty && playingItem != item.Id;
        var autoplay = switching
            || (entry?.LastStoppedItemId is { } stoppedItem && stoppedItem != item.Id
                && entry.LastStoppedAt is { } stoppedAt && stoppedAt >= now.AddSeconds(-Math.Max(0, config.AutoplayWindowSeconds)));

        // A stream naming the track for this app that an earlier PlaybackInfo of this same play (not yet playing) received and
        // registered: the app repeats what it was given, never a pick in its picker (the picker shows the choice without the app's limits).
        // It is judged by what the play was given (its expected track, registered as the choice for the app), not only by this request's
        // own verdict: a retry without direct play, after the app failed to play that track, has the choice without the app's limits as
        // its own choice.
        // A play prepared while the session moved on from another item waits apart from the session until its start report, so a retry
        // that comes after the previous item's stop but before that report finds it there. It is read only during that move: a
        // preparation left behind by an autoplay that never started is not read later.
        var prepared = IsPrepared(entry, item.Id, choice.Source.Id) ? entry
            : autoplay && request.PendingSnapshot is { } pendingPlay && pendingPlay.UserId == request.User.Id
                && IsPrepared(pendingPlay, item.Id, choice.Source.Id) ? pendingPlay : null;
        var echoAudio = prepared is not null && askedAudio.HasValue && askedAudio == prepared.ExpectedAudio
            && prepared.ExpectedAudio == prepared.ChoiceAudio
            && ((choice.BaseAudio != choice.ChoiceAudio && askedAudio == choice.ChoiceAudio) || prepared.ExpectedAudioForApp);
        var echoSubtitle = prepared is not null && askedSubtitle.HasValue && prepared.ExpectedSubtitle.HasValue
            && TrackIndices.Sub(askedSubtitle) == TrackIndices.Sub(prepared.ExpectedSubtitle)
            && TrackIndices.Sub(prepared.ExpectedSubtitle) == TrackIndices.Sub(prepared.ChoiceSubtitle)
            && ((TrackIndices.Sub(choice.BaseSubtitle) != TrackIndices.Sub(choice.ChoiceSubtitle)
                    && TrackIndices.Sub(askedSubtitle) == TrackIndices.Sub(choice.ChoiceSubtitle))
                || prepared.ExpectedSubtitleForApp);

        var hasExplicit = askedAudio.HasValue || askedSubtitle.HasValue;
        // A stream naming either of Babelfin's own choices (for this app, or without its limits) is Babelfin's, and so is an echo.
        var differsFromChoice = DiffersFromOwn(echoAudio ? null : askedAudio, echoSubtitle ? null : askedSubtitle,
            choice.ChoiceAudio, choice.ChoiceSubtitle, choice.BaseAudio, choice.BaseSubtitle);
        var facts = new PlaybackInfoFacts(
            hasExplicit,
            repeat,
            repeat && entry!.HasExpected && Differs(askedAudio, askedSubtitle, entry.ExpectedAudio, entry.ExpectedSubtitle),
            choice.Served is not null && Differs(echoAudio ? null : askedAudio, echoSubtitle ? null : askedSubtitle, choice.ServedAudio, choice.ServedSubtitle),
            differsFromChoice,
            request.Mode,
            autoplay,
            config.RemembersPrePlayChoices(request.Client),
            IsFreshPrePlayChoice(choice.Served, entry, autoplay, now, switching));
        var outcome = Decide(facts);

        return new PlaybackInfoAssessment(
            AskedAudio: askedAudio,
            AskedSubtitle: askedSubtitle,
            Repeat: repeat,
            Switching: switching,
            HasExplicit: hasExplicit,
            DiffersFromChoice: differsFromChoice,
            Outcome: outcome,
            EchoAudio: echoAudio,
            EchoSubtitle: echoSubtitle);
    }

    // Logs the outcome, works out the play's expected tracks and any manual change, registers the play (replacing the request's
    // indices when the play accepts it), then remembers a pre-play manual choice and writes compatibility mode's selection. Sets
    // holder.Keep when the action may decide with the app's device profile.
    private void ApplyOutcome(PlaybackInfoRequest request, PlaybackInfoChoice choice, PlaybackInfoAssessment assessment, DeviceScopeHolder holder)
    {
        var config = request.Config;
        var user = request.User;
        var item = request.Item;
        var client = request.Client;
        var mode = request.Mode;
        var entry = request.Entry;
        var mediaSourceId = choice.MediaSourceId;
        var choiceAudio = choice.ChoiceAudio;
        var choiceSubtitle = choice.ChoiceSubtitle;
        var askedAudio = assessment.AskedAudio;
        var askedSubtitle = assessment.AskedSubtitle;
        var repeat = assessment.Repeat;
        var outcome = assessment.Outcome;

        if (config.DryRun)
        {
            // Nothing is written in a dry run: the action's decisions only feed the dry-run log, which then shows the app's tracks.
            holder.Keep = true;
            if (choice.BaseAudio == choiceAudio && choice.BaseSubtitle == choiceSubtitle)
            {
                _logger.LogInformation(
                    "[Babelfin] Dry run: PlaybackInfo for {Item} from {Client} ({Mode}): asked {OldAudio}/{OldSubtitle}, Babelfin {NewAudio}/{NewSubtitle} → would {Outcome}, mediaSourceId {Id}",
                    item.Name,
                    client,
                    mode,
                    request.ObservedAudio,
                    request.ObservedSubtitle,
                    choiceAudio,
                    choiceSubtitle,
                    outcome,
                    mediaSourceId);
                return;
            }

            // The manual streams a pre-play pick would have (see below): each named stream that is no echo and differs from the
            // picker's track, or from Babelfin's choice without a picker. A repeat is never rewritten, so its streams don't matter here.
            var pickerAudio = choice.Served is not null ? choice.ServedAudio : choiceAudio;
            var pickerSubtitle = choice.Served is not null ? choice.ServedSubtitle : choiceSubtitle;
            var (wouldRewriteAudio, wouldRewriteSubtitle) = Rewrites(choice, assessment,
                askedAudio.HasValue && !assessment.EchoAudio && askedAudio != pickerAudio,
                askedSubtitle.HasValue && !assessment.EchoSubtitle && (!pickerSubtitle.HasValue || TrackIndices.Sub(askedSubtitle) != TrackIndices.Sub(pickerSubtitle)));
            _logger.LogInformation(
                "[Babelfin] Dry run: PlaybackInfo for {Item} from {Client} ({Mode}): asked {OldAudio}/{OldSubtitle}, Babelfin {NewAudio}/{NewSubtitle} for this app ({FreeAudio}/{FreeSubtitle} without its limits) → would {Outcome}{Rewrite}, mediaSourceId {Id}",
                item.Name,
                client,
                mode,
                request.ObservedAudio,
                request.ObservedSubtitle,
                choiceAudio,
                choiceSubtitle,
                choice.BaseAudio,
                choice.BaseSubtitle,
                outcome,
                wouldRewriteAudio || wouldRewriteSubtitle ? ", asking for the tracks this app can play" : string.Empty,
                mediaSourceId);
            return;
        }

        int? expectedAudio, expectedSubtitle;
        if (outcome == PlaybackInfoOutcome.Replace)
        {
            // An echoed stream keeps the track the play was given (the request names it); only the other stream is replaced.
            expectedAudio = assessment.EchoAudio ? askedAudio : choiceAudio;
            expectedSubtitle = assessment.EchoSubtitle ? askedSubtitle : choiceSubtitle;
            // The replacement itself is logged once the play accepted the request (after Register).
            _logger.LogDebug(
                "[Babelfin] PlaybackInfo for {Item} from {Client} ({Mode}): Babelfin's {NewAudio}/{NewSubtitle} differs from the request's {OldAudio}/{OldSubtitle}",
                item.Name,
                client,
                mode,
                expectedAudio,
                expectedSubtitle,
                askedAudio,
                askedSubtitle);
        }
        else
        {
            expectedAudio = choice.AudioLeft ? null : askedAudio ?? (repeat ? entry!.ExpectedAudio : choiceAudio);
            expectedSubtitle = choice.SubtitleLeft && !choice.SubtitleUnlabelled ? null : askedSubtitle ?? (repeat ? entry!.ExpectedSubtitle : choiceSubtitle);
        }

        var trusted = outcome != PlaybackInfoOutcome.Replace && assessment.HasExplicit && assessment.DiffersFromChoice;
        var manualAudio = false;
        var manualSubtitle = false;
        int? previousAudio = null, previousSubtitle = null;
        if (outcome == PlaybackInfoOutcome.Manual)
        {
            // A stream the request didn't name didn't change.
            previousAudio = askedAudio is null ? expectedAudio : repeat ? entry!.ExpectedAudio : choice.Served is not null ? choice.ServedAudio : choiceAudio;
            previousSubtitle = askedSubtitle is null ? expectedSubtitle : repeat ? entry!.ExpectedSubtitle : choice.Served is not null ? choice.ServedSubtitle : choiceSubtitle;
            if (repeat)
            {
                _logger.LogInformation(
                    "[Babelfin] PlaybackInfo for {Item} from {Client}: a manual choice during play ({Audio}/{Subtitle}, was {OldAudio}/{OldSubtitle}); trusted, and remembered if it stays selected for {Seconds} s",
                    item.Name,
                    client,
                    expectedAudio,
                    expectedSubtitle,
                    previousAudio,
                    previousSubtitle,
                    PlaybackMonitor.SettlePeriod.TotalSeconds);
            }
            else
            {
                _logger.LogInformation(
                    "[Babelfin] PlaybackInfo for {Item} from {Client}: a manual choice ({Audio}/{Subtitle}, was {OldAudio}/{OldSubtitle}); trusted and remembered",
                    item.Name,
                    client,
                    expectedAudio,
                    expectedSubtitle,
                    previousAudio,
                    previousSubtitle);
            }

            // A stream repeating what an earlier response gave this app is no pick, even next to a stream changed by hand.
            manualAudio = askedAudio.HasValue && !assessment.EchoAudio && expectedAudio.HasValue && expectedAudio != previousAudio;
            manualSubtitle = askedSubtitle.HasValue && !assessment.EchoSubtitle && expectedSubtitle.HasValue
                && (!previousSubtitle.HasValue || TrackIndices.Sub(expectedSubtitle) != TrackIndices.Sub(previousSubtitle));
        }

        // A stream naming the choice without the app's limits (the picker's track) is asked for as the track this app can play.
        var (rewriteAudio, rewriteSubtitle) = Rewrites(choice, assessment, manualAudio, manualSubtitle);
        if (rewriteAudio)
        {
            expectedAudio = choiceAudio;
        }

        if (rewriteSubtitle)
        {
            expectedSubtitle = choiceSubtitle;
        }

        // A request with a rewritten stream is logged and entered once the play accepted it (after Register), so both show the track
        // the app was actually sent.
        var keptEntry = outcome == PlaybackInfoOutcome.Trust && trusted && !repeat;
        if (keptEntry && !rewriteAudio && !rewriteSubtitle)
        {
            _logger.LogInformation("[Babelfin] PlaybackInfo for {Item} from {Client} ({Mode}): the app's own choice {Audio}/{Subtitle} is kept", item.Name, client, mode, askedAudio, askedSubtitle);
            // Subtitles left to the video are Jellyfin's, not Babelfin's choice.
            AddTrustedEntry(user, item, client, askedAudio, askedSubtitle, choiceAudio, choice.SubtitleLeft ? null : choiceSubtitle);
        }

        var registration = new PlaybackInfoRegistration(
            Session: request.Session,
            DeviceId: request.DeviceId,
            Client: client,
            User: user,
            Item: item,
            Source: choice.Source,
            SessionSnapshot: request.SessionSnapshot,
            PendingSnapshot: request.PendingSnapshot,
            Repeat: repeat,
            Switching: assessment.Switching,
            Outcome: outcome,
            Trusted: trusted,
            ManualAudio: manualAudio,
            ManualSubtitle: manualSubtitle,
            ExpectedAudio: expectedAudio,
            ExpectedSubtitle: expectedSubtitle,
            PreviousAudio: previousAudio,
            PreviousSubtitle: previousSubtitle,
            ChoiceAudio: choiceAudio,
            ChoiceSubtitle: choiceSubtitle,
            // The play remembers that its expected track is the one chosen for this app, so a later request of the play naming it is
            // judged by what the play was given (Assess).
            ExpectedAudioForApp: choice.BaseAudio != choiceAudio && expectedAudio.HasValue && expectedAudio == choiceAudio,
            ExpectedSubtitleForApp: TrackIndices.Sub(choice.BaseSubtitle) != TrackIndices.Sub(choiceSubtitle)
                && expectedSubtitle.HasValue && TrackIndices.Sub(expectedSubtitle) == TrackIndices.Sub(choiceSubtitle),
            SubtitleNoCorrection: choice.SubtitleUnlabelled,
            ObservedAudio: request.ObservedAudio,
            ObservedSubtitle: request.ObservedSubtitle,
            Now: request.Now,
            Order: request.Order);

        // The action decides with the app's profile only for a play registered under a session or device id: the play then expects
        // the app's tracks. Set before Register, so a failure in its callback after those were written still keeps the device.
        holder.Keep = request.Session is not null || !string.IsNullOrEmpty(request.DeviceId);
        var accepted = Register(registration,
            (audio, subtitle) =>
            {
                if (outcome == PlaybackInfoOutcome.Replace)
                    Replace(request.Args, request.Dto, choice.Source, audio && subtitle && choice.SetSourceId ? mediaSourceId : null,
                        !choice.AudioLeft && audio && !assessment.EchoAudio, !choice.SubtitleLeft && subtitle && !assessment.EchoSubtitle);
                else if (rewriteAudio || rewriteSubtitle)
                    Replace(request.Args, request.Dto, choice.Source, audio && subtitle && choice.SetSourceId ? mediaSourceId : null, rewriteAudio && audio, rewriteSubtitle && subtitle);
            });
        holder.Keep &= accepted.Registered;

        if (keptEntry && (rewriteAudio || rewriteSubtitle))
        {
            // A rewritten stream is the track it became only when the play accepted that stream; otherwise the app plays what it named.
            var keptAudio = rewriteAudio && accepted.Audio ? choiceAudio : askedAudio;
            var keptSubtitle = rewriteSubtitle && accepted.Subtitle ? choiceSubtitle : askedSubtitle;
            _logger.LogInformation("[Babelfin] PlaybackInfo for {Item} from {Client} ({Mode}): the app's own choice {Audio}/{Subtitle} is kept", item.Name, client, mode, keptAudio, keptSubtitle);
            AddTrustedEntry(user, item, client, keptAudio, keptSubtitle, choiceAudio, choice.SubtitleLeft ? null : choiceSubtitle);
        }

        if (!accepted.Registered)
        {
            _logger.LogDebug(
                "[Babelfin] PlaybackInfo for {Item} from {Client}: the session's play changed during the request; request left unchanged ({Outcome} not applied)",
                item.Name,
                client,
                outcome);
        }
        else if (outcome == PlaybackInfoOutcome.Replace && (accepted.Audio || accepted.Subtitle))
        {
            _logger.LogInformation(
                "[Babelfin] PlaybackInfo for {Item} from {Client} ({Mode}): audio {OldAudio}→{NewAudio}, subs {OldSubtitle}→{NewSubtitle}, mediaSourceId {Id}",
                item.Name,
                client,
                mode,
                askedAudio,
                expectedAudio,
                askedSubtitle,
                choice.SubtitleLeft ? null : expectedSubtitle,
                mediaSourceId);
        }
        else if ((rewriteAudio && accepted.Audio) || (rewriteSubtitle && accepted.Subtitle))
        {
            _logger.LogInformation(
                "[Babelfin] PlaybackInfo for {Item} from {Client} ({Mode}): audio {OldAudio}→{NewAudio}, subs {OldSubtitle}→{NewSubtitle}, a track this app can play without converting",
                item.Name,
                client,
                mode,
                askedAudio,
                rewriteAudio && accepted.Audio ? choiceAudio : askedAudio,
                askedSubtitle,
                rewriteSubtitle && accepted.Subtitle ? choiceSubtitle : askedSubtitle);
        }

        // A change during play is held on the play until it settles (Register); a pre-play choice is remembered now.
        if (outcome == PlaybackInfoOutcome.Manual && !repeat && ((manualAudio && accepted.Audio) || (manualSubtitle && accepted.Subtitle)))
        {
            _recorder.Record(user, item, choice.Source,
                manualAudio && accepted.Audio ? expectedAudio : previousAudio,
                manualSubtitle && accepted.Subtitle ? expectedSubtitle : previousSubtitle,
                previousAudio, previousSubtitle, client, request.Order);
        }

        // Jellyfin clears a remembered index on every progress report while the person's own "remember selections" flag for that
        // stream is off, so such a write is pointless: that stream gets no value (left alone), and with both flags off nothing is written.
        // Subtitles left to the video are never written.
        if (config.CompatibilityMode && accepted.Audio && accepted.Subtitle
            && (user.RememberAudioSelections || user.RememberSubtitleSelections))
        {
            // Jellyfin remembers one selection per person and item, for every app: a stream whose value came from Babelfin's choice is
            // written as the choice without the app's limits; a stream the request named (a pick by hand) stays as named.
            var fromChoiceAudio = (outcome == PlaybackInfoOutcome.Replace || askedAudio is null || rewriteAudio || assessment.EchoAudio)
                && !(outcome == PlaybackInfoOutcome.Manual && manualAudio);
            var fromChoiceSubtitle = (outcome == PlaybackInfoOutcome.Replace || askedSubtitle is null || rewriteSubtitle || assessment.EchoSubtitle)
                && !(outcome == PlaybackInfoOutcome.Manual && manualSubtitle);
            // An echoed stream is the track an earlier request of this play received as the choice for the app, even where this
            // request's own choice is the one without the app's limits.
            var compatAudio = fromChoiceAudio && (assessment.EchoAudio || (choice.BaseAudio != choiceAudio && expectedAudio == choiceAudio))
                ? choice.BaseAudio
                : expectedAudio;
            var compatSubtitle = fromChoiceSubtitle && (assessment.EchoSubtitle || (TrackIndices.Sub(choice.BaseSubtitle) != TrackIndices.Sub(choiceSubtitle)
                    && expectedSubtitle.HasValue && TrackIndices.Sub(expectedSubtitle) == TrackIndices.Sub(choiceSubtitle)))
                ? choice.BaseSubtitle
                : expectedSubtitle;
            WriteCompatibility(user, item,
                user.RememberAudioSelections ? compatAudio : null,
                user.RememberSubtitleSelections && !choice.SubtitleLeft ? compatSubtitle : null);
        }
    }

    // The rewrite rule, per stream: outside a repeat and a replacement, a stream naming the choice without the app's limits, where
    // the app's limits changed it, is asked for as the choice for this app, unless a pre-play pick changed that stream by hand.
    private static (bool Audio, bool Subtitle) Rewrites(PlaybackInfoChoice choice, PlaybackInfoAssessment assessment, bool manualAudio, bool manualSubtitle)
    {
        if (assessment.Repeat || assessment.Outcome == PlaybackInfoOutcome.Replace)
        {
            return (false, false);
        }

        var manual = assessment.Outcome == PlaybackInfoOutcome.Manual;
        var audio = assessment.AskedAudio.HasValue && assessment.AskedAudio == choice.BaseAudio && choice.BaseAudio != choice.ChoiceAudio
            && !(manual && manualAudio);
        var subtitle = assessment.AskedSubtitle.HasValue && TrackIndices.Sub(assessment.AskedSubtitle) == TrackIndices.Sub(choice.BaseSubtitle)
            && TrackIndices.Sub(choice.BaseSubtitle) != TrackIndices.Sub(choice.ChoiceSubtitle) && !(manual && manualSubtitle);
        return (audio, subtitle);
    }

    private static bool IsNewer(ManualChangeOrder order, ManualChangeOrder? previous) =>
        previous is { } value && order.Epoch == value.Epoch && order.Sequence > value.Sequence;

    private (bool Registered, bool Audio, bool Subtitle) Register(PlaybackInfoRegistration info, Action<bool, bool> applyRequest)
    {
        var pending = info.Session is null || info.Switching;
        var snapshot = pending ? info.PendingSnapshot : info.SessionSnapshot;
        var acceptAudio = true;
        var acceptSubtitle = true;
        void Apply(PlayRecord r)
        {
            var supersededSnapshot = snapshot is not null && r.PlayId != snapshot.PlayId;
            if (snapshot is not null && !supersededSnapshot)
            {
                if (r.PlayId != snapshot.PlayId || r.UserId != snapshot.UserId || r.ItemId != snapshot.ItemId
                    || (snapshot.MediaSourceId is not null && !string.Equals(r.MediaSourceId, snapshot.MediaSourceId, StringComparison.OrdinalIgnoreCase)))
                {
                    acceptAudio = false;
                    acceptSubtitle = false;
                    return;
                }
                acceptAudio = info.Outcome == PlaybackInfoOutcome.Manual && info.ManualAudio && r.ManualAudioOrder is not null
                    ? IsNewer(info.Order, r.ManualAudioOrder)
                    : r.ManualAudioRevision == snapshot.ManualAudioRevision;
                acceptSubtitle = info.Outcome == PlaybackInfoOutcome.Manual && info.ManualSubtitle && r.ManualSubtitleOrder is not null
                    ? IsNewer(info.Order, r.ManualSubtitleOrder)
                    : r.ManualSubtitleRevision == snapshot.ManualSubtitleRevision;
            }
            var sourceChanged = r.MediaSourceId is not null && !string.Equals(r.MediaSourceId, info.Source.Id, StringComparison.OrdinalIgnoreCase);
            if ((!info.Repeat && !r.Playing && !((snapshot is null || supersededSnapshot) && r.PreparationOrder is not null)) || sourceChanged)
            {
                r.ResetPlay();
            }

            r.ExpireCommands(info.Now);
            if (info.Repeat && !sourceChanged)
            {
                if (acceptAudio) r.ObserveAudio(info.ObservedAudio, info.Now);
                // A PlaybackInfo echo acknowledges that stream once. Advance the report baseline
                // too, so its following progress report cannot turn the same echo into memory.
                if (acceptAudio && r.IsAudioCommandEcho(info.ObservedAudio, info.Now))
                {
                    r.ClearAudioCommand();
                    r.LastReportedAudio = info.ObservedAudio;
                }
                if (acceptSubtitle && r.IsSubtitleCommandEcho(info.ObservedSubtitle, info.Now))
                {
                    r.ClearSubtitleCommand();
                    r.LastReportedSubtitle = info.ObservedSubtitle;
                }
            }

            r.ItemId = info.Item.Id;
            r.ItemName = info.Item.Name;
            r.UserId = info.User.Id;
            r.Client = info.Client ?? r.Client;
            r.DeviceId = info.DeviceId ?? r.DeviceId;
            r.DeviceName = info.Session?.DeviceName ?? r.DeviceName;
            if (info.Session is not null) r.SessionToken = PlayRegistry.SessionToken(info.Session);
            r.MediaSourceId = info.Source.Id;
            // The numbering the app plays with is fixed by the play's first PlaybackInfo: a later one during the same play keeps it,
            // so a rescan that renumbers the streams mid-play cannot change what a settled change describes.
            if (r.Streams?.IsFor(info.Source.Id) != true) r.Streams = PlayStreams.Of(info.Source);
            r.HasExpected = true;
            r.ChoiceLookupPending = false;
            if (acceptAudio)
            {
                r.ExpectedAudio = info.ExpectedAudio;
                r.ChoiceAudio = info.ChoiceAudio;
                r.ExpectedAudioForApp = info.ExpectedAudioForApp;
            }
            if (acceptSubtitle)
            {
                r.ExpectedSubtitle = info.ExpectedSubtitle;
                r.ChoiceSubtitle = info.ChoiceSubtitle;
                r.ExpectedSubtitleForApp = info.ExpectedSubtitleForApp;
                r.SubtitleNoCorrection = info.SubtitleNoCorrection;
            }
            r.Trusted |= info.Trusted;
            if (info.Outcome == PlaybackInfoOutcome.Manual && ((info.ManualAudio && acceptAudio) || (info.ManualSubtitle && acceptSubtitle)))
            {
                r.ManualChanged = true;
                // Explicit PlaybackInfo picks and progress-report picks retire the same
                // per-stream startup acknowledgement. Leave the other stream untouched.
                // A change during play is held until it settles; a pre-play choice, remembered at once, replaces a held one.
                if (info.ManualAudio && acceptAudio)
                {
                    r.ReportChoiceAudio = info.ChoiceAudio;
                    r.ManualAudioChanged = true;
                    r.ManualAudioRevision++;
                    r.ManualAudioOrder = info.Order;
                    if (info.Repeat) r.HoldAudioChange(info.ExpectedAudio, info.PreviousAudio, info.Now, info.Order);
                    else r.PendingAudio = null;
                }
                if (info.ManualSubtitle && acceptSubtitle)
                {
                    r.ReportChoiceSubtitle = TrackIndices.SubOrNull(info.ChoiceSubtitle);
                    r.ManualSubtitleChanged = true;
                    r.ManualSubtitleRevision++;
                    r.ManualSubtitleOrder = info.Order;
                    r.LastSubtitleChangedAt = info.Now;
                    if (info.Repeat) r.HoldSubtitleChange(info.ExpectedSubtitle, info.PreviousSubtitle, info.Now, info.Order);
                    else r.PendingSubtitle = null;
                }
                if (info.Repeat)
                {
                    // The progress reports that follow show the new tracks: not a second manual change.
                    if (info.ManualAudio && acceptAudio) r.LastReportedAudio = info.ExpectedAudio;
                    if (info.ManualSubtitle && acceptSubtitle) r.LastReportedSubtitle = info.ExpectedSubtitle;
                    r.LastProgressAt = info.Now;
                }
            }
            applyRequest(acceptAudio, acceptSubtitle);
        }

        if (info.Session is not null || !string.IsNullOrEmpty(info.DeviceId))
        {
            if (!_registry.TryUpdatePlaybackInfo(info.Session?.Id, info.DeviceId, info.Client, info.Item.Id, info.User.Id, info.SessionSnapshot, info.PendingSnapshot, pending, info.Source.Id, info.Order, Apply, info.Repeat))
                return (false, false, false);
        }
        else
        {
            // Without a session or device there is no tracked identity to compare.
            applyRequest(true, true);
        }
        return (true, acceptAudio, acceptSubtitle);
    }

    // The call into Jellyfin's interface is bound when this method is compiled; kept apart so a member Jellyfin changed throws
    // MissingMethodException at the caller's try instead of failing the method that handles the request.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private IReadOnlyList<MediaSourceInfo>? StaticSources(BaseItem item, User user)
        => _mediaSourceManager.GetStaticMediaSources(item, true, user);

    private void Replace(IDictionary<string, object?> args, object? dto, MediaSourceInfo source, string? setSourceId, bool audio, bool subtitle)
    {
        if (setSourceId is not null)
        {
            args[MediaSourceIdArgument] = setSourceId;
            SetDtoValue(dto, DtoMediaSourceIdProperty, setSourceId);
        }

        if (audio && source.DefaultAudioStreamIndex.HasValue)
        {
            args[AudioStreamIndexArgument] = source.DefaultAudioStreamIndex;
            SetDtoValue(dto, DtoAudioStreamIndexProperty, source.DefaultAudioStreamIndex);
        }

        if (subtitle && source.DefaultSubtitleStreamIndex.HasValue)
        {
            args[SubtitleStreamIndexArgument] = source.DefaultSubtitleStreamIndex;
            SetDtoValue(dto, DtoSubtitleStreamIndexProperty, source.DefaultSubtitleStreamIndex);
        }
    }

    private SessionInfo? FindSession(string? deviceId, string? client, Guid userId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return null;
        }

        foreach (var session in _sessionManager.Sessions ?? Enumerable.Empty<SessionInfo>())
        {
            if (session is not null
                && !string.IsNullOrEmpty(session.Id)
                && string.Equals(session.DeviceId, deviceId, StringComparison.Ordinal)
                && (string.IsNullOrEmpty(client) || string.Equals(session.Client, client, StringComparison.OrdinalIgnoreCase))
                && (session.UserId == userId || session.UserId == Guid.Empty))
            {
                return session;
            }
        }

        return null;
    }

    /// <summary>Whether a play has actually started and still has a recent server-received progress report.</summary>
    /// <param name="entry">The session's play.</param>
    /// <param name="now">Current server time.</param>
    /// <returns>True only for a reported, recent play; preparing PlaybackInfo is not playback.</returns>
    public static bool IsActivePlay(PlayRecord? entry, DateTime now)
        => entry is { Playing: true, StartedAt: { } started, LastProgressAt: { } progress }
            && started <= progress && progress <= now && progress >= now - RepeatWindow;

    /// <summary>A paused play remains a repeat in replace-unless-manual mode, even after the progress window.</summary>
    public static bool IsRepeat(PlayRecord? entry, Guid itemId, AppModeKind mode, DateTime now)
        => entry is not null && entry.Playing && entry.ItemId == itemId
            && ((mode == AppModeKind.ReplaceUnlessManual && entry.StartedAt.HasValue) || entry.LastProgressAt >= now - RepeatWindow);

    // A play an earlier PlaybackInfo registered for this item and source that has not started playing.
    private static bool IsPrepared(PlayRecord? play, Guid itemId, string sourceId)
        => play is { HasExpected: true, Playing: false } && play.ItemId == itemId
            && (play.MediaSourceId is null || string.Equals(play.MediaSourceId, sourceId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a served picker belongs to the new choice rather than the preceding autoplay transition: during autoplay, the item was
    /// served after the last stop and at least <see cref="PickerUseTime"/> before <paramref name="now"/>, by the latest or the previous serve.</summary>
    public static bool IsFreshPrePlayChoice(DecisionRecord? served, PlayRecord? entry, bool autoplay, DateTime now, bool switching = false)
        // While another item still plays, its last stop belongs to an older transition. A response may just be a prefetch.
        => served is not null && !switching && (!autoplay
            || (entry?.LastStoppedAt is { } lastStop && (UsableAfter(served.At, lastStop, now) || UsableAfter(served.PreviousServedAt, lastStop, now))));

    /// <summary>The serve a pre-play picker was filled from. A serve younger than <see cref="PickerUseTime"/> at the request is the app's
    /// fetch right before PlaybackInfo (jellyfin-web always makes one), which shows Babelfin's current choice, never what the page's
    /// picker showed: the serve before it is the picker. With no earlier serve inside the served window there is no picker evidence.</summary>
    /// <param name="served">The newest serve within the served window, or null.</param>
    /// <param name="now">The time of the request (UTC).</param>
    /// <param name="windowStart">The start of the served window (UTC).</param>
    /// <returns>The picker serve, or null when there is none.</returns>
    public static DecisionRecord? PickerServe(DecisionRecord? served, DateTime now, DateTime windowStart)
    {
        if (served is null || served.At <= now - PickerUseTime)
        {
            return served;
        }

        return served.PreviousServedAt is { } previous && previous >= windowStart
            ? new DecisionRecord(previous, served.PreviousServedAudio, served.PreviousServedSubtitle, null, DecisionOutcome.PassedThrough)
            : null;
    }

    private static bool UsableAfter(DateTime? servedAt, DateTime lastStop, DateTime now)
        => servedAt > lastStop && servedAt <= now - PickerUseTime;

    private AppModeKind AppModeFor(PluginConfiguration config, string? client)
    {
        client = client?.Trim();
        if (string.IsNullOrEmpty(client) || client.Length > SettingsValidator.MaxClientLength)
        {
            return config.UnknownAppMode;
        }

        var configLock = Plugin.Instance?.ConfigLock ?? FallbackConfigLock;
        if (config.ConfigVersion > PluginConfiguration.CurrentVersion)
        {
            // A future schema is read-only until an explicit admin save, including discovery metadata.
            lock (configLock)
            {
                return config.FindAppMode(client)?.Mode ?? config.UnknownAppMode;
            }
        }

        lock (configLock)
        {
            var now = _registry.Now;
            if (!SeenMarks.TryGetValue(client, out var marked) || marked < now - SeenInterval)
            {
                foreach (var key in SeenMarks.Where(p => p.Value < now - SeenInterval).Select(p => p.Key).ToList())
                {
                    SeenMarks.TryRemove(key, out _);
                }

                while (SeenMarks.Count >= SettingsValidator.MaxAppModes)
                {
                    SeenMarks.TryRemove(SeenMarks.MinBy(p => p.Value).Key, out _);
                }

                SeenMarks[client] = now;
                try
                {
                    var save = DiscoverySaves.GetValue(config, _ => new DiscoverySave());
                    if (config.NoteAppSeen(client, now) && now - save.At >= SeenInterval)
                    {
                        // Client names are untrusted: bound writes across names, including failed attempts.
                        save.At = now;
                        // Discovery metadata must not invalidate decision caches or raise ConfigurationChanged.
                        Plugin.Instance?.SaveConfiguration();
                    }
                }
                catch (Exception ex)
                {
                    SeenMarks.TryRemove(client, out _);
                    _logger.LogWarning(ex, "[Babelfin] Couldn't save when the app {Client} was last seen", client);
                }
            }

            return config.FindAppMode(client)?.Mode ?? config.UnknownAppMode;
        }
    }

    private void AddTrustedEntry(User user, BaseItem item, string? client, int? audio, int? subtitle, int? choiceAudio, int? choiceSubtitle)
    {
        try
        {
            var details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AudioIndex"] = audio?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                ["SubtitleIndex"] = subtitle?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                ["BabelfinAudioIndex"] = choiceAudio?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                ["BabelfinSubtitleIndex"] = choiceSubtitle?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            };
            if (!string.IsNullOrWhiteSpace(client))
            {
                details["Client"] = client;
            }

            var app = string.IsNullOrWhiteSpace(client) ? "the app" : client;
            _activity.Add(new ActivityEntry(_registry.Now, ActivityKinds.ManualTrusted, user.Id, item.Id, "Kept the tracks " + app + " asked for on " + item.Name, details));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Babelfin] Couldn't write an activity entry");
        }
    }

    private void WriteCompatibility(User user, BaseItem item, int? audio, int? subtitle)
    {
        var compatibility = _compatibility;
        var logger = _logger;

        // The background write outlives the request and decides nothing: it never sees the request's device.
        using var suppressed = PlaybackDevice.Suppress();
        _ = Task.Run(async () =>
        {
            try
            {
                await compatibility.WriteAsync(user, item, audio, subtitle, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[Babelfin] Compatibility mode couldn't write the remembered selection for {Item}", item.Name);
            }
        });
    }
}
