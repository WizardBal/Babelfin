using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Babelfin.Activity;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Compat;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Classification;
using Jellyfin.Plugin.Babelfin.Engine.Languages;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Playback;
using Jellyfin.Plugin.Babelfin.Resolution;
using Jellyfin.Plugin.Babelfin.Seeding;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Web;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using SelectionPreference = Jellyfin.Plugin.Babelfin.Engine.Selection.Preference;
using static Babelfin.Engine.Tests.Selection.Fx;

namespace Babelfin.Engine.Tests.Regression;

[Collection("Babelfin process globals")]
public sealed class PlaybackAndApiHardeningTests
{
    private static readonly DateTime T0 = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task PlaybackMonitor_ConcurrentReportDuringChoiceLookup_DefersBaselineAndCorrectsOnceExpectedArrives()
    {
        using var host = new LocalStorageTestHost();
        host.CreatePlugin(new PluginConfiguration
        {
            ConfigVersion = PluginConfiguration.CurrentVersion,
            CorrectAfterStart = CorrectAfterStartMode.On,
        });

        // Direct Evaluate contract while lookup is pending vs after expected tracks arrive.
        var play = new PlayRecord { ChoiceLookupPending = true, HasExpected = false };
        var commands = new[] { GeneralCommandType.SetAudioStreamIndex, GeneralCommandType.SetSubtitleStreamIndex };
        var duringLookup = PlaybackMonitor.Evaluate(play, 1, -1, T0, CorrectAfterStartMode.On, 5, false, commands);
        Assert.False(duringLookup.HasCommands);
        Assert.False(duringLookup.Manual);
        Assert.False(play.HasReport);
        Assert.Null(play.FirstIndexedAt);
        Assert.Null(play.LastReportedAudio);
        Assert.Null(play.LastReportedSubtitle);

        play.HasExpected = true;
        play.ChoiceLookupPending = false;
        play.ExpectedAudio = 2;
        play.ExpectedSubtitle = 4;
        play.ChoiceAudio = 2;
        play.ChoiceSubtitle = 4;
        var afterLookup = PlaybackMonitor.Evaluate(play, 1, -1, T0.AddSeconds(1), CorrectAfterStartMode.On, 5, false, commands);
        Assert.Equal(2, afterLookup.SendAudio);
        Assert.Equal(4, afterLookup.SendSubtitle);
        Assert.True(play.HasReport);

        play.ChoiceLookupPending = true;
        play.ResetPlay();
        Assert.False(play.ChoiceLookupPending);

        // Concurrent HandleReport race: progress report during blocked Choice(...) does not poison correction-after-start.
        var now = T0;
        var user = new User("RaceTester", "Default", "Default") { Id = Guid.NewGuid() };
        var store = host.Store;
        store.GetOrCreate(user.Id, () => new PersonSettings
        {
            UserId = user.Id,
            Everyday = new SettingsLayer
            {
                Understood = new[] { "en" },
                Reads = new[] { "en" },
                WhenAudioUnderstood = SubtitleWant.Full,
                WhenAudioNotUnderstood = SubtitleWant.Full,
                AudioChain = new[] { new AudioStepSetting(AudioStepKind.Language, "en") },
            },
        });

        var item = new Movie { Id = Guid.NewGuid(), Name = "Race Movie" };
        var source = new MediaSourceInfo
        {
            Id = "src1",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = -1,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac" },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "eng", Codec = "aac" },
                new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip" },
            },
        };

