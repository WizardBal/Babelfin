using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Babelfin.Web;

/// <summary>
/// The server settings Jellyfin itself uses when it wires up /web (read once at startup, as Jellyfin does):
/// the base URL prefix and whether plain-HTTP requests get redirected to HTTPS.
/// Read by reflection from the application host so a future Jellyfin that renames these
/// makes Babelfin step aside instead of failing to load.
/// </summary>
public sealed class HostSettings
{
    private const string NetworkConfigurationMember = "the \"network\" configuration (IConfigurationManager.GetConfiguration)";

    /// <summary>Gets the base URL ("" or "/something", no trailing slash).</summary>
    public string BaseUrl { get; init; } = string.Empty;

    /// <summary>Gets a value indicating whether Jellyfin redirects plain HTTP to HTTPS.</summary>
    public bool RedirectsToHttps { get; init; }

    /// <summary>Gets a value indicating whether the settings could be read. If not, Babelfin leaves the web client alone.</summary>
    public bool Resolved { get; init; }

    /// <summary>
    /// Gets the Jellyfin members that were missing (or of another type) when the settings were read. A missing setting reads as
    /// empty or false, so the web client may be left alone silently; <see cref="ContractProbe"/> reports these at startup.
    /// </summary>
    public IReadOnlyList<string> MissingMembers { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Reads the settings from Jellyfin's application host.
    /// </summary>
    /// <param name="applicationHost">The IServerApplicationHost passed to the plugin.</param>
    /// <param name="logger">Optional logger.</param>
    /// <returns>The settings.</returns>
    public static HostSettings Read(object? applicationHost, ILogger? logger = null)
    {
        var missing = new List<string>();
        try
        {
            if (applicationHost is null)
            {
                throw new InvalidOperationException("no application host");
            }

            var hostType = applicationHost.GetType();
            var configManager = hostType.GetProperty("ConfigurationManager")?.GetValue(applicationHost)
                ?? throw Missing(missing, "IServerApplicationHost.ConfigurationManager", "ConfigurationManager not found");
            var getConfiguration = configManager.GetType().GetMethod("GetConfiguration", new[] { typeof(string) })
                ?? throw Missing(missing, "IConfigurationManager.GetConfiguration(string)", "GetConfiguration(string) not found");
            object? network;
            try
            {
                network = getConfiguration.Invoke(configManager, new object[] { "network" });
            }
            catch (TargetInvocationException)
            {
                // Jellyfin throws for a configuration key it doesn't know.
                missing.Add(NetworkConfigurationMember);
                throw;
            }

            if (network is null)
            {
                throw Missing(missing, NetworkConfigurationMember, "network configuration missing");
            }

            var networkType = network.GetType();
            var baseUrlProperty = networkType.GetProperty("BaseUrl");
            var requireHttpsProperty = networkType.GetProperty("RequireHttps");
            var listenWithHttpsProperty = hostType.GetProperty("ListenWithHttps");
            Note(missing, baseUrlProperty?.PropertyType == typeof(string), "NetworkConfiguration.BaseUrl");
            Note(missing, requireHttpsProperty?.PropertyType == typeof(bool), "NetworkConfiguration.RequireHttps");
            Note(missing, listenWithHttpsProperty?.PropertyType == typeof(bool), "IServerApplicationHost.ListenWithHttps");
            var baseUrl = baseUrlProperty?.GetValue(network) as string ?? string.Empty;
            var requireHttps = requireHttpsProperty?.GetValue(network) as bool? ?? false;
            var listenWithHttps = listenWithHttpsProperty?.GetValue(applicationHost) as bool? ?? false;
            foreach (var member in missing)
            {
                // Read as empty or false, which can leave the web client alone without any error.
                logger?.LogWarning("[Babelfin] Jellyfin no longer has {Member}; Babelfin may not be added to the web client", member);
            }

            return new HostSettings
            {
                BaseUrl = Normalize(baseUrl),
                RedirectsToHttps = requireHttps && listenWithHttps,
                Resolved = true,
                MissingMembers = missing.ToArray(),
            };
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "[Babelfin] Couldn't read the server's base URL settings; Babelfin will leave the web client unchanged");
            return new HostSettings { Resolved = false, MissingMembers = missing.ToArray() };
        }
    }

    /// <summary>
    /// Normalizes a base URL the same way Jellyfin's NetworkConfiguration does.
    /// </summary>
    /// <param name="value">Raw value.</param>
    /// <returns>"" or "/prefix".</returns>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        if (value[0] != '/')
        {
            value = "/" + value;
        }

        return value.TrimEnd('/');
    }

    private static InvalidOperationException Missing(List<string> missing, string member, string message)
    {
        missing.Add(member);
        return new InvalidOperationException(message);
    }

    private static void Note(List<string> missing, bool present, string member)
    {
        if (!present)
        {
            missing.Add(member);
        }
    }
}
