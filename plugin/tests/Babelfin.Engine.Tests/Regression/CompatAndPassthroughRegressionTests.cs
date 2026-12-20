using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Babelfin;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Compat;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Playback;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Storage;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// Regression tests protecting RememberFlags and CompatibilityWriter restore/undo on disable/uninstall (R5),
/// and MediaSourceManager wrapping plus PlaybackInfoFilter pass-through when disabled, neutral, dry-run, or ineligible (R6).
/// </summary>
[Collection(ProcessGlobalsCollection.Name)]
public sealed class CompatAndPassthroughRegressionTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 11, 20, 15, 0, 0, DateTimeKind.Utc);
    private readonly LocalStorageTestHost _host = new();

    public void Dispose() => _host.Dispose();

    private sealed class CompatHarness
    {
        internal readonly Dictionary<Guid, User> Users = new();
        internal readonly Dictionary<Guid, BaseItem> Items = new();
        internal readonly Dictionary<(Guid UserId, Guid ItemId), UserItemData> UserData = new();
        internal readonly FakePersonStore Store = new();
        internal readonly ListActivityLog Activity = new();
        internal readonly IUserManager UserManager;
        internal readonly ILibraryManager LibraryManager;
        internal readonly IUserDataManager UserDataManager;
        internal readonly RememberFlags Flags;
        internal readonly CompatibilityWriter Writer;
        internal Action<Guid, Guid, UserItemData>? OnSaveUserData;

        internal CompatHarness(string folder)
        {
            UserManager = CallProxy.Create<IUserManager>((method, args) =>
            {
                if (method.Name == nameof(IUserManager.GetUserById))
                {
                    return Users.TryGetValue((Guid)args[0]!, out var u) ? JellyfinUserModel.Copy(u) : null;
                }

                if (method.Name == nameof(IUserManager.GetUserDto))
                {
                    return JellyfinUserModel.Dto((User)args[0]!);
                }

                if (method.Name == nameof(IUserManager.UpdateConfigurationAsync))
                {
                    var id = (Guid)args[0]!;
                    var cfg = (UserConfiguration)args[1]!;
                    if (Users.TryGetValue(id, out var existing))
                    {
                        JellyfinUserModel.Apply(existing, cfg);
                    }

                    return Task.CompletedTask;
                }

                return null;
            }).Proxy;

            LibraryManager = CallProxy.Create<ILibraryManager>((method, args) =>
            {
                if (method.Name == nameof(ILibraryManager.GetItemById) && args.Length >= 1 && args[0] is Guid id)
                {
                    return Items.TryGetValue(id, out var item) ? item : null;
                }

                return null;
            }).Proxy;

            UserDataManager = CallProxy.Create<IUserDataManager>((method, args) =>
            {
                if (method.Name == nameof(IUserDataManager.GetUserData))
                {
                    var u = (User)args[0]!;
                    var item = (BaseItem)args[1]!;
                    var key = (u.Id, item.Id);
                    return UserData.TryGetValue(key, out var data)
                        ? data
                        : UserData[key] = new UserItemData { Key = item.Id.ToString("N") };
                }

                if (method.Name == nameof(IUserDataManager.SaveUserData) && args[2] is UserItemData saved)
                {
                    var u = (User)args[0]!;
                    var item = (BaseItem)args[1]!;
                    UserData[(u.Id, item.Id)] = saved;
                    OnSaveUserData?.Invoke(u.Id, item.Id, saved);
                }

                return null;
            }).Proxy;

            Flags = new RememberFlags(UserManager, Store, Activity, NullLogger<RememberFlags>.Instance);
            Writer = new CompatibilityWriter(folder, UserDataManager, UserManager, LibraryManager, Activity, NullLogger<CompatibilityWriter>.Instance);
        }

        internal User AddUser(string name, bool rememberAudio, bool rememberSubs, bool handleNext = true)
        {
            var user = new User(name, "Default", "Default")
            {
                Id = Guid.NewGuid(),
                AudioLanguagePreference = "jpn",
                SubtitleLanguagePreference = "eng",
                RememberAudioSelections = rememberAudio,
                RememberSubtitleSelections = rememberSubs,
                EnableNextEpisodeAutoPlay = true,
                CastReceiverId = "CAST-01",
            };
            user.SetPreference(PreferenceKind.OrderedViews, new[] { Guid.NewGuid() });
            Users[user.Id] = user;
            Store.Save(new PersonSettings
            {
                UserId = user.Id,
                UserName = name,
                HandleNextEpisode = handleNext,
                Everyday = new SettingsLayer { Understood = new[] { "en" }, Reads = new[] { "en" } },
            });
            return JellyfinUserModel.Copy(user);
        }
    }

    private sealed class FakePlaybackInfoDto
    {
        public Guid? UserId { get; set; }
        public int? AudioStreamIndex { get; set; }
        public int? SubtitleStreamIndex { get; set; }
        public string? MediaSourceId { get; set; }
        public DeviceProfile? DeviceProfile { get; set; }
    }

    private static MediaSourceInfo DualAudioSource(string id = "compat-source", int defaultAudio = 1, int defaultSub = 3, int? subScoreA = 10, int? subScoreB = 10) => new()
    {
        Id = id,
        Path = "/media/Anime/Show/S01E01.mkv",
        DefaultAudioStreamIndex = defaultAudio,
        DefaultSubtitleStreamIndex = defaultSub,
        DefaultAudioIndexSource = AudioIndexSource.Default,
        MediaStreams = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
            new() { Index = 1, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac", Channels = 2, IsDefault = true },
            new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "truehd", Channels = 6, Profile = "DTS-HD MA" },
            new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "srt", Title = "Signs & Songs", IsForced = true, Score = subScoreA },
            new() { Index = 4, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "srt", Title = "Full Dialogue", Score = subScoreB },
            new() { Index = 5, Type = MediaStreamType.Audio, Language = "fre", Codec = "aac", Channels = 2 },
        },
    };

    private static ActionExecutingContext BuildPlaybackContext(User user, BaseItem item, string client, string deviceId, int? audio = null, int? subtitle = null, FakePlaybackInfoDto? dto = null)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimsHelper.UserIdClaim, user.Id.ToString()),
                new Claim(ClaimsHelper.ClientClaim, client),
                new Claim(ClaimsHelper.DeviceIdClaim, deviceId),
            }, "test")),
        };
        var action = new ActionContext(
            http,
            new RouteData(),
            new ControllerActionDescriptor { ControllerName = PlaybackInfoFilter.MediaInfoControllerName, ActionName = PlaybackInfoFilter.PostedPlaybackInfoActionName },
            new ModelStateDictionary());
        var args = new Dictionary<string, object?> { [PlaybackInfoFilter.ItemIdArgument] = item.Id };
        if (audio.HasValue) args[PlaybackInfoFilter.AudioStreamIndexArgument] = audio.Value;
        if (subtitle.HasValue) args[PlaybackInfoFilter.SubtitleStreamIndexArgument] = subtitle.Value;
        if (dto is not null) args[PlaybackInfoFilter.PlaybackInfoDtoArgument] = dto;
        return new ActionExecutingContext(action, new List<IFilterMetadata>(), args, new object());
    }

    private static IPluginManager PluginManagerWithStatus(PluginStatus status)
    {
        var manifest = new PluginManifest { Status = status };
        var version = typeof(Plugin).Assembly.GetName().Version!;
        var versionProperty = typeof(PluginManifest).GetProperty("Version")!;
        versionProperty.SetValue(manifest, versionProperty.PropertyType == typeof(string) ? version.ToString() : version);
        var local = new LocalPlugin(Path.GetTempPath(), true, manifest);
        return CallProxy.Create<IPluginManager>((method, args) => method.Name == nameof(IPluginManager.GetPlugin) && Equals(args[0], Plugin.PluginId) ? local : null).Proxy;
    }

    // ── R5: RememberFlags & CompatibilityWriter Restore/Undo ─────────────

    [Fact]
    public async Task RememberFlagsLifecycleSnapshotsDisablesAndRestoresWhilePreservingExternalUserEdits()
    {
        var h = new CompatHarness(_host.Folder);
        var user = h.AddUser("Alice", rememberAudio: true, rememberSubs: false, handleNext: true);

        Assert.True(await h.Flags.ApplyAsync(user, CancellationToken.None));

        var storedAfterApply = h.Users[user.Id];
        Assert.False(storedAfterApply.RememberAudioSelections);
        Assert.False(storedAfterApply.RememberSubtitleSelections);
        Assert.Equal("jpn", storedAfterApply.AudioLanguagePreference);
        Assert.Equal("CAST-01", storedAfterApply.CastReceiverId);

        var snapshot = h.Store.TryGet(user.Id)!.JellyfinChanges;
        Assert.NotNull(snapshot);
        Assert.True(snapshot!.RememberAudioSelections);
        Assert.False(snapshot.RememberSubtitleSelections);

        // User manually turns RememberSubtitleSelections ON directly in Jellyfin settings meanwhile.
        storedAfterApply.RememberSubtitleSelections = true;

        // Disabling HandleNextEpisode restores RememberAudioSelections=true while preserving the user's manual RememberSubtitleSelections=true.
        var doc = h.Store.TryGet(user.Id)!.Clone();
        doc.HandleNextEpisode = false;
        h.Store.Save(doc);

        Assert.True(await h.Flags.RestoreAsync(JellyfinUserModel.Copy(storedAfterApply), CancellationToken.None));

        var restored = h.Users[user.Id];
        Assert.True(restored.RememberAudioSelections);
        Assert.True(restored.RememberSubtitleSelections);
        Assert.Equal("CAST-01", restored.CastReceiverId);
        Assert.Null(h.Store.TryGet(user.Id)!.JellyfinChanges);
    }

    [Fact]
    public async Task CompatibilityWriterRecordsOriginalIndicesWritesOnlyRememberedStreamsAndUndoesUntouchedItemsOnly()
    {
        var config = new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion, CompatibilityMode = true };
        _host.CreatePlugin(config);

        var h = new CompatHarness(_host.Folder);
        var user = h.AddUser("CompatViewer", rememberAudio: true, rememberSubs: false, handleNext: false);
        var ep1 = new Episode { Id = Guid.NewGuid(), Name = "Episode 1", SeriesId = Ids.Series, SeasonId = Ids.Season };
        var ep2 = new Episode { Id = Guid.NewGuid(), Name = "Episode 2", SeriesId = Ids.Series, SeasonId = Ids.Season };
        h.Items[ep1.Id] = ep1;
        h.Items[ep2.Id] = ep2;
        h.UserData[(user.Id, ep1.Id)] = new UserItemData { Key = ep1.Id.ToString("N"), AudioStreamIndex = 1, SubtitleStreamIndex = 3 };
        h.UserData[(user.Id, ep2.Id)] = new UserItemData { Key = ep2.Id.ToString("N"), AudioStreamIndex = 1, SubtitleStreamIndex = 3 };

        var stats = new DecoratorStats(() => T0);
        var registry = new PlayRegistry(() => T0);
        var msm = CallProxy.Create<IMediaSourceManager>((method, args) =>
        {
            if (method.Name != nameof(IMediaSourceManager.GetStaticMediaSources)) return null;
            var item = args.OfType<BaseItem>().Single();
            var src = DualAudioSource("src-" + item.Id.ToString("N"), defaultAudio: 2, defaultSub: 4);
            stats.Record(user.Id, item.Id, src.Id, new DecisionRecord(T0, 1, 3, new TrackDecision(2, 4, Array.Empty<string>()), DecisionOutcome.Applied), src);
            return new[] { src };
        }).Proxy;
        var session = new SessionInfo(null!, NullLogger.Instance) { Id = "compat-s1", UserId = user.Id, DeviceId = "compat-d1", Client = "Jellyfin Web", PlayState = new PlayerStateInfo() };
        var sessions = CallProxy.Create<ISessionManager>((m, _) => m.Name == "get_Sessions" ? new[] { session } : null).Proxy;
        var resolver = CallProxy.Create<IProfileResolver>().Proxy;
        var recorder = new TrackChangeRecorder(resolver, h.Store, h.Activity, NullLogger<TrackChangeRecorder>.Instance);
        var filter = new PlaybackInfoFilter(h.UserManager, h.LibraryManager, msm, stats, registry, recorder, sessions, h.Activity, h.Writer, NullLogger<PlaybackInfoFilter>.Instance);

        // First item: RememberAudioSelections=true, RememberSubtitleSelections=false -> writes audio 2 only, leaves subtitle 3 untouched.
        var firstSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnSaveUserData = (_, itemId, _) => { if (itemId == ep1.Id) firstSaved.TrySetResult(); };
        var ctx1 = BuildPlaybackContext(user, ep1, "Jellyfin Web", "compat-d1");
        await filter.OnActionExecutionAsync(ctx1, () => Task.FromResult(new ActionExecutedContext(ctx1, new List<IFilterMetadata>(), new object())));
        await firstSaved.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal((2, 3), (h.UserData[(user.Id, ep1.Id)].AudioStreamIndex, h.UserData[(user.Id, ep1.Id)].SubtitleStreamIndex));
        Assert.Equal(1, h.Writer.LedgerCount);

        // Second item: both Jellyfin remember flags ON -> writes (2, 4); then user changes subtitle to 6 in Jellyfin.
        h.Users[user.Id].RememberSubtitleSelections = true;
        var secondSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnSaveUserData = (_, itemId, _) => { if (itemId == ep2.Id) secondSaved.TrySetResult(); };
        var ctx2 = BuildPlaybackContext(user, ep2, "Jellyfin Web", "compat-d1");
        await filter.OnActionExecutionAsync(ctx2, () => Task.FromResult(new ActionExecutedContext(ctx2, new List<IFilterMetadata>(), new object())));
        await secondSaved.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal((2, 4), (h.UserData[(user.Id, ep2.Id)].AudioStreamIndex, h.UserData[(user.Id, ep2.Id)].SubtitleStreamIndex));
        Assert.Equal(2, h.Writer.LedgerCount);
        h.UserData[(user.Id, ep2.Id)].SubtitleStreamIndex = 6;

        // UndoAllAsync restores item 1 to (1, 3), restores item 2's audio to 1 while leaving user's subtitle 6 alone.
        h.OnSaveUserData = null;
        await h.Writer.UndoAllAsync(CancellationToken.None);

        Assert.Equal((1, 3), (h.UserData[(user.Id, ep1.Id)].AudioStreamIndex, h.UserData[(user.Id, ep1.Id)].SubtitleStreamIndex));
        Assert.Equal((1, 6), (h.UserData[(user.Id, ep2.Id)].AudioStreamIndex, h.UserData[(user.Id, ep2.Id)].SubtitleStreamIndex));
        Assert.Equal(0, h.Writer.LedgerCount);
        Assert.Contains(h.Activity.Entries, e => e.Kind == ActivityKinds.Restored);
    }

    [Fact]
    public async Task PluginDisableCleanupRestoresFlagsAndUndoesCompatOnceWhileNormalRestartLeavesBothIntact()
    {
        var h = new CompatHarness(_host.Folder);
        var user = h.AddUser("DisableUser", rememberAudio: true, rememberSubs: true, handleNext: true);
        var ep = new Episode { Id = Guid.NewGuid(), Name = "Disable Ep" };
        h.Items[ep.Id] = ep;
        h.UserData[(user.Id, ep.Id)] = new UserItemData { Key = ep.Id.ToString("N"), AudioStreamIndex = 1, SubtitleStreamIndex = 3 };

        await h.Flags.ApplyAsync(user, CancellationToken.None);
        await h.Writer.WriteAsync(user, ep, audioIndex: 2, subtitleIndex: 4, CancellationToken.None);
        Assert.False(h.Users[user.Id].RememberAudioSelections);
        Assert.Equal((2, 4), (h.UserData[(user.Id, ep.Id)].AudioStreamIndex, h.UserData[(user.Id, ep.Id)].SubtitleStreamIndex));

        using var provider = new ServiceCollection()
            .AddSingleton<IRememberFlags>(h.Flags)
            .AddSingleton<ICompatibilityWriter>(h.Writer)
            .BuildServiceProvider();

        // Normal server restart (PluginStatus.Active): neither RememberFlags nor CompatibilityWriter is restored.
        var activeCleanup = new PluginDisableCleanup(PluginManagerWithStatus(PluginStatus.Active), provider, NullLogger<PluginDisableCleanup>.Instance);
        await activeCleanup.StoppingAsync(CancellationToken.None);
        await activeCleanup.StopAsync(CancellationToken.None);

        Assert.False(h.Users[user.Id].RememberAudioSelections);
        Assert.False(h.Users[user.Id].RememberSubtitleSelections);
        Assert.Equal(1, h.Writer.LedgerCount);
        Assert.Equal((2, 4), (h.UserData[(user.Id, ep.Id)].AudioStreamIndex, h.UserData[(user.Id, ep.Id)].SubtitleStreamIndex));

        // Explicit plugin disable (PluginStatus.Disabled): stops writes, restores flags and undoes compat exactly once.
        var disableCleanup = new PluginDisableCleanup(PluginManagerWithStatus(PluginStatus.Disabled), provider, NullLogger<PluginDisableCleanup>.Instance);
        await disableCleanup.StoppingAsync(CancellationToken.None);
        await disableCleanup.StopAsync(CancellationToken.None);

        Assert.True(h.Users[user.Id].RememberAudioSelections);
        Assert.True(h.Users[user.Id].RememberSubtitleSelections);
        Assert.Null(h.Store.TryGet(user.Id)!.JellyfinChanges);
        Assert.Equal(0, h.Writer.LedgerCount);
        Assert.Equal((1, 3), (h.UserData[(user.Id, ep.Id)].AudioStreamIndex, h.UserData[(user.Id, ep.Id)].SubtitleStreamIndex));

        // Subsequent writes after disable are permanently stopped.
        await h.Writer.WriteAsync(user, ep, audioIndex: 5, subtitleIndex: 4, CancellationToken.None);
        Assert.Equal((1, 3), (h.UserData[(user.Id, ep.Id)].AudioStreamIndex, h.UserData[(user.Id, ep.Id)].SubtitleStreamIndex));
        Assert.Equal(0, h.Writer.LedgerCount);
    }

    [Fact]
    public async Task PluginUninstallRestoresFlagsAndUndoesCompatCleanlyEvenWhenAUserWasDeleted()
    {
        var plugin = _host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion });
        var h = new CompatHarness(_host.Folder);
        var surviving = h.AddUser("Surviving", rememberAudio: true, rememberSubs: true, handleNext: true);
        var deleted = h.AddUser("Deleted", rememberAudio: true, rememberSubs: true, handleNext: true);
        var ep = new Episode { Id = Guid.NewGuid(), Name = "Uninstall Ep" };
        h.Items[ep.Id] = ep;
        h.UserData[(surviving.Id, ep.Id)] = new UserItemData { Key = ep.Id.ToString("N"), AudioStreamIndex = 1, SubtitleStreamIndex = 3 };
        h.UserData[(deleted.Id, ep.Id)] = new UserItemData { Key = ep.Id.ToString("N"), AudioStreamIndex = 1, SubtitleStreamIndex = 3 };

        await h.Flags.ApplyAsync(surviving, CancellationToken.None);
        await h.Flags.ApplyAsync(deleted, CancellationToken.None);
        await h.Writer.WriteAsync(surviving, ep, 2, 4, CancellationToken.None);
        await h.Writer.WriteAsync(deleted, ep, 2, 4, CancellationToken.None);

        // Simulate user deletion from Jellyfin before uninstall runs.
        h.Users.Remove(deleted.Id);

        using var provider = new ServiceCollection()
            .AddSingleton<IRememberFlags>(h.Flags)
            .AddSingleton<ICompatibilityWriter>(h.Writer)
            .BuildServiceProvider();
        Plugin.Services = provider;

        var error = Record.Exception(plugin.OnUninstalling);
        Assert.Null(error);

        Assert.True(h.Users[surviving.Id].RememberAudioSelections);
        Assert.True(h.Users[surviving.Id].RememberSubtitleSelections);
        Assert.Null(h.Store.TryGet(surviving.Id)!.JellyfinChanges);
        Assert.Equal((1, 3), (h.UserData[(surviving.Id, ep.Id)].AudioStreamIndex, h.UserData[(surviving.Id, ep.Id)].SubtitleStreamIndex));
        Assert.Equal(0, h.Writer.LedgerCount);
    }

    [Fact]
    public async Task CompatibilityModeWithPreferPlayableTracksWritesDeviceFreeChoiceForBabelfinAndPickedTrackForManual()
    {
        var config = new PluginConfiguration
        {
            ConfigVersion = PluginConfiguration.CurrentVersion,
            CompatibilityMode = true,
            PreferPlayableTracks = true,
        };
        _host.CreatePlugin(config);

        var user = new User("DeviceCompat", "Default", "Default")
        {
            Id = Ids.Person,
            RememberAudioSelections = true,
            RememberSubtitleSelections = true,
        };
        var ep = new Episode { Id = Ids.Item, Name = "Device Compat Ep", SeriesId = Ids.Series, SeasonId = Ids.Season };
        var store = new FakePersonStore();
        var person = Ctx.Person(new[] { "en" }, new[] { "en" });
        person.Everyday.Memory = MemoryScope.RestOfShow;
        store.Save(person);

        var now = T0;
        var stats = new DecoratorStats(() => now);
        var registry = new PlayRegistry(() => now);
        var activity = new ListActivityLog();
        var written = new List<(int? Audio, int? Subtitle)>();
        TaskCompletionSource<(int? Audio, int? Subtitle)> nextWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);

        var compat = CallProxy.Create<ICompatibilityWriter>((method, args) =>
        {
            if (method.Name == nameof(ICompatibilityWriter.WriteAsync))
            {
                var pair = ((int?)args[2], (int?)args[3]);
                lock (written) written.Add(pair);
                nextWrite.TrySetResult(pair);
                return Task.CompletedTask;
            }

            return null;
        }).Proxy;

        var msm = CallProxy.Create<IMediaSourceManager>((method, args) =>
        {
            if (method.Name != nameof(IMediaSourceManager.GetStaticMediaSources)) return null;
            var item = args.OfType<BaseItem>().Single();
            var hasProfile = PlaybackDevice.TryGet(item.Id, "compat-source", out var profile, out _) && profile is not null;
            var deviceFree = new TrackDecision(2, 4, Array.Empty<string>(), 1, 3);
            var decision = hasProfile ? new TrackDecision(1, 4, Array.Empty<string>(), 1, 3, DeviceFree: deviceFree) : deviceFree;
            var src = DualAudioSource("compat-source", defaultAudio: decision.AudioIndex!.Value, defaultSub: decision.SubtitleIndex!.Value);
            stats.Record(user.Id, item.Id, src.Id, new DecisionRecord(now, 1, 3, decision, DecisionOutcome.Applied), src);
            return new[] { src };
        }).Proxy;

        var resolver = CallProxy.Create<IProfileResolver>((m, _) => m.Name == nameof(IProfileResolver.Resolve) ? Ctx.Resolve(store.TryGet(user.Id)!, config, Ctx.Episode()) : null).Proxy;
        var recorder = new TrackChangeRecorder(resolver, store, activity, NullLogger<TrackChangeRecorder>.Instance);
        var session = new SessionInfo(null!, NullLogger.Instance) { Id = "dev-s1", UserId = user.Id, DeviceId = "dev-d1", Client = "Jellyfin Web", PlayState = new PlayerStateInfo() };
        var sessions = CallProxy.Create<ISessionManager>((m, _) => m.Name == "get_Sessions" ? new[] { session } : null).Proxy;
        var users = CallProxy.Create<IUserManager>((m, _) => m.Name == nameof(IUserManager.GetUserById) ? user : null).Proxy;
        var library = CallProxy.Create<ILibraryManager>((m, _) => m.Name == nameof(ILibraryManager.GetItemById) ? ep : null).Proxy;
        var filter = new PlaybackInfoFilter(users, library, msm, stats, registry, recorder, sessions, activity, compat, NullLogger<PlaybackInfoFilter>.Instance);

        // (a) Indexless request with a DeviceProfile plays app track #1, yet compatibility mode writes device-free #2/4.
        var dto1 = new FakePlaybackInfoDto { DeviceProfile = new DeviceProfile { Name = "Browser" } };
        var ctx1 = BuildPlaybackContext(user, ep, "Jellyfin Web", "dev-d1", dto: dto1);
        await filter.OnActionExecutionAsync(ctx1, () => Task.FromResult(new ActionExecutedContext(ctx1, new List<IFilterMetadata>(), new object())));
        var firstCompat = await nextWrite.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, registry.Get(session.Id)!.ExpectedAudio);
        Assert.Equal((2, 4), firstCompat);

        // (b) Deliberate pre-play manual pick of 5/3 writes exact picked 5/3 (not device-free 2/4).
        var pickerSrc = DualAudioSource("compat-source", defaultAudio: 2, defaultSub: 4);
        stats.Record(user.Id, ep.Id, pickerSrc.Id, new DecisionRecord(now, 1, 3, new TrackDecision(2, 4, Array.Empty<string>()), DecisionOutcome.Applied), pickerSrc);
        stats.RecordResponse(user.Id, pickerSrc, session.DeviceId, session.Client);
        now = T0.AddSeconds(30);
        stats.RecordResponse(user.Id, pickerSrc, session.DeviceId, session.Client);
        now = T0.AddSeconds(31);

        nextWrite = new TaskCompletionSource<(int? Audio, int? Subtitle)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dto2 = new FakePlaybackInfoDto { DeviceProfile = new DeviceProfile { Name = "Browser" }, AudioStreamIndex = 5, SubtitleStreamIndex = 3 };
        var ctx2 = BuildPlaybackContext(user, ep, "Jellyfin Web", "dev-d1", audio: 5, subtitle: 3, dto: dto2);
        await filter.OnActionExecutionAsync(ctx2, () => Task.FromResult(new ActionExecutedContext(ctx2, new List<IFilterMetadata>(), new object())));
        var secondCompat = await nextWrite.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((5, 3), secondCompat);
        Assert.Equal("fr", Assert.Single(store.TryGet(user.Id)!.Overrides).Manual!.Audio!.Language);
    }

    // ── R6: MediaSourceManager Wrapping & PlaybackInfoFilter Pass-Through ─

    [Fact]
    public async Task GloballyDisabledPluginPassesMediaSourceProxyAndPlaybackInfoFilterThroughUntouched()
    {
        var config = new PluginConfiguration
        {
            ConfigVersion = PluginConfiguration.CurrentVersion,
            Enabled = false,
            CompatibilityMode = true,
        };
        _host.CreatePlugin(config);

        var user = new User("GlobalOff", "Default", "Default") { Id = Ids.Person, RememberAudioSelections = true, RememberSubtitleSelections = true };
        var ep = new Episode { Id = Ids.Item, Name = "Disabled Ep", SeriesId = Ids.Series, SeasonId = Ids.Season };
        var person = Ctx.Person(new[] { "en" }, new[] { "en" });
        person.Everyday.AudioChain = Ctx.Chain(Ctx.Lang("ja"), Ctx.Step(AudioStepKind.FileDefault));
        person.Everyday.WhenAudioNotUnderstood = SubtitleWant.Full;

        var resolver = CallProxy.Create<IProfileResolver>((m, _) => m.Name == nameof(IProfileResolver.Resolve) ? Ctx.Resolve(person, config, Ctx.Episode(original: "ja")) : null).Proxy;
        var decider = new EngineTrackDecider(resolver, NullLogger<EngineTrackDecider>.Instance);
        var stats = new DecoratorStats(() => T0);

        var staticSrc = DualAudioSource("s-static", defaultAudio: 1, defaultSub: 3);
        var playbackSrc = DualAudioSource("s-play", defaultAudio: 1, defaultSub: 3);
        var defaultsSrc = DualAudioSource("s-defaults", defaultAudio: 1, defaultSub: 3);
        var inner = CallProxy.Create<IMediaSourceManager>((method, _) => method.Name switch
        {
            nameof(IMediaSourceManager.GetStaticMediaSources) => new[] { staticSrc },
            nameof(IMediaSourceManager.GetPlaybackMediaSources) => Task.FromResult<IReadOnlyList<MediaSourceInfo>>(new[] { playbackSrc }),
            nameof(IMediaSourceManager.SetDefaultAudioAndSubtitleStreamIndices) => null,
            _ => null,
        }).Proxy;
        var proxy = BabelfinMediaSourceProxy.Create(inner, decider, stats, NullLogger.Instance);

        var gotStatic = proxy.GetStaticMediaSources(ep, true, user);
        var gotPlayback = await proxy.GetPlaybackMediaSources(ep, user, true, true, CancellationToken.None);
        proxy.SetDefaultAudioAndSubtitleStreamIndices(ep, defaultsSrc, user);

        foreach (var s in new[] { gotStatic[0], gotPlayback[0], defaultsSrc })
        {
            Assert.Equal(1, s.DefaultAudioStreamIndex);
            Assert.Equal(3, s.DefaultSubtitleStreamIndex);
            Assert.Equal(AudioIndexSource.Default, s.DefaultAudioIndexSource);
            Assert.Equal(10, s.MediaStreams.First(ms => ms.Index == 4).Score);
        }

        Assert.Equal(0, stats.Applied);
        Assert.Equal(3, stats.PassedThrough);

        // PlaybackInfoFilter exits at ReadRequest: Android TV request untouched, nothing registered, no compatibility write.
        var compatWrites = 0;
        var compat = CallProxy.Create<ICompatibilityWriter>((m, _) =>
        {
            if (m.Name == nameof(ICompatibilityWriter.WriteAsync)) compatWrites++;
            return Task.CompletedTask;
        }).Proxy;
        var registry = new PlayRegistry(() => T0);
        var store = new FakePersonStore();
        store.Save(person);
        var activity = new ListActivityLog();
        var session = new SessionInfo(null!, NullLogger.Instance) { Id = "off-s", UserId = user.Id, DeviceId = "off-d", Client = "Android TV", PlayState = new PlayerStateInfo() };
        var sessions = CallProxy.Create<ISessionManager>((m, _) => m.Name == "get_Sessions" ? new[] { session } : null).Proxy;
        var users = CallProxy.Create<IUserManager>((m, _) => m.Name == nameof(IUserManager.GetUserById) ? user : null).Proxy;
        var library = CallProxy.Create<ILibraryManager>((m, _) => m.Name == nameof(ILibraryManager.GetItemById) ? ep : null).Proxy;
        var filter = new PlaybackInfoFilter(users, library, proxy, stats, registry, new TrackChangeRecorder(resolver, store, activity, NullLogger<TrackChangeRecorder>.Instance), sessions, activity, compat, NullLogger<PlaybackInfoFilter>.Instance);

        var ctx = BuildPlaybackContext(user, ep, "Android TV", "off-d", audio: 1, subtitle: 3);
        await filter.OnActionExecutionAsync(ctx, () => Task.FromResult(new ActionExecutedContext(ctx, new List<IFilterMetadata>(), new object())));

        Assert.Equal(1, ctx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(3, ctx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
        Assert.Empty(registry.Snapshot());
        Assert.Equal(0, compatWrites);
    }

    [Fact]
    public async Task PersonDisabledPassesMediaSourceProxyAndPlaybackInfoFilterThroughEvenOnReplaceUnlessManual()
    {
        var config = new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion, Enabled = true };
        _host.CreatePlugin(config);

        var user = new User("OptedOut", "Default", "Default") { Id = Ids.Person };
        var ep = new Episode { Id = Ids.Item, Name = "OptOut Ep", SeriesId = Ids.Series, SeasonId = Ids.Season };
        var person = Ctx.Person(new[] { "en" }, new[] { "en" });
        person.Enabled = false;
        person.Everyday.AudioChain = Ctx.Chain(Ctx.Lang("ja"), Ctx.Step(AudioStepKind.FileDefault));
        person.Everyday.WhenAudioNotUnderstood = SubtitleWant.Full;

        var resolver = CallProxy.Create<IProfileResolver>((m, _) => m.Name == nameof(IProfileResolver.Resolve) ? Ctx.Resolve(person, config, Ctx.Episode(original: "ja")) : null).Proxy;
        var decider = new EngineTrackDecider(resolver, NullLogger<EngineTrackDecider>.Instance);
        var stats = new DecoratorStats(() => T0);
        var src = DualAudioSource("optout-src", defaultAudio: 1, defaultSub: 3);
        var inner = CallProxy.Create<IMediaSourceManager>((m, _) => m.Name == nameof(IMediaSourceManager.GetStaticMediaSources) ? new[] { src } : null).Proxy;
        var proxy = BabelfinMediaSourceProxy.Create(inner, decider, stats, NullLogger.Instance);

        var result = proxy.GetStaticMediaSources(ep, true, user)[0];
        Assert.Equal(1, result.DefaultAudioStreamIndex);
        Assert.Equal(3, result.DefaultSubtitleStreamIndex);
        Assert.Equal(AudioIndexSource.Default, result.DefaultAudioIndexSource);
        Assert.Equal(0, stats.Applied);
        Assert.Equal(1, stats.PassedThrough);

        var registry = new PlayRegistry(() => T0);
        var store = new FakePersonStore();
        store.Save(person);
        var activity = new ListActivityLog();
        var session = new SessionInfo(null!, NullLogger.Instance) { Id = "opt-s", UserId = user.Id, DeviceId = "opt-d", Client = "Android TV", PlayState = new PlayerStateInfo() };
        var sessions = CallProxy.Create<ISessionManager>((m, _) => m.Name == "get_Sessions" ? new[] { session } : null).Proxy;
        var users = CallProxy.Create<IUserManager>((m, _) => m.Name == nameof(IUserManager.GetUserById) ? user : null).Proxy;
        var library = CallProxy.Create<ILibraryManager>((m, _) => m.Name == nameof(ILibraryManager.GetItemById) ? ep : null).Proxy;
        var filter = new PlaybackInfoFilter(users, library, proxy, stats, registry, new TrackChangeRecorder(resolver, store, activity, NullLogger<TrackChangeRecorder>.Instance), sessions, activity, CallProxy.Create<ICompatibilityWriter>().Proxy, NullLogger<PlaybackInfoFilter>.Instance);

        var ctx = BuildPlaybackContext(user, ep, "Android TV", "opt-d", audio: 1, subtitle: 3);
        await filter.OnActionExecutionAsync(ctx, () => Task.FromResult(new ActionExecutedContext(ctx, new List<IFilterMetadata>(), new object())));

        Assert.Equal(1, ctx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(3, ctx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
        Assert.Empty(registry.Snapshot());
    }

    [Fact]
    public async Task NeutralVideoDefaultConfigPassesThroughProxyFilterAndPlaybackMonitorWithZeroSideEffects()
    {
        var config = new PluginConfiguration
        {
            ConfigVersion = PluginConfiguration.CurrentVersion,
            Enabled = true,
            CorrectAfterStart = CorrectAfterStartMode.On,
        };
        _host.CreatePlugin(config);

        var user = new User("Neutral", "Default", "Default") { Id = Ids.Person };
        var ep = new Episode { Id = Ids.Item, Name = "Neutral Ep", SeriesId = Ids.Series, SeasonId = Ids.Season };
        var person = Ctx.Person(new[] { "en" }, new[] { "en" });
        // Neutral VideoDefault on both audio and subtitles (Starter is off).
        var store = new FakePersonStore();
        store.Save(person);

        var resolver = CallProxy.Create<IProfileResolver>((m, _) => m.Name == nameof(IProfileResolver.Resolve) ? Ctx.Resolve(person, config, Ctx.Episode(original: "ja")) : null).Proxy;
        var decider = new EngineTrackDecider(resolver, NullLogger<EngineTrackDecider>.Instance);
        var stats = new DecoratorStats(() => T0);
        var inner = CallProxy.Create<IMediaSourceManager>((m, _) => m.Name == nameof(IMediaSourceManager.GetStaticMediaSources) ? new[] { DualAudioSource("neutral-src", 1, 3) } : null).Proxy;
        var proxy = BabelfinMediaSourceProxy.Create(inner, decider, stats, NullLogger.Instance);

        var got = proxy.GetStaticMediaSources(ep, true, user)[0];
        Assert.Equal((1, 3), (got.DefaultAudioStreamIndex, got.DefaultSubtitleStreamIndex));
        Assert.Equal(0, stats.Applied);
        Assert.Equal(1, stats.PassedThrough);

        var now = T0;
        var registry = new PlayRegistry(() => now);
        var activity = new ListActivityLog();
        var commands = new List<GeneralCommand>();
        var session = new SessionInfo(null!, NullLogger.Instance)
        {
            Id = "neutral-s",
            UserId = user.Id,
            DeviceId = "neutral-d",
            Client = "Android TV",
            Capabilities = new ClientCapabilities { SupportedCommands = new[] { GeneralCommandType.SetAudioStreamIndex, GeneralCommandType.SetSubtitleStreamIndex } },
            PlayState = new PlayerStateInfo { MediaSourceId = "neutral-src" },
        };
        var sessions = CallProxy.Create<ISessionManager>((m, a) =>
        {
            if (m.Name == "get_Sessions") return new[] { session };
            if (m.Name == nameof(ISessionManager.SendGeneralCommand)) commands.Add(a.OfType<GeneralCommand>().Single());
            return null;
        }).Proxy;
        var users = CallProxy.Create<IUserManager>((m, _) => m.Name == nameof(IUserManager.GetUserById) ? user : null).Proxy;
        var library = CallProxy.Create<ILibraryManager>((m, _) => m.Name == nameof(ILibraryManager.GetItemById) ? ep : null).Proxy;
        var recorder = new TrackChangeRecorder(resolver, store, activity, NullLogger<TrackChangeRecorder>.Instance);
        var filter = new PlaybackInfoFilter(users, library, proxy, stats, registry, recorder, sessions, activity, CallProxy.Create<ICompatibilityWriter>().Proxy, NullLogger<PlaybackInfoFilter>.Instance);
        var monitor = new PlaybackMonitor(sessions, registry, recorder, proxy, users, library, activity, NullLogger<PlaybackMonitor>.Instance, stats);

        var ctx = BuildPlaybackContext(user, ep, "Android TV", "neutral-d", audio: 2, subtitle: 4);
        await filter.OnActionExecutionAsync(ctx, () => Task.FromResult(new ActionExecutedContext(ctx, new List<IFilterMetadata>(), new object())));
        Assert.Equal(2, ctx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(4, ctx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
        Assert.Empty(registry.Snapshot());

        // PlaybackMonitor also emits zero commands and remembers nothing when Babelfin had nothing to say.
        var handleReport = typeof(PlaybackMonitor).GetMethod("HandleReport", BindingFlags.Instance | BindingFlags.NonPublic)!;
        session.PlayState.AudioStreamIndex = 1;
        session.PlayState.SubtitleStreamIndex = 3;
        handleReport.Invoke(monitor, new object?[] { new PlaybackProgressEventArgs { Session = session, Item = ep, MediaSourceId = "neutral-src" } });
        now = T0.AddSeconds(60);
        session.PlayState.AudioStreamIndex = 2;
        session.PlayState.SubtitleStreamIndex = 4;
        handleReport.Invoke(monitor, new object?[] { new PlaybackProgressEventArgs { Session = session, Item = ep, MediaSourceId = "neutral-src" } });
        now = T0.AddSeconds(75);
        handleReport.Invoke(monitor, new object?[] { new PlaybackProgressEventArgs { Session = session, Item = ep, MediaSourceId = "neutral-src" } });

        Assert.Empty(commands);
        Assert.Empty(store.TryGet(user.Id)!.Overrides);
    }

    [Fact]
    public async Task DryRunModeLogsDecisionsWithoutMutatingMediaSourcesRequestsCommandsOrMemory()
    {
        var config = new PluginConfiguration
        {
            ConfigVersion = PluginConfiguration.CurrentVersion,
            Enabled = true,
            DryRun = true,
            CorrectAfterStart = CorrectAfterStartMode.On,
        };
        _host.CreatePlugin(config);

        var user = new User("DryRunUser", "Default", "Default") { Id = Ids.Person };
        var ep = new Episode { Id = Ids.Item, Name = "DryRun Ep", SeriesId = Ids.Series, SeasonId = Ids.Season };
        var person = Ctx.Person(new[] { "en" }, new[] { "en" });
        person.Everyday.AudioChain = Ctx.Chain(Ctx.Lang("ja"), Ctx.Step(AudioStepKind.FileDefault));
        person.Everyday.WhenAudioNotUnderstood = SubtitleWant.Full;
        var store = new FakePersonStore();
        store.Save(person);

        var resolver = CallProxy.Create<IProfileResolver>((m, _) => m.Name == nameof(IProfileResolver.Resolve) ? Ctx.Resolve(person, config, Ctx.Episode(original: "ja")) : null).Proxy;
        var decider = new EngineTrackDecider(resolver, NullLogger<EngineTrackDecider>.Instance);
        var stats = new DecoratorStats(() => T0);
        var inner = CallProxy.Create<IMediaSourceManager>((m, _) => m.Name == nameof(IMediaSourceManager.GetStaticMediaSources) ? new[] { DualAudioSource("dry-src", 1, 3) } : null).Proxy;
        var proxy = BabelfinMediaSourceProxy.Create(inner, decider, stats, NullLogger.Instance);

        var got = proxy.GetStaticMediaSources(ep, true, user)[0];
        Assert.Equal(1, got.DefaultAudioStreamIndex);
        Assert.Equal(3, got.DefaultSubtitleStreamIndex);
        Assert.Equal(AudioIndexSource.Default, got.DefaultAudioIndexSource);
        Assert.Equal(10, got.MediaStreams.First(ms => ms.Index == 4).Score);
        Assert.Equal(1, stats.DryRun);
        Assert.Equal(0, stats.Applied);

        var now = T0;
        var registry = new PlayRegistry(() => now);
        var activity = new ListActivityLog();
        var commands = new List<GeneralCommand>();
        var session = new SessionInfo(null!, NullLogger.Instance)
        {
            Id = "dry-s",
            UserId = user.Id,
            DeviceId = "dry-d",
            Client = "Android TV",
            Capabilities = new ClientCapabilities { SupportedCommands = new[] { GeneralCommandType.SetAudioStreamIndex, GeneralCommandType.SetSubtitleStreamIndex } },
            PlayState = new PlayerStateInfo { MediaSourceId = "dry-src" },
        };
        var sessions = CallProxy.Create<ISessionManager>((m, a) =>
        {
            if (m.Name == "get_Sessions") return new[] { session };
            if (m.Name == nameof(ISessionManager.SendGeneralCommand)) commands.Add(a.OfType<GeneralCommand>().Single());
            return null;
        }).Proxy;
        var users = CallProxy.Create<IUserManager>((m, _) => m.Name == nameof(IUserManager.GetUserById) ? user : null).Proxy;
        var library = CallProxy.Create<ILibraryManager>((m, _) => m.Name == nameof(ILibraryManager.GetItemById) ? ep : null).Proxy;
        var recorder = new TrackChangeRecorder(resolver, store, activity, NullLogger<TrackChangeRecorder>.Instance);
        var filter = new PlaybackInfoFilter(users, library, proxy, stats, registry, recorder, sessions, activity, CallProxy.Create<ICompatibilityWriter>().Proxy, NullLogger<PlaybackInfoFilter>.Instance);
        var monitor = new PlaybackMonitor(sessions, registry, recorder, proxy, users, library, activity, NullLogger<PlaybackMonitor>.Instance, stats);

        var ctx = BuildPlaybackContext(user, ep, "Android TV", "dry-d", audio: 1, subtitle: 3);
        await filter.OnActionExecutionAsync(ctx, () => Task.FromResult(new ActionExecutedContext(ctx, new List<IFilterMetadata>(), new object())));
        Assert.Equal(1, ctx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
        Assert.Equal(3, ctx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
        Assert.Empty(registry.Snapshot());

        var handleReport = typeof(PlaybackMonitor).GetMethod("HandleReport", BindingFlags.Instance | BindingFlags.NonPublic)!;
        session.PlayState.AudioStreamIndex = 1;
        session.PlayState.SubtitleStreamIndex = 3;
        handleReport.Invoke(monitor, new object?[] { new PlaybackProgressEventArgs { Session = session, Item = ep, MediaSourceId = "dry-src" } });
        now = T0.AddSeconds(60);
        session.PlayState.AudioStreamIndex = 5;
        session.PlayState.SubtitleStreamIndex = -1;
        handleReport.Invoke(monitor, new object?[] { new PlaybackProgressEventArgs { Session = session, Item = ep, MediaSourceId = "dry-src" } });
        now = T0.AddSeconds(75);
        handleReport.Invoke(monitor, new object?[] { new PlaybackProgressEventArgs { Session = session, Item = ep, MediaSourceId = "dry-src" } });

        Assert.Empty(commands);
        Assert.Empty(store.TryGet(user.Id)!.Overrides);
    }

    [Fact]
    public async Task IneligibleItemsPassThroughAndThrowingDeciderRollsBackAllMediaSourceMutations()
    {
        var config = new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion, Enabled = true };
        _host.CreatePlugin(config);

        var user = new User("GuardUser", "Default", "Default") { Id = Ids.Person };
        var deciderCalls = 0;
        var ineligibleItems = new BaseItem[]
        {
            new LiveTvChannel { Id = Guid.NewGuid(), Name = "Live News" },
            new LiveTvProgram { Id = Guid.NewGuid(), Name = "Evening Broadcast" },
            new Movie { Id = Guid.NewGuid(), Name = "Theme Background", ExtraType = ExtraType.ThemeVideo },
            new Audio { Id = Guid.NewGuid(), Name = "Soundtrack Track" },
        };

        var decider = CallProxy.Create<ITrackDecider>((m, _) =>
        {
            if (m.Name == nameof(ITrackDecider.Decide)) deciderCalls++;
            return new TrackDecision(2, 4, Array.Empty<string>());
        }).Proxy;
        var stats = new DecoratorStats(() => T0);
        var currentSource = DualAudioSource("ineligible-src", 1, 3);
        var inner = CallProxy.Create<IMediaSourceManager>((m, _) => m.Name == nameof(IMediaSourceManager.GetStaticMediaSources) ? new[] { currentSource } : null).Proxy;
        var proxy = BabelfinMediaSourceProxy.Create(inner, decider, stats, NullLogger.Instance);

        var registry = new PlayRegistry(() => T0);
        var activity = new ListActivityLog();
        var itemMap = ineligibleItems.ToDictionary(i => i.Id);
        var users = CallProxy.Create<IUserManager>((m, _) => m.Name == nameof(IUserManager.GetUserById) ? user : null).Proxy;
        var library = CallProxy.Create<ILibraryManager>((m, a) => m.Name == nameof(ILibraryManager.GetItemById) && a[0] is Guid id && itemMap.TryGetValue(id, out var found) ? found : null).Proxy;
        var sessions = CallProxy.Create<ISessionManager>((m, _) => m.Name == "get_Sessions" ? Array.Empty<SessionInfo>() : null).Proxy;
        var filter = new PlaybackInfoFilter(users, library, proxy, stats, registry, new TrackChangeRecorder(CallProxy.Create<IProfileResolver>().Proxy, new FakePersonStore(), activity, NullLogger<TrackChangeRecorder>.Instance), sessions, activity, CallProxy.Create<ICompatibilityWriter>().Proxy, NullLogger<PlaybackInfoFilter>.Instance);

        foreach (var item in ineligibleItems)
        {
            currentSource = DualAudioSource("src-" + item.Id.ToString("N"), 1, 3);
            var got = proxy.GetStaticMediaSources(item, true, user)[0];
            Assert.Equal((1, 3), (got.DefaultAudioStreamIndex, got.DefaultSubtitleStreamIndex));

            var ctx = BuildPlaybackContext(user, item, "Android TV", "dev-ineligible", audio: 1, subtitle: 3);
            await filter.OnActionExecutionAsync(ctx, () => Task.FromResult(new ActionExecutedContext(ctx, new List<IFilterMetadata>(), new object())));
            Assert.Equal(1, ctx.ActionArguments[PlaybackInfoFilter.AudioStreamIndexArgument]);
            Assert.Equal(3, ctx.ActionArguments[PlaybackInfoFilter.SubtitleStreamIndexArgument]);
        }

        Assert.Equal(0, deciderCalls);
        Assert.Empty(registry.Snapshot());

        // Now verify rollback when an exception occurs AFTER TrackChoiceApplier mutated audio/subtitle defaults and scores:
        // First seed a prior Applied decision for the same (user, item, sourceId), then fault during SettleSubtitleScores.
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Fault Movie" };
        var prior = DualAudioSource("fault-src", 1, 3);
        stats.Record(user.Id, movie.Id, prior.Id, new DecisionRecord(T0, 1, 3, new TrackDecision(2, 4, Array.Empty<string>()), DecisionOutcome.Applied), prior);

        var sub1 = new MediaStream { Index = 3, Type = MediaStreamType.Subtitle, Language = "eng", Score = 10 };
        var sub2 = new MediaStream { Index = 4, Type = MediaStreamType.Subtitle, Language = "eng", Score = 10 };
        var failingStreams = new ThrowingList<MediaStream>(new[] { sub1, sub2 }, throwOnSecondEnumeration: true);
        var faultingSource = new MediaSourceInfo
        {
            Id = "fault-src",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = 3,
            DefaultAudioIndexSource = AudioIndexSource.Default,
            MediaStreams = failingStreams,
        };
        var faultInner = CallProxy.Create<IMediaSourceManager>((m, _) => m.Name == nameof(IMediaSourceManager.GetStaticMediaSources) ? new[] { faultingSource } : null).Proxy;
        var faultProxy = BabelfinMediaSourceProxy.Create(faultInner, decider, stats, NullLogger.Instance);

        var returned = faultProxy.GetStaticMediaSources(movie, true, user)[0];

        Assert.Equal(1, returned.DefaultAudioStreamIndex);
        Assert.Equal(3, returned.DefaultSubtitleStreamIndex);
        Assert.Equal(AudioIndexSource.Default, returned.DefaultAudioIndexSource);
        Assert.Equal(10, sub1.Score);
        Assert.Equal(10, sub2.Score);
        Assert.Equal(1, stats.Errors);
        Assert.Equal(DecisionOutcome.PassedThrough, stats.GetDecision(user.Id, movie.Id, "fault-src")!.Outcome);
        Assert.Null(stats.GetDecision(user.Id, movie.Id, "fault-src")!.Decision);
    }

    /// <summary>IList that throws on enumeration inside SettleSubtitleScores to test TrackChoiceApplier rollback.</summary>
    private sealed class ThrowingList<T> : IList<T>, IReadOnlyList<T>
    {
        private readonly List<T> _inner;
        private readonly bool _throwOnSecond;
        private int _enumerations;

        internal ThrowingList(IEnumerable<T> items, bool throwOnSecondEnumeration)
        {
            _inner = items.ToList();
            _throwOnSecond = throwOnSecondEnumeration;
        }

        public T this[int index] { get => _inner[index]; set => _inner[index] = value; }
        public int Count => _inner.Count;
        public bool IsReadOnly => false;
        public void Add(T item) => _inner.Add(item);
        public void Clear() => _inner.Clear();
        public bool Contains(T item) => _inner.Contains(item);
        public void CopyTo(T[] array, int arrayIndex) => _inner.CopyTo(array, arrayIndex);
        public int IndexOf(T item) => _inner.IndexOf(item);
        public void Insert(int index, T item) => _inner.Insert(index, item);
        public bool Remove(T item) => _inner.Remove(item);
        public void RemoveAt(int index) => _inner.RemoveAt(index);

        public IEnumerator<T> GetEnumerator()
        {
            _enumerations++;
            if (!_throwOnSecond || _enumerations >= 1)
            {
                yield return _inner[0];
                throw new InvalidOperationException("Simulated stream enumeration failure");
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