        var stats = new DecoratorStats(() => now);
        var trackDecision = new TrackDecision(2, 3, Array.Empty<string>(), 2, 3, "Pick English");
        var enteredLookup = new ManualResetEventSlim(false);
        var releaseLookup = new ManualResetEventSlim(false);
        var sources = CallProxy.Create<IMediaSourceManager>((method, _) =>
        {
            if (method.Name != nameof(IMediaSourceManager.GetStaticMediaSources))
            {
                return null;
            }

            enteredLookup.Set();
            Assert.True(releaseLookup.Wait(TimeSpan.FromSeconds(5)));
            source.DefaultAudioStreamIndex = 2;
            source.DefaultSubtitleStreamIndex = 3;
            stats.Record(user.Id, item.Id, source.Id, new DecisionRecord(now, 1, -1, trackDecision, DecisionOutcome.Applied), source);
            return new[] { source };
        }).Proxy;
        var users = CallProxy.Create<IUserManager>((method, args) => method.Name == nameof(IUserManager.GetUserById) && (Guid)args[0]! == user.Id ? user : null).Proxy;
        var library = CallProxy.Create<ILibraryManager>().Proxy;
        var sentCommands = new List<GeneralCommand>();
        var sessions = CallProxy.Create<ISessionManager>((method, args) =>
        {
            if (method.Name == nameof(ISessionManager.SendGeneralCommand))
            {
                sentCommands.Add((GeneralCommand)args[2]!);
                return Task.CompletedTask;
            }

            return null;
        }).Proxy;
        var resolver = CallProxy.Create<IProfileResolver>((_, _) =>
            ProfileResolver.Resolve(store.TryGet(user.Id)!, new PluginConfiguration(), ItemContext.None, LanguageTable.Default)).Proxy;
        var registry = new PlayRegistry(() => now);
        var activity = new ListActivityLog();
        var recorder = new TrackChangeRecorder(resolver, store, activity, NullLogger<TrackChangeRecorder>.Instance);
        var monitor = new PlaybackMonitor(sessions, registry, recorder, sources, users, library, activity, NullLogger<PlaybackMonitor>.Instance, stats);

        var startSession = new SessionInfo(sessions, NullLogger.Instance)
        {
            Id = "race-session",
            UserId = user.Id,
            PlayState = new PlayerStateInfo { AudioStreamIndex = null, SubtitleStreamIndex = null, MediaSourceId = "src1" },
            Capabilities = new ClientCapabilities
            {
                SupportedCommands = new[] { GeneralCommandType.SetAudioStreamIndex, GeneralCommandType.SetSubtitleStreamIndex },
            },
        };
        var progressSession = new SessionInfo(sessions, NullLogger.Instance)
        {
            Id = "race-session",
            UserId = user.Id,
            PlayState = new PlayerStateInfo { AudioStreamIndex = 1, SubtitleStreamIndex = -1, MediaSourceId = "src1" },
            Capabilities = new ClientCapabilities
            {
                SupportedCommands = new[] { GeneralCommandType.SetAudioStreamIndex, GeneralCommandType.SetSubtitleStreamIndex },
            },
        };

        var handleReport = typeof(PlaybackMonitor).GetMethod("HandleReport", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var startArgs = new PlaybackProgressEventArgs { Session = startSession, Item = item, MediaSourceId = "src1" };
        var progressArgs = new PlaybackProgressEventArgs { Session = progressSession, Item = item, MediaSourceId = "src1" };

        var t1 = Task.Run(() => handleReport.Invoke(monitor, new object?[] { startArgs }));
        Assert.True(enteredLookup.Wait(TimeSpan.FromSeconds(5)));

        // Second report arrives mid-lookup with wrong tracks (1, -1).
        now = now.AddSeconds(1);
        handleReport.Invoke(monitor, new object?[] { progressArgs });
        var mid = registry.Get("race-session")!;
        Assert.True(mid.ChoiceLookupPending);
        Assert.False(mid.HasReport);
        Assert.Null(mid.LastReportedAudio);
        Assert.Null(mid.LastReportedSubtitle);
        Assert.Empty(sentCommands);

        releaseLookup.Set();
        await t1;

        var afterT1 = registry.Get("race-session")!;
        Assert.False(afterT1.ChoiceLookupPending);
        Assert.True(afterT1.HasExpected);
        Assert.False(afterT1.Trusted);
        Assert.Equal(2, afterT1.ExpectedAudio);
        Assert.Equal(3, afterT1.ExpectedSubtitle);

        // Next progress report arrives after lookup finishes and receives correction commands.
        now = now.AddSeconds(1);
        handleReport.Invoke(monitor, new object?[] { progressArgs });

        var done = registry.Get("race-session")!;
        Assert.True(done.HasReport);
        Assert.Equal(2, done.CommandedAudio);
        Assert.Equal(3, done.CommandedSubtitle);
        Assert.Contains(sentCommands, c => c.Name == GeneralCommandType.SetAudioStreamIndex);
        Assert.Contains(sentCommands, c => c.Name == GeneralCommandType.SetSubtitleStreamIndex);
    }

