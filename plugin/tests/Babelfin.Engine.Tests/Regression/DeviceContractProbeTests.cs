using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Web;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// The startup contract probe's checks of what preferring tracks the app can play relies on: the PlaybackInfo request body's device
/// profile, bitrate and direct-play properties, and the device manager's registered profile.
/// </summary>
public sealed class DeviceContractProbeTests
{
    private const string Body = "MediaInfo.GetPostedPlaybackInfo's request body";

    [Fact]
    public void ABodyWithoutTheDeviceProfileIsOneProblemForTheFeature()
    {
        var problem = Assert.Single(ContractProbe.DeviceProfileProblems(new[] { PlaybackInfoAction(typeof(BodyWithoutProfile)) }));

        Assert.Equal($"the 'DeviceProfile' property of {Body}", problem.Member);
        Assert.Equal(DeviceCapabilityProbe.Feature, problem.Feature);
    }

    [Fact]
    public void ADeviceProfileOfAnotherTypeIsAProblem()
    {
        var problem = Assert.Single(ContractProbe.DeviceProfileProblems(new[] { PlaybackInfoAction(typeof(BodyWithUntypedProfile)) }));

        Assert.Equal($"the 'DeviceProfile' property of {Body}", problem.Member);
        Assert.Equal(DeviceCapabilityProbe.Feature, problem.Feature);
    }

    [Fact]
    public void ABodyTypedLikeJellyfinsHasNoProblem()
    {
        Assert.Empty(ContractProbe.DeviceProfileProblems(new[] { PlaybackInfoAction(typeof(FullBody)) }));

        // Two routes of the same action with the same body are checked once.
        Assert.Empty(ContractProbe.DeviceProfileProblems(new[] { PlaybackInfoAction(typeof(FullBody)), PlaybackInfoAction(typeof(FullBody)) }));
    }

    [Fact]
    public void ABodyWithoutTheBitrateIsOneProblemForTheLimitChecks()
    {
        var problem = Assert.Single(ContractProbe.DeviceProfileProblems(new[] { PlaybackInfoAction(typeof(BodyWithoutBitrate)) }));

        Assert.Equal($"the 'MaxStreamingBitrate' property of {Body}", problem.Member);
        Assert.Equal(DeviceCapabilityProbe.LimitsFeature, problem.Feature);
    }

    [Fact]
    public void ABodyWithoutDirectStreamIsOneProblemForTheLimitChecks()
    {
        var problem = Assert.Single(ContractProbe.DeviceProfileProblems(new[] { PlaybackInfoAction(typeof(BodyWithoutDirectStream)) }));

        Assert.Equal($"the 'EnableDirectStream' property of {Body}", problem.Member);
        Assert.Equal(DeviceCapabilityProbe.LimitsFeature, problem.Feature);
    }

    [Fact]
    public void JellyfinsDeviceManagerHandsOutTheRegisteredProfile()
    {
        Assert.Empty(ContractProbe.DeviceManagerProblems(typeof(IDeviceManager)));
    }

    [Fact]
    public void ADeviceManagerWithoutGetCapabilitiesIsOneProblem()
    {
        var problem = Assert.Single(ContractProbe.DeviceManagerProblems(typeof(IDeviceManagerWithoutCapabilities)));

        Assert.Equal("IDeviceManager.GetCapabilities", problem.Member);
        Assert.Equal(ContractProbe.RegisteredProfileFeature, problem.Feature);

        // Capabilities without a device profile are as good as missing.
        Assert.Single(ContractProbe.DeviceManagerProblems(typeof(IDeviceManagerWithoutProfile)));
    }

    [Fact]
    public void NoPlaybackInfoActionIsNoDeviceProblem()
    {
        Assert.Empty(ContractProbe.DeviceProfileProblems(Array.Empty<ActionDescriptor>()));
        Assert.Empty(ContractProbe.DeviceProfileProblems(new ActionDescriptor[] { new ControllerActionDescriptor { ControllerName = "Items", ActionName = "GetItems" } }));
    }

    [Fact]
    public void TheStartupRunListsAMissingDeviceProfileOnceWithOneWarning()
    {
        var stats = new DecoratorStats();
        var logger = new StorageTestLogger<DeviceContractProbeTests>();
        using var services = new ServiceCollection()
            .AddSingleton<IActionDescriptorCollectionProvider>(new Actions(PlaybackInfoAction(typeof(BodyWithoutProfile))))
            .AddSingleton(new HostSettings { Resolved = true })
            .BuildServiceProvider();

        var expected = ContractProbe.Describe($"the 'DeviceProfile' property of {Body}", DeviceCapabilityProbe.Feature);
        Assert.Equal(new[] { expected }, ContractProbe.Run(services, stats, logger));
        Assert.Equal(new[] { expected }, ContractProbe.Run(services, stats, logger));
        Assert.Equal(new[] { expected }, stats.ContractProblems);
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Equal($"[Babelfin] Jellyfin no longer has the 'DeviceProfile' property of {Body}; {DeviceCapabilityProbe.Feature} is off until Babelfin is updated", warning.Message);
    }

