// Simulates a Jellyfin server (12.2 by default): the server assemblies (from the NuGet packages of the requested version) live in
// the default context; the plugin (compiled against the 12.0.0 packages) is loaded through a copy of Jellyfin's PluginLoadContext,
// validated with GetTypes(), checked for Jellyfin interface members it leaves to a default body and for any type implementing
// IMediaSourceManager (the wrapper must be built at runtime), instantiated, asked to register its services, its runtime-built media
// source manager wrapper is exercised, and every method is JIT-compiled so any member that doesn't exist in that version fails here
// instead of on the server. Usage: dotnet run -c Release [-p:JellyfinVersion=12.4.0] -- <plugin output folder>
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Serialization;

try
{
    return Run(args);
}
catch (Exception ex)
{
    Console.WriteLine("BIND TEST FAIL: " + ex);
    return 1;
}

static int Run(string[] args)
{
    var pluginDir = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "../../../../../src/Jellyfin.Plugin.Babelfin/bin/Release/net10.0"));
    var dll = Path.Combine(pluginDir, "Jellyfin.Plugin.Babelfin.dll");
    if (!File.Exists(dll)) throw new FileNotFoundException("Build the plugin first (Release)", dll);

    // The Jellyfin version this app was built against (App.csproj's JellyfinVersion, recorded as assembly metadata).
    var requested = RequestedJellyfinVersion();
    Console.WriteLine($"requested Jellyfin {requested}");
    // CI also names the version in BABELFIN_BINDTEST_JELLYFIN, so a build property that didn't reach the build can't pass as 12.2.
    var expected = Environment.GetEnvironmentVariable("BABELFIN_BINDTEST_JELLYFIN");
    if (!string.IsNullOrWhiteSpace(expected) && AssemblyVersionOf(expected) != requested)
    {
        throw new InvalidOperationException($"built against Jellyfin {requested}, but BABELFIN_BINDTEST_JELLYFIN asks for {expected}; pass --property:JellyfinVersion={expected}");
    }

    // The server's own assemblies, loaded in the default context like Jellyfin does.
    var server = new[] { typeof(BasePlugin).Assembly, typeof(IMediaSourceManager).Assembly, typeof(MediaStream).Assembly, typeof(Jellyfin.Data.Enums.MediaType).Assembly, typeof(User).Assembly };
    foreach (var a in server)
    {
        Console.WriteLine($"server {a.GetName().Name} {a.GetName().Version} ({(AssemblyLoadContext.GetLoadContext(a) == AssemblyLoadContext.Default ? "default context" : "OTHER context")})");
    }

    var alc = new PluginLoadContext(pluginDir);
    var asm = alc.LoadFromAssemblyPath(dll);
    Console.WriteLine($"loaded {asm.GetName().Name} {asm.GetName().Version} into '{AssemblyLoadContext.GetLoadContext(asm)?.Name ?? "?"}' ({AssemblyLoadContext.GetLoadContext(asm)?.GetType().Name})");

    var informational = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? string.Empty;
    Console.WriteLine("Informational version: " + informational);
    if (args.Length > 1)
    {
        if (args.Length != 3 || args[1] != "--source-commit" || !System.Text.RegularExpressions.Regex.IsMatch(args[2], "^[0-9a-f]{40}$"))
            throw new ArgumentException("Use --source-commit with a full lowercase commit id.");
        if (!informational.EndsWith("+" + args[2], StringComparison.Ordinal))
            throw new InvalidOperationException("The plugin informational version does not identify the expected source commit.");
    }

    var badRefs = new List<string>();
    foreach (var r in asm.GetReferencedAssemblies().Where(r => r.Name!.StartsWith("MediaBrowser", StringComparison.Ordinal) || r.Name!.StartsWith("Jellyfin", StringComparison.Ordinal)))
    {
        var loaded = alc.LoadFromAssemblyName(r);
        var context = AssemblyLoadContext.GetLoadContext(loaded) == AssemblyLoadContext.Default ? "default" : "plugin";
        Console.WriteLine($"  plugin references {r.Name} {r.Version} -> loaded {loaded.GetName().Version} ({context} context)");
        if (r.Version != new Version(12, 0, 0, 0)) badRefs.Add($"{r.Name} referenced as {r.Version}, expected 12.0.0.0");
        if (loaded.GetName().Version != requested) badRefs.Add($"{r.Name} loaded as {loaded.GetName().Version}, expected {requested}");
        if (context != "default") badRefs.Add($"{r.Name} was loaded into the plugin context; Jellyfin's types would not match");
    }

    if (badRefs.Count > 0) throw new InvalidOperationException("Reference check failed:\n  " + string.Join("\n  ", badRefs));

    Type[] types;
    try
    {
        types = asm.GetTypes(); // what Jellyfin does to validate a plugin
    }
    catch (ReflectionTypeLoadException ex)
    {
        throw new InvalidOperationException("GetTypes failed:\n  " + string.Join("\n  ", ex.LoaderExceptions.Select(e => e?.Message)), ex);
    }

    Console.WriteLine($"GetTypes OK: {types.Length} types");

    // Jellyfin's loader rejects the whole plugin when a type no longer matches a Jellyfin interface it implements. The media source
    // manager wrapper is therefore built at runtime (DispatchProxy) against the server's interface: no plugin type may implement it.
    var implementing = types.Where(t => typeof(IMediaSourceManager).IsAssignableFrom(t)).Select(t => t.FullName).ToList();
    if (implementing.Count > 0)
    {
        throw new InvalidOperationException("plugin types implement IMediaSourceManager; a change to that interface would make Jellyfin reject the plugin: " + string.Join(", ", implementing));
    }

    Console.WriteLine("no plugin type implements IMediaSourceManager");

    // GetTypes() accepts a Jellyfin interface member that Babelfin doesn't implement when the interface supplies a default body;
    // calls through Babelfin would then run that default instead of Jellyfin's real implementation. Fail on every such member.
    // Read in Jellyfin's source at v12.2 and v12.4, none of the interfaces Babelfin implements has a default member: IScheduledTask,
    // IEventConsumer<T>, IPluginServiceRegistrator, IHasWebPages, and through BasePlugin IPlugin, IHasPluginConfiguration and
    // IPluginAssembly. ASSUMPTION: the compiled 12.2.0 and 12.4.0 packages match that source.
    var unmapped = UnmappedJellyfinMembers(types);
    if (unmapped.Count > 0)
    {
        throw new InvalidOperationException($"Jellyfin {requested} interface members not implemented by Babelfin (the interface's default body would run):\n  " + string.Join("\n  ", unmapped));
    }

    Console.WriteLine("interface maps OK: every Jellyfin interface member is implemented");
    var pluginType = types.Single(t => typeof(IPlugin).IsAssignableFrom(t) && !t.IsAbstract);
    var regType = types.Single(t => typeof(IPluginServiceRegistrator).IsAssignableFrom(t) && !t.IsAbstract);
    Console.WriteLine($"plugin type {pluginType.FullName}, base {pluginType.BaseType} from the {(AssemblyLoadContext.GetLoadContext(pluginType.BaseType!.Assembly) == AssemblyLoadContext.Default ? "default" : "plugin")} context");

    var tmp = Directory.CreateTempSubdirectory("bfbind").FullName;

    // A schema-version 1 settings file with legacy probe fields, plus an admin everyday default
    // (audio: Japanese; subtitles: full English when the audio isn't understood). Loading it must upgrade to the current version,
    // retire the probe fields, clear the server-wide track defaults (version 4: neutral until someone chooses), keep the shipped
    // "Jellyfin for Android" app row (version 9) and copy the old file to babelfin/backups first.
    Directory.CreateDirectory(Path.Combine(tmp, "cfg"));
    File.WriteAllText(Path.Combine(tmp, "cfg", "Jellyfin.Plugin.Babelfin.xml"), """
        <?xml version="1.0" encoding="utf-8"?>
        <PluginConfiguration xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
          <ConfigVersion>1</ConfigVersion>
          <Enabled>true</Enabled>
          <DryRun>false</DryRun>
          <ProbeAudioLanguage>jpn</ProbeAudioLanguage>
          <ProbeSubtitleLanguage>eng</ProbeSubtitleLanguage>
          <ProbeReplaceRequestIndices>true</ProbeReplaceRequestIndices>
          <Everyday>
            <AudioChain>
              <AudioStepSetting><Kind>Language</Kind><Language>jpn</Language></AudioStepSetting>
              <AudioStepSetting><Kind>FileDefault</Kind></AudioStepSetting>
            </AudioChain>
            <WhenAudioNotUnderstood>Full</WhenAudioNotUnderstood>
            <SubtitleLanguages><string>eng</string></SubtitleLanguages>
          </Everyday>
        </PluginConfiguration>
        """.TrimStart());

    var plugin = (IPlugin)Activator.CreateInstance(pluginType, new object?[] { new FakePaths(tmp), new FakeXml(), null })!;
    Console.WriteLine($"instance: Name={plugin.Name} Id={plugin.Id} Version={plugin.Version}");
    var cfg = ((IHasPluginConfiguration)plugin).Configuration;
    var savedXml = File.ReadAllText(Path.Combine(tmp, "cfg", "Jellyfin.Plugin.Babelfin.xml"));
    var currentVersion = cfg.GetType().GetField("CurrentVersion", BindingFlags.Public | BindingFlags.Static)?.GetRawConstantValue()
        ?? throw new InvalidOperationException("PluginConfiguration.CurrentVersion not found");
    var versionTag = $"<ConfigVersion>{currentVersion}</ConfigVersion>";
    if (!versionTag.Equals("<ConfigVersion>9</ConfigVersion>", StringComparison.Ordinal) || !savedXml.Contains(versionTag, StringComparison.Ordinal))
    {
        throw new InvalidOperationException("settings were not upgraded and saved with " + versionTag + ":\n" + savedXml);
    }

    if (savedXml.Contains("Probe", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("the retired probe fields were written back:\n" + savedXml);
    }

    if (!savedXml.Contains("<Client>Jellyfin for Android</Client>", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("the version 9 upgrade did not leave the shipped Jellyfin for Android app row:\n" + savedXml);
    }

    if (savedXml.Contains("<Language>jpn</Language>", StringComparison.Ordinal) || savedXml.Contains("LastUpgradeNote", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("the server-wide track default survived the version 4 upgrade, or an upgrade note was written:\n" + savedXml);
    }

    var backups = Directory.Exists(Path.Combine(tmp, "babelfin", "backups")) ? Directory.GetFiles(Path.Combine(tmp, "babelfin", "backups"), "settings-version1-*.xml") : Array.Empty<string>();
    if (backups.Length != 1 || !File.ReadAllText(backups[0]).Contains("<Language>jpn</Language>", StringComparison.Ordinal) || !File.ReadAllText(backups[0]).Contains("<ProbeAudioLanguage>", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("the previous settings file was not copied to babelfin/backups before the upgrade (" + backups.Length + " copies)");
    }

    Console.WriteLine($"settings upgraded from version 1 and saved with {versionTag}; probe retired, server-wide track defaults cleared, the Jellyfin for Android app row present, the old file kept in {Path.GetFileName(backups[0])}, no upgrade note");

    // Now an admin default chosen after the upgrade (Japanese audio, full English when the audio isn't understood), set through
    // the plugin's own types so the decision below runs exactly as on the server.
    var pluginAssembly = pluginType.Assembly;
    var everyday = cfg.GetType().GetProperty("Everyday")!.GetValue(cfg)!;
    var stepType = pluginAssembly.GetType("Jellyfin.Plugin.Babelfin.Settings.AudioStepSetting", true)!;
    var kindType = pluginAssembly.GetType("Jellyfin.Plugin.Babelfin.Engine.Selection.AudioStepKind", true)!;
    var wantType = pluginAssembly.GetType("Jellyfin.Plugin.Babelfin.Engine.Selection.SubtitleWant", true)!;
    var chain = Array.CreateInstance(stepType, 2);
    chain.SetValue(Activator.CreateInstance(stepType, Enum.Parse(kindType, "Language"), "jpn", null), 0);
    chain.SetValue(Activator.CreateInstance(stepType, Enum.Parse(kindType, "VideoDefault"), null, null), 1);
    everyday.GetType().GetProperty("AudioChain")!.SetValue(everyday, chain);
    everyday.GetType().GetProperty("WhenAudioNotUnderstood")!.SetValue(everyday, Enum.Parse(wantType, "Full"));
    everyday.GetType().GetProperty("SubtitleLanguages")!.SetValue(everyday, new[] { "eng" });

    // RegisterServices on a collection that already holds Jellyfin's IMediaSourceManager.
    var core = new DummyMediaSourceManagerFactory();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IMediaSourceManager>(_ => core.Create());
    // The server services Babelfin's resolver asks for (Jellyfin types from the default context), reduced to what a decision needs.
    services.AddSingleton<ILibraryManager>(DispatchProxy.Create<ILibraryManager, EmptyLibraryManager>());
    services.AddSingleton<ICollectionManager>(DispatchProxy.Create<ICollectionManager, EmptyCollectionManager>());
    ((IPluginServiceRegistrator)Activator.CreateInstance(regType)!).RegisterServices(services, null!);
    var msmDescriptors = services.Count(s => s.ServiceType == typeof(IMediaSourceManager));
    Console.WriteLine($"registered {services.Count} services; IMediaSourceManager descriptors: {msmDescriptors}; index 0: {services[0].ServiceType.Name} -> {services[0].ImplementationType?.Name}");
    if (msmDescriptors != 1) throw new InvalidOperationException($"expected exactly one IMediaSourceManager descriptor, found {msmDescriptors}");
    if (services[0].ServiceType.Name != "IStartupFilter") throw new InvalidOperationException("Babelfin's startup filter is not at index 0");

    // Resolve the wrapper across the context boundary and let the engine decide with the admin everyday default above:
    // the person "bind" has no Jellyfin preferences, so Japanese isn't understood and full English subtitles (#4, not the forced #3) are wanted.
    using (var sp = services.BuildServiceProvider())
    {
        var msm = sp.GetRequiredService<IMediaSourceManager>();
        var user = new User("bind", "Default", "Default") { Id = Guid.NewGuid() };
        var item = new Episode { Id = Guid.NewGuid(), Name = "Bind test episode" };

        // The app has no compile-time reference to the plugin: ask the plugin's own type whether this is its wrapper. DispatchProxy
        // builds the wrapper's type at runtime, here in the collectible plugin context as on the server.
        var proxyType = pluginAssembly.GetType("Jellyfin.Plugin.Babelfin.Library.BabelfinMediaSourceProxy", true)!;
        var isBabelfin = (bool)proxyType.GetMethod("IsBabelfin", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, new object?[] { msm })!;
        var source = msm.GetStaticMediaSources(item, true, user)[0];
        Console.WriteLine($"resolved {msm.GetType().FullName} from {msm.GetType().Assembly.GetName().Name} (dynamic: {msm.GetType().Assembly.IsDynamic}, {(AssemblyLoadContext.GetLoadContext(msm.GetType().Assembly) == alc ? "plugin" : "other")} context), Babelfin's wrapper: {isBabelfin}; admin default jpn / full eng chose {source.DefaultAudioStreamIndex}/{source.DefaultSubtitleStreamIndex}");
        if (!isBabelfin)
        {
            throw new InvalidOperationException($"the resolved IMediaSourceManager ({msm.GetType().FullName}) is not Babelfin's wrapper on Jellyfin {requested} types");
        }

        if (source.DefaultAudioStreamIndex != 2 || source.DefaultSubtitleStreamIndex != 4)
        {
            throw new InvalidOperationException($"the wrapper did not apply the engine's choice 2/4 on Jellyfin {requested} types");
        }

        // A member Babelfin doesn't act on reaches the inner manager and its answer comes back.
        var protocol = msm.GetPathProtocol("http://bind.example/episode.mkv");
        Console.WriteLine($"forwarded GetPathProtocol to the inner manager: {protocol} (calls seen by the inner manager: {DummyMediaSourceManager.PathProtocolCalls})");
        if (protocol != MediaProtocol.Http || DummyMediaSourceManager.PathProtocolCalls != 1)
        {
            throw new InvalidOperationException($"GetPathProtocol was not forwarded to the inner manager on Jellyfin {requested} types (returned {protocol}, inner calls {DummyMediaSourceManager.PathProtocolCalls})");
        }

        // An exception from a forwarded member arrives as the inner manager threw it, never wrapped by reflection.
        Exception? thrown = null;
        try
        {
            msm.GetLiveStreamInfo("bind");
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        Console.WriteLine($"forwarded GetLiveStreamInfo threw {thrown?.GetType().FullName ?? "nothing"}");
        if (!ReferenceEquals(thrown, DummyMediaSourceManager.LiveStreamError))
        {
            throw new InvalidOperationException($"the inner manager's ArgumentException arrived as {thrown?.GetType().FullName ?? "nothing"} on Jellyfin {requested} types");
        }

        // The async path applies the choice too.
        var playback = msm.GetPlaybackMediaSources(item, user, false, true, CancellationToken.None).GetAwaiter().GetResult()[0];
        Console.WriteLine($"GetPlaybackMediaSources chose {playback.DefaultAudioStreamIndex}/{playback.DefaultSubtitleStreamIndex}");
        if (playback.DefaultAudioStreamIndex != 2 || playback.DefaultSubtitleStreamIndex != 4)
        {
            throw new InvalidOperationException($"the wrapper did not apply the engine's choice 2/4 to GetPlaybackMediaSources on Jellyfin {requested} types");
        }

        var personFile = Directory.GetFiles(Path.Combine(tmp, "babelfin", "users"), "*.json").SingleOrDefault();
        if (personFile is null || !File.ReadAllText(personFile).Contains("\"schemaVersion\": 4", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("the person's settings file was not seeded under babelfin/users");
        }

        Console.WriteLine($"seeded {Path.GetFileName(personFile)} on first decision");
    }

    // The device capability probe calls Jellyfin's profile helpers (container, video and audio conditions, the subtitle delivery
    // choice) and builds its transcoder stand-in at runtime: run it here, in the plugin's own context on this Jellyfin version, so a
    // helper that changed fails here instead of quietly turning "prefer tracks the app can play" off on the server.
    {
        var probeType = pluginAssembly.GetType("Jellyfin.Plugin.Babelfin.Decisions.DeviceCapabilityProbe", true)!;
        var limitsType = pluginAssembly.GetType("Jellyfin.Plugin.Babelfin.Decisions.PlaybackLimits", true)!;
        var noLimits = limitsType.GetProperty("None", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
            ?? throw new InvalidOperationException("PlaybackLimits.None not found");
        var probeMethod = probeType.GetMethod("Probe", BindingFlags.NonPublic | BindingFlags.Static, new[] { typeof(DeviceProfile), typeof(MediaSourceInfo), limitsType })
            ?? throw new InvalidOperationException("DeviceCapabilityProbe.Probe(DeviceProfile, MediaSourceInfo, PlaybackLimits) not found");
        var deviceSource = new MediaSourceInfo
        {
            Id = "bind-device",
            Path = "/media/bind/movie.mkv",
            Protocol = MediaProtocol.File,
            Container = "mkv",
            Bitrate = 8_000_000,
            SupportsDirectPlay = true,
            VideoType = VideoType.VideoFile,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264", Profile = "High", Level = 41, Width = 1920, Height = 1080, BitDepth = 8, IsDefault = true },
                new() { Index = 1, Type = MediaStreamType.Audio, Codec = "aac", Language = "eng", Channels = 2, SampleRate = 48000, IsDefault = true },
                new() { Index = 2, Type = MediaStreamType.Audio, Codec = "truehd", Language = "eng", Channels = 8, SampleRate = 48000 },
                new() { Index = 3, Type = MediaStreamType.Subtitle, Codec = "ass", Language = "eng" },
                new() { Index = 4, Type = MediaStreamType.Subtitle, Codec = "pgssub", Language = "eng" },
            },
        };
        var deviceProfile = new DeviceProfile
        {
            Name = "bind",
            MaxStreamingBitrate = 120_000_000,
            DirectPlayProfiles = new[] { new DirectPlayProfile { Container = "mkv", Type = DlnaProfileType.Video, VideoCodec = "h264", AudioCodec = "aac" } },
            ContainerProfiles = new[] { new ContainerProfile { Type = DlnaProfileType.Video, Container = "mkv", Conditions = new[] { new ProfileCondition(ProfileConditionType.LessThanEqual, ProfileConditionValue.NumAudioStreams, "8") } } },
            CodecProfiles = new[]
            {
                new CodecProfile { Type = CodecType.Video, Codec = "h264", Conditions = new[] { new ProfileCondition(ProfileConditionType.LessThanEqual, ProfileConditionValue.VideoLevel, "51") } },
                new CodecProfile { Type = CodecType.VideoAudio, Codec = "aac", Conditions = new[] { new ProfileCondition(ProfileConditionType.LessThanEqual, ProfileConditionValue.AudioChannels, "6") } },
            },
            SubtitleProfiles = new[] { new SubtitleProfile { Format = "ass", Method = SubtitleDeliveryMethod.External } },
        };

        var verdicts = probeMethod.Invoke(null, new[] { deviceProfile, deviceSource, noLimits })
            ?? throw new InvalidOperationException($"the device capability probe returned nothing for a profile and a source on Jellyfin {requested} types");
        string Read(string property) => verdicts.GetType().GetProperty(property)!.GetValue(verdicts) is IEnumerable<int> set ? string.Join(",", set.Order()) : "neutral";
        var failures = (IReadOnlyList<Exception>)verdicts.GetType().GetProperty("Failures")!.GetValue(verdicts)!;
        var (playable, showable, burnIn) = (Read("PlayableAudio"), Read("ShowableSubtitles"), Read("BurnInSubtitles"));
        Console.WriteLine($"device capability probe: playable audio {playable}, showable subtitles {showable}, burned-in subtitles {burnIn}, failures {failures.Count}");
        if (playable != "1" || showable != "3" || burnIn != "4" || failures.Count != 0)
        {
            throw new InvalidOperationException($"the device capability probe gave playable audio {playable}, showable subtitles {showable}, burned-in subtitles {burnIn} "
                + $"instead of 1, 3 and 4 with no failures on Jellyfin {requested} types:\n  " + string.Join("\n  ", failures.Select(f => f.ToString())));
        }
    }

    // A current old configuration with the retired activity field must remain untouched on startup.
    var legacyRoot = Directory.CreateTempSubdirectory("bfbind-activity").FullName;
    Directory.CreateDirectory(Path.Combine(legacyRoot, "cfg"));
    var legacyPath = Path.Combine(legacyRoot, "cfg", "Jellyfin.Plugin.Babelfin.xml");
    var legacyXml = $"<PluginConfiguration><ConfigVersion>{currentVersion}</ConfigVersion><ActivityRetentionDays>45</ActivityRetentionDays></PluginConfiguration>";
    File.WriteAllText(legacyPath, legacyXml);
    var legacyBytes = File.ReadAllBytes(legacyPath);
    var legacyPlugin = (IHasPluginConfiguration)Activator.CreateInstance(pluginType, new object?[] { new FakePaths(legacyRoot), new FakeXml(), null })!;
    if (!legacyBytes.SequenceEqual(File.ReadAllBytes(legacyPath)) || (int)legacyPlugin.Configuration.GetType().GetProperty("ActivityRetentionDays")!.GetValue(legacyPlugin.Configuration)! != 45)
        throw new InvalidOperationException("startup did not preserve the retired activity setting and original XML");
    Console.WriteLine("PASS: retired activity setting loads without rewriting XML");

    // downgrades preserve unknown XML until the admin explicitly saves.
    var futureRoot = Directory.CreateTempSubdirectory("bfbind-future").FullName;
    Directory.CreateDirectory(Path.Combine(futureRoot, "cfg"));
    var futurePath = Path.Combine(futureRoot, "cfg", "Jellyfin.Plugin.Babelfin.xml");
    const string futureXml = "<PluginConfiguration><ConfigVersion>999</ConfigVersion><Enabled>true</Enabled><FutureField>keep these bytes</FutureField></PluginConfiguration>";
    File.WriteAllText(futurePath, futureXml);
    var futurePlugin = (IHasPluginConfiguration)Activator.CreateInstance(pluginType, new object?[] { new FakePaths(futureRoot), new FakeXml(), null })!;
    if (File.ReadAllText(futurePath) != futureXml || (int)futurePlugin.Configuration.GetType().GetProperty("ConfigVersion")!.GetValue(futurePlugin.Configuration)! != 999)
        throw new InvalidOperationException("startup rewrote a newer-format configuration");
    var futureBackups = Directory.GetFiles(Path.Combine(futureRoot, "babelfin", "backups"), "settings-version999-*.xml");
    if (futureBackups.Length != 1 || File.ReadAllText(futureBackups[0]) != futureXml)
        throw new InvalidOperationException("startup did not preserve the full newer-format XML");
    var replacement = (MediaBrowser.Model.Plugins.BasePluginConfiguration)Activator.CreateInstance(cfg.GetType())!;
    replacement.GetType().GetProperty("ConfigVersion")!.SetValue(replacement, currentVersion);
    futurePlugin.UpdateConfiguration(replacement);
    if (!File.ReadAllText(futurePath).Contains(versionTag, StringComparison.Ordinal)
        || Directory.GetFiles(Path.Combine(futureRoot, "babelfin", "backups"), "settings-version999-*.xml").Any(file => File.ReadAllText(file) != futureXml))
        throw new InvalidOperationException("explicit save lost the preserved newer-format XML");
    Console.WriteLine("PASS: newer configuration retained byte-for-byte on startup; explicit save preserves an original backup");

    // JIT every method so any member reference that doesn't exist in the requested Jellyfin fails here, not on the server.
    var jitted = 0;
    var jitFailures = new List<string>();
    foreach (var t in types.Where(t => !t.ContainsGenericParameters))
    {
        foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Cast<MethodBase>()
            .Concat(t.GetConstructors(BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
            .Where(m => !m.IsAbstract && !m.ContainsGenericParameters && m.GetMethodBody() != null))
        {
            try
            {
                RuntimeHelpers.PrepareMethod(m.MethodHandle);
                jitted++;
            }
            catch (Exception ex)
            {
                jitFailures.Add($"{t.FullName}.{m.Name}: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    if (jitFailures.Count > 0) throw new InvalidOperationException($"JIT failed (member missing in Jellyfin {requested}?):\n  " + string.Join("\n  ", jitFailures));
    Console.WriteLine($"JIT of every plugin method OK ({jitted} methods and constructors)");
    Console.WriteLine("BIND TEST PASS");
    return 0;
}

// The version App.csproj restored the Jellyfin packages at, as a four-part assembly version (12.2.0 -> 12.2.0.0).
static Version RequestedJellyfinVersion()
{
    var text = typeof(PluginLoadContext).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().SingleOrDefault(a => a.Key == "JellyfinVersion")?.Value
        ?? throw new InvalidOperationException("App.csproj did not record JellyfinVersion");
    return AssemblyVersionOf(text);
}

// A package version as Jellyfin's assembly version: 12.4.0 -> 12.4.0.0; a prerelease suffix (12.5.0-rc1) is not part of it.
static Version AssemblyVersionOf(string packageVersion)
{
    var parsed = Version.Parse(packageVersion.Trim().Split('-', '+')[0]);
    return new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0));
}

// Every member of a Jellyfin interface that a Babelfin type gets from the interface's default body instead of implementing it.
static List<string> UnmappedJellyfinMembers(Type[] types)
{
    var unmapped = new List<string>();
    foreach (var type in types.Where(t => !t.IsInterface && !t.ContainsGenericParameters))
    {
        foreach (var iface in type.GetInterfaces())
        {
            var host = iface.Assembly.GetName().Name ?? string.Empty;
            if (!host.StartsWith("MediaBrowser", StringComparison.Ordinal) && !host.StartsWith("Jellyfin", StringComparison.Ordinal))
            {
                continue;
            }

            var map = type.GetInterfaceMap(iface);
            for (var i = 0; i < map.InterfaceMethods.Length; i++)
            {
                var target = map.TargetMethods[i];
                if (target is null || target.DeclaringType is null || target.DeclaringType.IsInterface)
                {
                    unmapped.Add($"{type.FullName} leaves {iface.FullName}.{map.InterfaceMethods[i].Name} unmapped");
                }
            }
        }
    }

    return unmapped;
}

// Adapted from Jellyfin Project contributors' PluginLoadContext.cs; loader body retained.
// https://github.com/jellyfin/jellyfin/blob/6c073e19ddf604b2369c638716164fdab4c952dc/Emby.Server.Implementations/Plugins/PluginLoadContext.cs
// Babelfin modifications (2026): local sealed fixture visibility; see NOTICE for licensing/provenance.
/// <summary>Jellyfin's plugin-loading policy used by the binding fixture.</summary>
sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;

    public PluginLoadContext(string path) : base(true)
    {
        _resolver = new AssemblyDependencyResolver(path);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
        if (assemblyPath is not null)
        {
            return LoadFromAssemblyPath(assemblyPath);
        }

        return null;
    }
}

/// <summary>A library manager with no libraries, no collection folders and no events; GetItemById finds nothing.</summary>
public class EmptyLibraryManager : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var name = targetMethod!.Name;
        if (name.StartsWith("add_", StringComparison.Ordinal) || name.StartsWith("remove_", StringComparison.Ordinal)) return null;
        var returnType = targetMethod.ReturnType;
        if (returnType == typeof(void)) return null;
        if (returnType.IsGenericType && (returnType.GetGenericTypeDefinition() == typeof(List<>) || returnType.GetGenericTypeDefinition() == typeof(IReadOnlyList<>) || returnType.GetGenericTypeDefinition() == typeof(IEnumerable<>)))
        {
            return Activator.CreateInstance(typeof(List<>).MakeGenericType(returnType.GetGenericArguments()[0]));
        }

        if (returnType.IsArray) return Array.CreateInstance(returnType.GetElementType()!, 0);
        return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
    }
}

/// <summary>A collection manager where nothing is in any collection.</summary>
public class EmptyCollectionManager : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var name = targetMethod!.Name;
        if (name.StartsWith("add_", StringComparison.Ordinal) || name.StartsWith("remove_", StringComparison.Ordinal)) return null;
        if (name == nameof(ICollectionManager.GetCollectionsContainingItem)) return Enumerable.Empty<MediaBrowser.Controller.Entities.Movies.BoxSet>();
        throw new NotSupportedException("EmptyCollectionManager." + name);
    }
}

/// <summary>Jellyfin's media source manager reduced to a few calls: a dual-audio source with defaults 1/3 (static and playback),
/// a path protocol, and a live stream lookup that throws.</summary>
sealed class DummyMediaSourceManagerFactory
{
    public IMediaSourceManager Create() => DispatchProxy.Create<IMediaSourceManager, DummyMediaSourceManager>();
}

public class DummyMediaSourceManager : DispatchProxy
{
    /// <summary>What GetLiveStreamInfo throws; it must reach the caller as this very exception.</summary>
    public static readonly ArgumentException LiveStreamError = new("bind test: no such live stream");

    private static int _pathProtocolCalls;

    /// <summary>Gets how often GetPathProtocol reached this manager.</summary>
    public static int PathProtocolCalls => Volatile.Read(ref _pathProtocolCalls);

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod!.Name)
        {
            case nameof(IMediaSourceManager.GetStaticMediaSources):
                return (IReadOnlyList<MediaSourceInfo>)new List<MediaSourceInfo> { Source() };
            case nameof(IMediaSourceManager.GetPlaybackMediaSources):
                return Task.FromResult<IReadOnlyList<MediaSourceInfo>>(new List<MediaSourceInfo> { Source() });
            case nameof(IMediaSourceManager.GetPathProtocol):
                Interlocked.Increment(ref _pathProtocolCalls);
                return args?[0] is string path && path.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? MediaProtocol.Http : MediaProtocol.File;
            case nameof(IMediaSourceManager.GetLiveStreamInfo):
                throw LiveStreamError;
            default:
                throw new NotSupportedException(targetMethod.Name);
        }
    }

    private static MediaSourceInfo Source()
    {
        MediaStream S(int i, MediaStreamType type, string lang, bool isDefault, bool forced = false) => new() { Index = i, Type = type, Language = lang, IsDefault = isDefault, IsForced = forced };
        return new MediaSourceInfo
        {
            Id = "bind",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = 3,
            MediaStreams = new List<MediaStream>
            {
                S(1, MediaStreamType.Audio, "eng", true), S(2, MediaStreamType.Audio, "jpn", false),
                S(3, MediaStreamType.Subtitle, "eng", true, true), S(4, MediaStreamType.Subtitle, "eng", false),
            },
        };
    }
}

sealed class FakePaths : IApplicationPaths
{
    public FakePaths(string r) { ProgramDataPath = r; }
    public string ProgramDataPath { get; }
    public string WebPath => ProgramDataPath;
    public string ProgramSystemPath => ProgramDataPath;
    public string DataPath => ProgramDataPath;
    public string ImageCachePath => ProgramDataPath;
    public string PluginsPath => Path.Combine(ProgramDataPath, "plugins");
    public string PluginConfigurationsPath => Path.Combine(ProgramDataPath, "cfg");
    public string LogDirectoryPath => ProgramDataPath;
    public string ConfigurationDirectoryPath => ProgramDataPath;
    public string SystemConfigurationFilePath => ProgramDataPath;
    public string CachePath => ProgramDataPath;
    public string TempDirectory => ProgramDataPath;
    public string VirtualDataPath => ProgramDataPath;
    public string TrickplayPath => ProgramDataPath;
    public string BackupPath => ProgramDataPath;
    public void MakeSanityCheckOrThrow() { }
    public void CreateAndCheckMarker(string path, string markerName, bool recursive = false) { }
}

sealed class FakeXml : IXmlSerializer
{
    public object DeserializeFromStream(Type type, Stream stream) => new System.Xml.Serialization.XmlSerializer(type).Deserialize(stream)!;
    public void SerializeToStream(object obj, Stream stream) => new System.Xml.Serialization.XmlSerializer(obj.GetType()).Serialize(stream, obj);
    public void SerializeToFile(object obj, string file) { Directory.CreateDirectory(Path.GetDirectoryName(file)!); using var f = File.Create(file); SerializeToStream(obj, f); }
    public object DeserializeFromFile(Type type, string file) { using var f = File.OpenRead(file); return DeserializeFromStream(type, f); }
    public object DeserializeFromBytes(Type type, byte[] buffer) { using var m = new MemoryStream(buffer); return DeserializeFromStream(type, m); }
}