    [Fact]
    public void TrackSelector_ManualSubtitle_BeatsBurnedInLanguages()
    {
        var tracks = new[]
        {
            Audio(1, "jpn"),
            Sub(2, "eng", title: "Full"),
            Sub(3, "eng", title: "SDH", hi: true),
        };
        var sdhDescriptor = TrackDescriptor.From(Classify(tracks[2]));
        var item = Item(original: "ja", burned: new[] { "en" });

        var pickedSdh = Decide(tracks, OriginalAudio("en"), item, manual: new ManualOverride(null, false, sdhDescriptor));
        Assert.Equal(3, pickedSdh.SubtitleIndex);
        Assert.True(pickedSdh.Has("subs.manual"));
        Assert.False(pickedSdh.Has("subs.burnedin"));

        var pickedOff = Decide(tracks, OriginalAudio("en"), item, manual: new ManualOverride(null, true, null));
        Assert.Null(pickedOff.SubtitleIndex);
        Assert.True(pickedOff.Has("subs.manual.off"));
        Assert.False(pickedOff.Has("subs.burnedin"));

        var missing = new TrackDescriptor("ko", null, "full", "Korean", null, null);
        var missedToBurnedIn = Decide(tracks, OriginalAudio("en"), item, manual: new ManualOverride(null, false, missing));
        Assert.Null(missedToBurnedIn.SubtitleIndex);
        Assert.True(missedToBurnedIn.Has("subs.manual.nomatch"));
        Assert.True(missedToBurnedIn.Has("subs.burnedin"));
    }

    [Fact]
    public void TrackSelector_FullInAnyBackupLanguage_DefersUncertainForcedCoverage()
    {
        var tracks = new[]
        {
            Audio(1, "jpn"),
            // Forced with no full/partial keyword triggers HasUncertainForcedCoverage.
            Sub(2, "fra", isForced: true),
            Sub(3, "deu"),
        };
        var baseProfile = Starter(new[] { "en" }, new[] { "fra", "deu" }) with
        {
            SubtitleLanguages = new[] { "en" },
            WhenAudioNotUnderstood = SubtitleWant.Full,
            IfNothingMatches = WhenNothingMatches.FullInAnyBackupLanguage,
        };

        var prefersCertain = Decide(tracks, baseProfile, Item("ja"));
        Assert.Equal(3, prefersCertain.SubtitleIndex);
        Assert.True(prefersCertain.Has("subs.fallback"));

        var fallsBackToUncertain = Decide(tracks.Take(2).ToArray(), baseProfile with { Reads = new[] { "fra" } }, Item("ja"));
        Assert.Equal(2, fallsBackToUncertain.SubtitleIndex);
        Assert.True(fallsBackToUncertain.Has("subs.fallback"));
    }

