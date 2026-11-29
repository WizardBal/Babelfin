using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Decisions;
using Jellyfin.Plugin.Babelfin.Library;
using Jellyfin.Plugin.Babelfin.Storage;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Web;

/// <summary>
/// One startup check of the Jellyfin members Babelfin finds by name or reads by reflection. A rename in a later Jellyfin would
/// otherwise switch the feature that relies on it off without a word. Each missing member is logged once as a Warning that names
/// it and the feature that is off, and listed in <see cref="DecoratorStats.ContractProblems"/> (shown in the admin status).
/// </summary>
internal static class ContractProbe
{
    /// <summary>What is off when the PlaybackInfo action or one of its names is missing.</summary>
    internal const string PlaybackInfoFeature = "Babelfin's handling of PlaybackInfo requests (keeping, replacing or remembering the tracks an app asks for)";

    /// <summary>What is off when a server setting member is missing.</summary>
    internal const string WebClientFeature = "adding Babelfin to Jellyfin's web client at the server's base URL";

    /// <summary>What is reduced when Jellyfin's scan flag is missing.</summary>
    internal const string ScanFeature = "library scan detection through Jellyfin's own flag (the missing-titles report watches only the '" + MissingItemReporter.ScanTaskKey + "' task)";

    /// <summary>What is off when Jellyfin's device manager no longer hands out the profile an app registered.</summary>
    internal const string RegisteredProfileFeature = "preferring tracks the app can play without converting, for apps that only register their profile";

    /// <summary>
    /// Runs every check once, logs each new problem as one Warning and adds it to <paramref name="stats"/>. Never throws.
    /// </summary>
    /// <param name="services">The root service provider.</param>
    /// <param name="stats">Babelfin's counters (receives the problems).</param>
    /// <param name="logger">Logger.</param>
    /// <returns>Every problem found by this run, including ones already listed.</returns>
    internal static IReadOnlyList<string> Run(IServiceProvider services, DecoratorStats stats, ILogger logger)
    {
        var found = new List<(string Member, string Feature)>();
        Check("Jellyfin's PlaybackInfo action", logger, found, () =>
            services.GetService(typeof(IActionDescriptorCollectionProvider)) is IActionDescriptorCollectionProvider actions
                ? PlaybackInfoProblems(actions.ActionDescriptors.Items)
                : Array.Empty<(string, string)>());
        Check("the server's base URL settings", logger, found, () => HostSettingsProblems(services.GetService(typeof(HostSettings)) as HostSettings));
        Check("Jellyfin's library scan flag", logger, found, () => ScanSignalProblems(typeof(ILibraryManager)));
        Check("the PlaybackInfo device profile", logger, found, () =>
            services.GetService(typeof(IActionDescriptorCollectionProvider)) is IActionDescriptorCollectionProvider actions
                ? DeviceProfileProblems(actions.ActionDescriptors.Items)
                : Array.Empty<(string, string)>());
        // Reflection on the interface only: a host without a device manager (the test hosts) still checks the member.
        Check("Jellyfin's device manager", logger, found, () => DeviceManagerProblems(typeof(IDeviceManager)));

        var problems = new List<string>(found.Count);
        foreach (var (member, feature) in found)
        {
            var problem = Describe(member, feature);
            problems.Add(problem);
            try
            {
                if (stats.AddContractProblem(problem))
                {
                    logger.LogWarning("[Babelfin] Jellyfin no longer has {Member}; {Feature} is off until Babelfin is updated", member, feature);
                }
            }
            catch (Exception)
            {
                // Logging must not make the probe throw.
            }
        }

        return problems;
    }

    /// <summary>The text listed in <see cref="DecoratorStats.ContractProblems"/> for one missing member.</summary>
    /// <param name="member">The Jellyfin member.</param>
    /// <param name="feature">The Babelfin feature that is off.</param>
    /// <returns>The text.</returns>
    internal static string Describe(string member, string feature) => $"{member} is missing: {feature} is off";

    /// <summary>
    /// The names <see cref="PlaybackInfoFilter"/> relies on: the controller and action, each argument it reads or writes, and each
    /// property of the request body it reads or writes. Each missing name once.
    /// </summary>
    /// <param name="actions">The server's action descriptors.</param>
    /// <returns>The missing members with the feature that is off.</returns>
    internal static IReadOnlyList<(string Member, string Feature)> PlaybackInfoProblems(IEnumerable<ActionDescriptor> actions)
    {
        var action = $"{PlaybackInfoFilter.MediaInfoControllerName}.{PlaybackInfoFilter.PostedPlaybackInfoActionName}";
        var matches = actions.OfType<ControllerActionDescriptor>()
            .Where(a => string.Equals(a.ControllerName, PlaybackInfoFilter.MediaInfoControllerName, StringComparison.Ordinal)
                && string.Equals(a.ActionName, PlaybackInfoFilter.PostedPlaybackInfoActionName, StringComparison.Ordinal))
            .ToList();
        if (matches.Count == 0)
        {
            return new[] { ($"the {action} action", PlaybackInfoFeature) };
        }

        var problems = new List<(string Member, string Feature)>();
        foreach (var name in PlaybackInfoFilter.ActionArgumentNames)
        {
            // Action arguments are keyed by parameter name, exactly as the filter reads them.
            if (!matches.All(a => a.Parameters.Any(p => string.Equals(p.Name, name, StringComparison.Ordinal))))
            {
                problems.Add(($"the '{name}' argument of {action}", PlaybackInfoFeature));
            }
        }

        var bodyTypes = matches
            .SelectMany(a => a.Parameters)
            .Where(p => string.Equals(p.Name, PlaybackInfoFilter.PlaybackInfoDtoArgument, StringComparison.Ordinal) && p.ParameterType is not null)
            .Select(p => p.ParameterType)
            .Distinct()
            .ToList();
        foreach (var property in PlaybackInfoFilter.DtoPropertyNames)
        {
            if (bodyTypes.Any(type => !HasProperty(type, property)))
            {
                problems.Add(($"the '{property}' property of {action}'s request body", PlaybackInfoFeature));
            }
        }

        return problems;
    }