    private static ControllerActionDescriptor PlaybackInfoAction(Type body) => new()
    {
        ControllerName = "MediaInfo",
        ActionName = "GetPostedPlaybackInfo",
        Parameters = new[] { "itemId", "userId", "audioStreamIndex", "subtitleStreamIndex", "mediaSourceId", "playbackInfoDto" }
            .Select(name => new ParameterDescriptor { Name = name, ParameterType = name == "playbackInfoDto" ? body : typeof(object) })
            .ToList(),
    };

    /// <summary>Shaped like Jellyfin's PlaybackInfoDto, as far as Babelfin reads it.</summary>
    public sealed class FullBody
    {
        public Guid? UserId { get; set; }

        public int? AudioStreamIndex { get; set; }

        public int? SubtitleStreamIndex { get; set; }

        public string? MediaSourceId { get; set; }

        public DeviceProfile? DeviceProfile { get; set; }

        public int? MaxStreamingBitrate { get; set; }

        public bool? EnableDirectPlay { get; set; }

        public bool? EnableDirectStream { get; set; }

        public bool? AllowVideoStreamCopy { get; set; }

        public bool? AllowAudioStreamCopy { get; set; }
    }

    /// <summary>A body without the device profile.</summary>
    public sealed class BodyWithoutProfile
    {
        public Guid? UserId { get; set; }

        public int? AudioStreamIndex { get; set; }

        public int? SubtitleStreamIndex { get; set; }

        public string? MediaSourceId { get; set; }

        public int? MaxStreamingBitrate { get; set; }

        public bool? EnableDirectPlay { get; set; }

        public bool? EnableDirectStream { get; set; }

        public bool? AllowVideoStreamCopy { get; set; }

        public bool? AllowAudioStreamCopy { get; set; }
    }

    /// <summary>A body whose device profile is not Jellyfin's type.</summary>
    public sealed class BodyWithUntypedProfile
    {
        public Guid? UserId { get; set; }

        public int? AudioStreamIndex { get; set; }

        public int? SubtitleStreamIndex { get; set; }

        public string? MediaSourceId { get; set; }

        public object? DeviceProfile { get; set; }

        public int? MaxStreamingBitrate { get; set; }

        public bool? EnableDirectPlay { get; set; }

        public bool? EnableDirectStream { get; set; }

        public bool? AllowVideoStreamCopy { get; set; }

        public bool? AllowAudioStreamCopy { get; set; }
    }

    /// <summary>A body without the maximum streaming bitrate.</summary>
    public sealed class BodyWithoutBitrate
    {
        public Guid? UserId { get; set; }

        public int? AudioStreamIndex { get; set; }

        public int? SubtitleStreamIndex { get; set; }

        public string? MediaSourceId { get; set; }

        public DeviceProfile? DeviceProfile { get; set; }

        public bool? EnableDirectPlay { get; set; }

        public bool? EnableDirectStream { get; set; }

        public bool? AllowVideoStreamCopy { get; set; }

        public bool? AllowAudioStreamCopy { get; set; }
    }

    /// <summary>A body without EnableDirectStream.</summary>
    public sealed class BodyWithoutDirectStream
    {
        public Guid? UserId { get; set; }

        public int? AudioStreamIndex { get; set; }

        public int? SubtitleStreamIndex { get; set; }

        public string? MediaSourceId { get; set; }

        public DeviceProfile? DeviceProfile { get; set; }

        public int? MaxStreamingBitrate { get; set; }

        public bool? EnableDirectPlay { get; set; }

        public bool? AllowVideoStreamCopy { get; set; }

        public bool? AllowAudioStreamCopy { get; set; }
    }

    /// <summary>A device manager that no longer hands out capabilities by device id.</summary>
    public interface IDeviceManagerWithoutCapabilities
    {
        void SaveCapabilities(string deviceId, ClientCapabilities capabilities);
    }

    /// <summary>A device manager whose capabilities carry no device profile.</summary>
    public interface IDeviceManagerWithoutProfile
    {
        CapabilitiesWithoutProfile GetCapabilities(string? deviceId);
    }

    /// <summary>Capabilities without a device profile.</summary>
    public sealed class CapabilitiesWithoutProfile
    {
        public IReadOnlyList<string> PlayableMediaTypes { get; set; } = Array.Empty<string>();
    }

    private sealed class Actions(params ActionDescriptor[] actions) : IActionDescriptorCollectionProvider
    {
        public ActionDescriptorCollection ActionDescriptors { get; } = new(actions, 1);
    }
}
