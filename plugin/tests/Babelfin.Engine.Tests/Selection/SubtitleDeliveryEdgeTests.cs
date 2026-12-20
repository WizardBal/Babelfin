using System;
using System.Collections.Generic;
using Babelfin.Engine.Tests.Regression;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Settings;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Babelfin.Engine.Tests.Selection.Fx;

namespace Babelfin.Engine.Tests.Selection;

/// <summary>
/// Parallel-safe edge-case tests for unlabelled external subtitles and burned-in flags across scopes (E6 #28–29).
/// </summary>
public sealed class SubtitleDeliveryEdgeTests
{
    // #28: Newly added unlabelled external .srt leaves subtitles to Jellyfin (SubtitlesLeftUnlabelled=true); adding .eng.srt immediately switches to Babelfin-managed selection.
    [Fact]
    public void NewlyAddedUnlabelledExternalSrtLeavesSubtitlesToJellyfinUntilLabelledEngSrtIsAdded()
    {
        var user = ApiSafetyHost.Person();
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Dragon Ball Super: Broly" };
        var resolved = Ctx.Resolve(Ctx.Person(), null, Ctx.Movie(original: "ja")) with
        {
            Profile = OriginalAudio("en"),
        };
        var resolver = CallProxy.Create<IProfileResolver>((m, _) => m.Name == "Resolve" ? resolved : null).Proxy;
        var decider = new EngineTrackDecider(resolver, NullLogger<EngineTrackDecider>.Instance);

        var streams = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
            new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            new()
            {
                Index = 2,
                Type = MediaStreamType.Subtitle,
                Language = null,
                Codec = "subrip",
                IsExternal = true,
                Path = "/media/Movies/Dragon Ball Super Broly.srt",
            },
        };
        var source = new MediaSourceInfo
        {
            Id = "unlabelled-edge-source",
            Path = "/media/Movies/Dragon Ball Super Broly.mkv",
            DefaultAudioStreamIndex = 1,
            DefaultSubtitleStreamIndex = 2,
            MediaStreams = streams,
        };

        // Step 1: Only the unlabelled external .srt exists -> left to Jellyfin with SubtitlesLeftUnlabelled=true.
        var unlabelled = decider.Decide(movie, source, user)!;
        Assert.Equal(1, unlabelled.AudioIndex);
        Assert.Null(unlabelled.SubtitleIndex);
        Assert.True(unlabelled.SubtitleLeftUnlabelled);
        Assert.True(unlabelled.Engine!.SubtitlesLeftToVideo);
        Assert.True(unlabelled.Engine.SubtitlesLeftUnlabelled);
        Assert.True(unlabelled.Engine.Has("subs.unlabelled.videodefault"));

        // Step 2: Labelled .eng.srt added (rescued via filename hint even with null Language) -> immediately switches to Babelfin-managed selection.
        streams.Add(new MediaStream
        {
            Index = 3,
            Type = MediaStreamType.Subtitle,
            Language = null,
            Codec = "subrip",
            IsExternal = true,
            Path = "/media/Movies/Dragon Ball Super Broly.eng.srt",
        });