    /// <summary>
    /// The request body properties <see cref="PlaybackInfoFilter"/> reads for the app's device profile and the request's limits. Nothing
    /// when the action or its body is missing (<see cref="PlaybackInfoProblems"/> reports those).
    /// </summary>
    /// <param name="actions">The server's action descriptors.</param>
    /// <returns>The missing members with the feature that is off or reduced.</returns>
    internal static IReadOnlyList<(string Member, string Feature)> DeviceProfileProblems(IEnumerable<ActionDescriptor> actions)
    {
        var action = $"{PlaybackInfoFilter.MediaInfoControllerName}.{PlaybackInfoFilter.PostedPlaybackInfoActionName}";
        var bodyTypes = actions.OfType<ControllerActionDescriptor>()
            .Where(a => string.Equals(a.ControllerName, PlaybackInfoFilter.MediaInfoControllerName, StringComparison.Ordinal)
                && string.Equals(a.ActionName, PlaybackInfoFilter.PostedPlaybackInfoActionName, StringComparison.Ordinal))
            .SelectMany(a => a.Parameters)
            .Where(p => string.Equals(p.Name, PlaybackInfoFilter.PlaybackInfoDtoArgument, StringComparison.Ordinal) && p.ParameterType is not null)
            .Select(p => p.ParameterType)
            .Distinct()
            .ToList();
        var problems = new List<(string Member, string Feature)>();
        if (bodyTypes.Count == 0)
        {
            return problems;
        }

        foreach (var property in PlaybackInfoFilter.DeviceDtoPropertyNames)
        {
            // The filter reads the profile as Jellyfin's own type: a property of another type is as good as missing. Without the
            // limits only their checks are lost.
            var profile = string.Equals(property, PlaybackInfoFilter.DtoDeviceProfileProperty, StringComparison.Ordinal);
            if (bodyTypes.Any(type => profile ? !HasProperty(type, property, typeof(DeviceProfile)) : !HasProperty(type, property)))
            {
                problems.Add(($"the '{property}' property of {action}'s request body", profile ? DeviceCapabilityProbe.Feature : DeviceCapabilityProbe.LimitsFeature));
            }
        }

        return problems;
    }

    /// <summary>Whether the device manager interface still hands out the profile an app registered with Jellyfin.</summary>
    /// <param name="deviceManager">The running server's device manager interface.</param>
    /// <returns>The missing member with the feature that is off, or nothing.</returns>
    internal static IReadOnlyList<(string Member, string Feature)> DeviceManagerProblems(Type deviceManager)
    {
        var capabilities = deviceManager.GetMethod(nameof(IDeviceManager.GetCapabilities), new[] { typeof(string) });
        return capabilities is not null && HasProperty(capabilities.ReturnType, nameof(ClientCapabilities.DeviceProfile), typeof(DeviceProfile))
            ? Array.Empty<(string, string)>()
            : new[] { ($"{nameof(IDeviceManager)}.{nameof(IDeviceManager.GetCapabilities)}", RegisteredProfileFeature) };
    }

    /// <summary>The host members <see cref="HostSettings.Read"/> found missing.</summary>
    /// <param name="host">The settings read at registration, or null when none are registered.</param>
    /// <returns>The missing members with the feature that is off.</returns>
    internal static IReadOnlyList<(string Member, string Feature)> HostSettingsProblems(HostSettings? host)
        => host is null
            ? Array.Empty<(string, string)>()
            : host.MissingMembers.Distinct(StringComparer.Ordinal).Select(member => (member, WebClientFeature)).ToArray();

    /// <summary>Whether the library manager interface still has the typed scan flag <see cref="MissingItemReporter"/> reads first.</summary>
    /// <param name="libraryManager">The running server's library manager interface.</param>
    /// <returns>The missing member with the feature that is reduced, or nothing.</returns>
    internal static IReadOnlyList<(string Member, string Feature)> ScanSignalProblems(Type libraryManager)
    {
        var flag = libraryManager.GetProperty(nameof(ILibraryManager.IsScanRunning), BindingFlags.Public | BindingFlags.Instance);
        return flag is not null && flag.PropertyType == typeof(bool) && flag.GetMethod is not null
            ? Array.Empty<(string, string)>()
            : new[] { ($"{libraryManager.Name}.{nameof(ILibraryManager.IsScanRunning)}", ScanFeature) };
    }

    private static bool HasProperty(Type type, string name)
    {
        try
        {
            return type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance) is not null;
        }
        catch (AmbiguousMatchException)
        {
            // Found more than once: it exists.
            return true;
        }
    }

    private static bool HasProperty(Type type, string name, Type expected)
    {
        try
        {
            return type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance) is { } property && expected.IsAssignableFrom(property.PropertyType);
        }
        catch (AmbiguousMatchException)
        {
            // Found more than once: it exists, as for HasProperty above.
            return true;
        }
    }

    private static void Check(string what, ILogger logger, List<(string Member, string Feature)> found, Func<IReadOnlyList<(string Member, string Feature)>> check)
    {
        try
        {
            found.AddRange(check());
        }
        catch (Exception ex)
        {
            try
            {
                logger.LogWarning(ex, "[Babelfin] Couldn't check {What} at startup", what);
            }
            catch (Exception)
            {
                // Logging must not make the probe throw.
            }
        }
    }
}