    [Fact]
    public void OverrideEdits_AfterSettingsChange_ChecksEveryAudioAndSubtitleField()
    {
        static ManualMemory Sample() => new()
        {
            Audio = new RememberedTrack { Language = "en", Kind = "normal" },
            Subtitle = new RememberedTrack { Language = "ja", Kind = "full" },
            SubtitlesOff = true,
        };

        var audioMutations = new Action<SettingsLayer>[]
        {
            l => l.AvoidCommentary = false,
            l => l.UsesAudioDescription = true,
            l => l.TieBreaks = new[] { TieBreak.DefaultFlag },
            l => l.UnlabelledAudio = UnlabelledAudioRule.OriginalLanguage,
            l => l.UnlabelledAudioLanguage = "fr",
            l => l.OriginalSource = OriginalLanguageSource.FlagThenMetadata,
        };

        foreach (var mutate in audioMutations)
        {
            var next = new SettingsLayer();
            mutate(next);
            var after = OverrideEdits.AfterSettingsChange(new SettingsLayer(), next, Sample());
            Assert.NotNull(after);
            Assert.Null(after!.Audio);
            Assert.NotNull(after.Subtitle);
            Assert.True(after.SubtitlesOff);
        }

        var subtitleMutations = new Action<SettingsLayer>[]
        {
            l => l.PrefersSdh = true,
            l => l.Sdh = SelectionPreference.Prefer,
            l => l.Format = FormatPreference.TextOnly,
            l => l.Embedded = EmbeddedPreference.PreferExternal,
            l => l.IfNothingMatches = WhenNothingMatches.FullInAnyBackupLanguage,
            l => l.UnknownAudioCountsAsUnderstood = true,
        };

        foreach (var mutate in subtitleMutations)
        {
            var next = new SettingsLayer();
            mutate(next);
            var after = OverrideEdits.AfterSettingsChange(new SettingsLayer(), next, Sample());
            Assert.NotNull(after);
            Assert.NotNull(after!.Audio);
            Assert.Null(after.Subtitle);
            Assert.False(after.SubtitlesOff);
        }

        var unchanged = OverrideEdits.AfterSettingsChange(new SettingsLayer(), new SettingsLayer { Memory = MemoryScope.Season }, Sample());
        Assert.NotNull(unchanged!.Audio);
        Assert.NotNull(unchanged.Subtitle);
        Assert.True(unchanged.SubtitlesOff);
    }

    [Fact]
    public void AdminController_And_MigrationController_ReturnSnapshotsAndHandleErrors()
    {
        using var host = new LocalStorageTestHost();
        var initial = new PluginConfiguration
        {
            ConfigVersion = PluginConfiguration.CurrentVersion,
            Enabled = true,
            LastUpgradeNote = "Migrated v1",
            AppModes = new List<AppMode> { new() { Client = "Web", Mode = AppModeKind.Trust } },
        };
        var plugin = host.CreatePlugin(initial);
        var admin = ApiSafetyHost.Admin(host.Store);

        var snapshot = Assert.IsType<PluginConfiguration>(Assert.IsType<OkObjectResult>(admin.GetSettings().Result).Value);
        Assert.NotSame(plugin.Configuration, snapshot);
        snapshot.Enabled = false;
        snapshot.AppModes.Clear();
        Assert.True(plugin.Configuration.Enabled);
        Assert.Single(plugin.Configuration.AppModes);

        var savedSnapshot = Assert.IsType<PluginConfiguration>(Assert.IsType<OkObjectResult>(admin.PutSettings(new PluginConfiguration { Enabled = false }, "enabled").Result).Value);
        Assert.NotSame(plugin.Configuration, savedSnapshot);
        savedSnapshot.Enabled = true;
        Assert.False(plugin.Configuration.Enabled);

        Assert.NotEmpty(typeof(MigrationController).GetCustomAttributes(typeof(StorageApiErrorsAttribute), false));
        var beforeAck = plugin.Configuration;
        var migrations = new MigrationController(host.Store);
        Assert.IsType<NoContentResult>(migrations.Acknowledge());
        Assert.Equal("Migrated v1", beforeAck.LastUpgradeNote);
        Assert.NotSame(beforeAck, plugin.Configuration);
        Assert.Equal(string.Empty, plugin.Configuration.LastUpgradeNote);
    }