        var labelled = decider.Decide(movie, source, user)!;
        Assert.Equal(1, labelled.AudioIndex);
        Assert.Equal(3, labelled.SubtitleIndex);
        Assert.False(labelled.SubtitleLeftUnlabelled);
        Assert.False(labelled.Engine!.SubtitlesLeftToVideo);
        Assert.False(labelled.Engine.SubtitlesLeftUnlabelled);
    }

    // #29: Burned-in language flag (Movie/Series/Library) suppresses newly added external subtitle in that language while still picking a different wanted language external sub.
    [Fact]
    public void BurnedInLanguageFlagSuppressesMatchingExternalSubWhilePickingOtherWantedLanguageExternalSub()
    {
        var streams = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
            new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
            new() { Index = 2, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "subrip", IsExternal = true, Path = "/media/Show/Item.eng.srt" },
            new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "spa", Codec = "subrip", IsExternal = true, Path = "/media/Show/Item.spa.srt" },
        };
        var tracks = StreamMapper.Map(streams, "/media/Show/Item.mkv");

        void VerifyScope(ItemContext context, PersonSettings englishViewer, PersonSettings spanishViewer, PluginConfiguration admin)
        {
            var engResolved = Ctx.Resolve(englishViewer, admin, context);
            var engFacts = new ItemFacts("ja", null, engResolved.BurnedInLanguages);
            var engDecision = Selector.Decide(tracks, engFacts, engResolved.Profile);
            Assert.Null(engDecision.SubtitleIndex);
            Assert.True(engDecision.Has("subs.burnedin"));

            var spaResolved = Ctx.Resolve(spanishViewer, admin, context);
            var spaFacts = new ItemFacts("ja", null, spaResolved.BurnedInLanguages);
            var spaDecision = Selector.Decide(tracks, spaFacts, spaResolved.Profile);
            Assert.Equal(3, spaDecision.SubtitleIndex);
            Assert.False(spaDecision.Has("subs.burnedin"));
        }

        PersonSettings ViewerWanting(string lang)
        {
            var p = Ctx.Person(new[] { lang }, new[] { lang });
            p.Everyday.ForeignTitles = ForeignTitlesRule.OriginalWithSubtitles;
            p.Everyday.WhenAudioNotUnderstood = SubtitleWant.Full;
            p.Everyday.SubtitleLanguages = new[] { lang };
            return p;
        }

        // Scope 1: Movie (Title) burned-in English flag.
        var movieAdmin = new PluginConfiguration
        {
            BurnedIn = new List<BurnedInFlag>
            {
                new() { ItemId = Ids.N(Ids.Item), Scope = OverrideScope.Title, Languages = new List<string> { "en" } },
            },
        };
        VerifyScope(Ctx.Movie(original: "ja"), ViewerWanting("en"), ViewerWanting("es"), movieAdmin);

        // Scope 2: Series burned-in English flag.
        var seriesAdmin = new PluginConfiguration
        {
            BurnedIn = new List<BurnedInFlag>
            {
                new() { ItemId = Ids.N(Ids.Series), Scope = OverrideScope.Series, Languages = new List<string> { "en" } },
            },
        };
        VerifyScope(Ctx.Episode(original: "ja"), ViewerWanting("en"), ViewerWanting("es"), seriesAdmin);

        // Scope 3: Library burned-in English flag.
        var libraryAdmin = new PluginConfiguration
        {
            BurnedIn = new List<BurnedInFlag>
            {
                new() { ItemId = Ids.N(Ids.Anime), Scope = OverrideScope.Library, Languages = new List<string> { "en" } },
            },
        };
        VerifyScope(Ctx.Episode(libraryName: "Anime", original: "ja"), ViewerWanting("en"), ViewerWanting("es"), libraryAdmin);
    }
}

/// <summary>
/// Process-globals edge-case test for <see cref="EngineTrackDecider"/> BurnInSubtitles interaction with <see cref="DeviceProfile"/> (E6 #30).
/// </summary>
[Collection(ProcessGlobalsCollection.Name)]
public sealed class SubtitleDeliveryBurnInEdgeTests : IDisposable
{
    private readonly LocalStorageTestHost _host = new();

    public void Dispose() => _host.Dispose();