    [Fact]
    public async Task PersonSettingsSave_And_Reset_PassStoreToSyncRememberFlags()
    {
        using var host = new LocalStorageTestHost();
        host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion });
        var user = ApiSafetyHost.Person();
        var store = new ApiSafetyStore();
        store.Inner.Save(new PersonSettings
        {
            UserId = user.Id,
            HandleNextEpisode = true,
            JellyfinChanges = new JellyfinChanges { RememberAudioSelections = true },
        });

        // flags.Store == null leaves JellyfinChanges non-null in store after RestoreAsync, which SyncRememberFlagsAsync detects only when store is passed.
        var flagsWithoutStoreClear = new ApiSafetyFlags { ReportFailure = false, Store = null };
        var admin = ApiSafetyHost.Admin(store, flagsWithoutStoreClear, user);
        admin.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        var body = store.TryGet(user.Id)!.Clone();
        body.HandleNextEpisode = false;
        var response = await admin.PutUserSettings(user.Id, body, true);
        Assert.IsType<OkObjectResult>(response.Result);
        Assert.Equal(PersonDocuments.FlagsNotRestored, admin.ControllerContext.HttpContext.Response.Headers[PersonSettingsSave.WarningHeader].ToString());

        // Reset passes _store to SyncRememberFlagsAsync; when server plugin is disabled, Reset restores flags and clears JellyfinChanges.
        host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion, Enabled = false });
        var resetStore = new ApiSafetyStore();
        resetStore.Inner.Save(new PersonSettings
        {
            UserId = user.Id,
            HandleNextEpisode = true,
            JellyfinChanges = new JellyfinChanges { RememberAudioSelections = true },
        });
        var flagsWithStore = new ApiSafetyFlags { ReportFailure = false, Store = resetStore };
        var me = ApiSafetyHost.Me(resetStore, user, flagsWithStore);
        Assert.IsType<OkObjectResult>((await me.Reset()).Result);
        Assert.Equal(new[] { user.Id }, flagsWithStore.Restored);
        Assert.Null(resetStore.TryGet(user.Id)!.JellyfinChanges);
    }

    [Fact]
    public void PersonSettings_ApplyTemplate_ClearsAssumedEntriesForTemplateFields()
    {
        var seeded = PersonSeeder.Seed(new SeedInputs(Guid.NewGuid(), "Alice", null, null, null, null, "en", T0), LanguageTable.Default);
        Assert.Equal(2, seeded.Seed!.Assumed.Count);

        seeded.ApplyTemplate(new PersonSettings
        {
            Everyday = new SettingsLayer { Understood = new[] { "ja" } },
        });
        var remaining = Assert.Single(seeded.Seed.Assumed);
        Assert.Equal(SettingsFields.Reads, remaining.Field);

        seeded.ApplyTemplate(new PersonSettings
        {
            Everyday = new SettingsLayer { Understood = new[] { "ja" }, Reads = new[] { "en" } },
        });
        Assert.Empty(seeded.Seed.Assumed);
    }

    [Fact]
    public void BabelfinController_Choice_ExposesAssumedAudioLanguage_AndPrefersDecisionForSource()
    {
        var user = ApiSafetyHost.Person();
        var item = new Movie { Id = Guid.NewGuid(), Name = "Silent/Unlabelled", OriginalLanguage = "ja" };
        var source = new MediaSourceInfo
        {
            Id = "src1",
            DefaultAudioStreamIndex = 1,
            MediaStreams = new List<MediaStream> { new() { Index = 1, Type = MediaStreamType.Audio, Language = null, Codec = "aac" } },
        };
        var tracks = StreamMapper.Map(source.MediaStreams, source.Path).ToArray();
        var assumedProfile = Starter("ja") with { UnlabelledAudio = UnlabelledAudioRule.OriginalLanguage };
        var assumedDecision = EngineServices.Current.Selector.Decide(tracks, Item(original: "ja"), assumedProfile);
        Assert.True(assumedDecision.Has(TraceCodes.AudioUnlabelledAssumed));

        var staleProfile = Starter("en");
        var staleDecision = EngineServices.Current.Selector.Decide(tracks, ItemFacts.None, staleProfile);

        var stats = new DecoratorStats();
        stats.Record(user.Id, item.Id, "src1", new DecisionRecord(T0, 1, -1, new TrackDecision(1, -1, Array.Empty<string>(), 1, -1, "assumed fresh", assumedDecision), DecisionOutcome.Applied), source);
        stats.Record(user.Id, item.Id, "src1", new DecisionRecord(T0, 1, -1, new TrackDecision(1, -1, Array.Empty<string>(), 1, -1, "stale cache", staleDecision), DecisionOutcome.Applied));

        var store = new FakePersonStore();
        store.Save(new PersonSettings { UserId = user.Id });
        var library = CallProxy.Create<ILibraryManager>((method, args) => method.Name == nameof(ILibraryManager.GetItemById) ? item : null).Proxy;
        var sources = CallProxy.Create<IMediaSourceManager>((method, _) => method.Name == nameof(IMediaSourceManager.GetStaticMediaSources) ? new[] { source } : null).Proxy;
        var controller = new BabelfinController(library, ApiSafetyHost.Users(user), sources, stats, new HostSettings(), new ConfigurationBuilder().Build(), store, new FakeLibraryFacts())
            { ControllerContext = ApiSafetyHost.Me(store, user).ControllerContext };

        var choice = Assert.Single(Assert.IsType<ChoiceDto[]>(Assert.IsType<OkObjectResult>(controller.Choice(item.Id)).Value));
        Assert.Equal("ja", choice.AudioLanguage);
        Assert.Equal("Japanese", choice.AudioName);
        Assert.Equal("assumed fresh", choice.Explanation);

        var explained = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(controller.Explain(item.Id, null)).Value)[0];
        Assert.Equal("assumed fresh", explained.GetProperty("explanation").GetString());
    }

    [Fact]
    public void ChoiceStatusController_Admin_Returns503OnLibraryFailure_AndHasStorageApiErrors()
    {
        Assert.NotEmpty(typeof(ChoiceStatusController).GetCustomAttributes(typeof(StorageApiErrorsAttribute), false));
        var user = ApiSafetyHost.Person();
        var store = new FakePersonStore();
        store.Save(new PersonSettings { UserId = user.Id });
        var library = CallProxy.Create<ILibraryManager>((method, _) => method.Name == nameof(ILibraryManager.GetVirtualFolders)
            ? throw new IOException("Library offline")
            : null).Proxy;

        var controller = new ChoiceStatusController(store, ApiSafetyHost.Users(user), library)
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        var unavailable = Assert.IsType<ObjectResult>(controller.Admin().Result);
        Assert.Equal(503, unavailable.StatusCode);
        var problem = Assert.IsType<ApiProblem>(unavailable.Value);
        Assert.Equal("library-unavailable", problem.Code);
    }

    [Fact]
    public async Task BabelfinMiddleware_DoesNotAddFrameAncestorsToWebIndex_WhileBabelfinPagesRestrictFraming()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["hostwebclient"] = "true" }).Build();
        var middleware = new BabelfinMiddleware(async context =>
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync("<html><body><h1>Jellyfin</h1></body></html>");
        }, NullLogger<BabelfinMiddleware>.Instance, new HostSettings { Resolved = true, BaseUrl = string.Empty }, configuration);

        var webIndex = new DefaultHttpContext();
        webIndex.Request.Method = HttpMethods.Get;
        webIndex.Request.Path = "/web/index.html";
        webIndex.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(webIndex);
        Assert.DoesNotContain("frame-ancestors", webIndex.Response.Headers.ContentSecurityPolicy.ToString(), StringComparison.OrdinalIgnoreCase);

        var configPage = new DefaultHttpContext();
        configPage.Request.Method = HttpMethods.Get;
        configPage.Request.Path = "/web/ConfigurationPage";
        configPage.Request.QueryString = new QueryString("?name=Babelfin");
        configPage.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(configPage);
        Assert.Contains("frame-ancestors 'self'", configPage.Response.Headers.ContentSecurityPolicy.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void RememberFlags_ImplementsIDisposable()
    {
        var store = new FakePersonStore();
        using var flags = new RememberFlags(ApiSafetyHost.Users(), store, new ListActivityLog(), NullLogger<RememberFlags>.Instance);
        Assert.IsAssignableFrom<IDisposable>(flags);
    }
}