    // #30: EngineTrackDecider BurnInSubtitles interaction: when chosen subtitle requires burn-in on client's DeviceProfile, audio device-playability tie-break clears (WithoutAudio()), reverting audio to highest quality.
    [Fact]
    public void ChosenSubtitleRequiringBurnInClearsAudioPlayabilityTieBreakAndRevertsToHighestQualityAudio()
    {
        var config = new PluginConfiguration
        {
            ConfigVersion = PluginConfiguration.CurrentVersion,
            PreferPlayableTracks = true,
        };
        _host.CreatePlugin(config);

        var user = ApiSafetyHost.Person();
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Dragon Ball Super: Broly" };
        var resolved = Ctx.Resolve(Ctx.Person(), config, Ctx.Movie(original: "ja")) with
        {
            Profile = OriginalAudio("en") with { Format = FormatPreference.Neutral },
        };
        var resolver = CallProxy.Create<IProfileResolver>((m, _) => m.Name == "Resolve" ? resolved : null).Proxy;
        var decider = new EngineTrackDecider(resolver, NullLogger<EngineTrackDecider>.Instance);

        // Client can direct-play MKV with H.264 + AAC (NOT TrueHD) and supports SRT externally (PGS must be burned in).
        var profile = new DeviceProfile
        {
            Name = "WebBrowser",
            MaxStreamingBitrate = 120_000_000,
            DirectPlayProfiles = new[]
            {
                new DirectPlayProfile
                {
                    Type = DlnaProfileType.Video,
                    Container = "mkv",
                    VideoCodec = "h264",
                    AudioCodec = "aac",
                },
            },
            SubtitleProfiles = new[]
            {
                new SubtitleProfile { Format = "srt", Method = SubtitleDeliveryMethod.External },
            },
        };

        // Case A: Showable external .srt subtitle -> direct play works, so audio tie-break picks direct-playable AAC (1) over TrueHD 8ch (2).
        var showableSource = new MediaSourceInfo
        {
            Id = "showable-sub-src",
            Container = "mkv",
            Path = "/media/Movies/Broly.mkv",
            Bitrate = 8_000_000,
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "truehd", Channels = 8 },
                new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "srt", IsExternal = true, SupportsExternalStream = true, Path = "/media/Movies/Broly.eng.srt" },
            },
        };

        var showableProbe = DeviceCapabilityProbe.Probe(profile, showableSource, PlaybackLimits.None)!;
        Assert.Empty(showableProbe.BurnInSubtitles);
        Assert.Contains(1, showableProbe.PlayableAudio!);
        Assert.DoesNotContain(2, showableProbe.PlayableAudio!);

        TrackDecision withShowableSub;
        using (PlaybackDevice.Open(profile, PlaybackLimits.None, movie.Id, showableSource.Id))
        {
            withShowableSub = decider.Decide(movie, showableSource, user)!;
        }

        Assert.Equal(1, withShowableSub.AudioIndex);
        Assert.Equal(3, withShowableSub.SubtitleIndex);
        Assert.True(withShowableSub.DeviceChanged);
        Assert.Equal(2, withShowableSub.BaseAudioIndex);

        // Case B: Only a PGS subtitle exists (requires burn-in on this DeviceProfile) -> WithoutAudio() clears audio tie-break and reverts to highest-quality TrueHD 8ch (2).
        var burnInSource = new MediaSourceInfo
        {
            Id = "burnin-sub-src",
            Container = "mkv",
            Path = "/media/Movies/Broly-PGS.mkv",
            Bitrate = 8_000_000,
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            MediaStreams = new List<MediaStream>
            {
                new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
                new() { Index = 1, Type = MediaStreamType.Audio, Language = "jpn", Codec = "aac", Channels = 2 },
                new() { Index = 2, Type = MediaStreamType.Audio, Language = "jpn", Codec = "truehd", Channels = 8 },
                new() { Index = 3, Type = MediaStreamType.Subtitle, Language = "eng", Codec = "pgssub", IsExternal = false },
            },
        };

        var probe = DeviceCapabilityProbe.Probe(profile, burnInSource, PlaybackLimits.None)!;
        Assert.Contains(3, probe.BurnInSubtitles);
        Assert.Contains(1, probe.PlayableAudio!);
        Assert.DoesNotContain(2, probe.PlayableAudio!);

        TrackDecision withBurnInSub;
        using (PlaybackDevice.Open(profile, PlaybackLimits.None, movie.Id, burnInSource.Id))
        {
            withBurnInSub = decider.Decide(movie, burnInSource, user)!;
        }

        Assert.Equal(2, withBurnInSub.AudioIndex);
        Assert.Equal(3, withBurnInSub.SubtitleIndex);
        Assert.False(withBurnInSub.DeviceChanged);
        Assert.Null(withBurnInSub.DeviceFree);
    }
}
