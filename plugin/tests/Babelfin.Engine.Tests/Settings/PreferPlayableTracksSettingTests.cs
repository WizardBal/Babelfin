using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using System.Xml.Serialization;
using Babelfin.Engine.Tests.Regression;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Settings;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Babelfin.Engine.Tests.Settings;

/// <summary>
/// The server switch for preferring tracks the app can play without converting: on by default, also for settings files and exports written
/// before it existed, untouched by the upgrade, its own import section, and saved on its own through the edited-field path.
/// </summary>
[Collection(ProcessGlobalsCollection.Name)]
public sealed class PreferPlayableTracksSettingTests
{
    private const string Element = nameof(PluginConfiguration.PreferPlayableTracks);

    private static PluginConfiguration Current() => new() { ConfigVersion = PluginConfiguration.CurrentVersion };

    private static JsonElement Body(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string Xml(PluginConfiguration config)
    {
        using var writer = new StringWriter();
        new XmlSerializer(typeof(PluginConfiguration)).Serialize(writer, config);
        return writer.ToString();
    }

    private static PluginConfiguration FromXml(string xml)
    {
        using var reader = new StringReader(xml);
        return (PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(reader)!;
    }

    [Fact]
    public void ANewConfigurationHasTheSwitchOn()
    {
        Assert.True(new PluginConfiguration().PreferPlayableTracks);
        Assert.True(Current().PreferPlayableTracks);
    }

    [Fact]
    public void ASettingsFileWithoutTheElementLoadsWithTheSwitchOn()
    {
        var stored = Current();
        stored.PreferPlayableTracks = false;
        stored.CompatibilityMode = true;
        var document = XDocument.Parse(Xml(stored));
        var root = document.Root!;
        var element = root.Element(Element);
        Assert.NotNull(element);
        element.Remove();
        Assert.Null(root.Element(Element));

        var loaded = FromXml(document.ToString());

        Assert.True(loaded.PreferPlayableTracks);
        Assert.True(loaded.CompatibilityMode);
        Assert.Equal(PluginConfiguration.CurrentVersion, loaded.ConfigVersion);
    }

    [Fact]
    public void ASettingsFileWithTheSwitchOffLoadsWithItOff()
    {
        var stored = Current();
        stored.PreferPlayableTracks = false;
        var xml = Xml(stored);
        Assert.Contains("<" + Element + ">false</" + Element + ">", xml, StringComparison.Ordinal);

        Assert.False(FromXml(xml).PreferPlayableTracks);
    }

    [Fact]
    public void AnExportWithoutThePropertyReadsWithTheSwitchOn()
    {
        var stored = Current();
        stored.PreferPlayableTracks = false;
        stored.DryRun = true;
        var json = JsonNode.Parse(JsonSerializer.Serialize(stored, BabelfinJson.Options))!.AsObject();
        var name = json.Select(p => p.Key).Single(k => string.Equals(k, Element, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(JsonValueKind.False, json[name]!.GetValueKind());
        json.Remove(name);

        var loaded = JsonSerializer.Deserialize<PluginConfiguration>(json.ToJsonString(), BabelfinJson.Options)!;

        Assert.True(loaded.PreferPlayableTracks);
        Assert.True(loaded.DryRun);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheUpgradeLeavesTheSwitchAndTheVersionAlone(bool value)
    {
        // The switch needs no migration step: settings files written as version 9 stay version 9.
        Assert.Equal(9, PluginConfiguration.CurrentVersion);
        var config = new PluginConfiguration { ConfigVersion = 9, PreferPlayableTracks = value };

        Assert.False(config.Upgrade());

        Assert.Equal(value, config.PreferPlayableTracks);
        Assert.Equal(9, config.ConfigVersion);
    }

    [Fact]
    public void AnImportThatTurnsTheSwitchOffChangesOnlyItsOwnSection()
    {
        var incoming = Current();
        incoming.PreferPlayableTracks = false;

        Assert.Equal(new[] { "preferPlayableTracks" }, ImportPlanner.ChangedSections(Current(), incoming));
        Assert.Empty(ImportPlanner.ChangedSections(Current(), Current()));
    }

    [Fact]
    public void ASaveNamingOnlyTheSwitchStoresItAndLeavesEveryOtherField()
    {
        using var host = new LocalStorageTestHost();
        var stored = Current();
        stored.Enabled = false;
        stored.DryRun = true;
        stored.CompatibilityMode = true;
        stored.CorrectAfterStart = CorrectAfterStartMode.Off;
        stored.UnknownAppMode = AppModeKind.ReplaceUnlessManual;
        stored.ServedWindowMinutes = 45;
        stored.LanguageAliases.Add(new LanguageAlias { Raw = "chi", Code = "zh-Hant" });
        var plugin = host.CreatePlugin(stored);
        Assert.True(plugin.Configuration.PreferPlayableTracks);
        var before = ImportPlanner.CloneAdmin(plugin.Configuration);
        SettingsValidator.PrepareAdmin(before);

        var response = ApiSafetyHost.Admin(host.Store).PutSettingsRequest(Body("{\"PreferPlayableTracks\":false}"), "preferPlayableTracks");

        Assert.IsType<OkObjectResult>(response.Result);
        var saved = plugin.Configuration;
        Assert.False(saved.PreferPlayableTracks);
        Assert.Equal(new[] { "preferPlayableTracks" }, ImportPlanner.ChangedSections(before, saved));
        Assert.False(saved.Enabled);
        Assert.True(saved.DryRun);
        Assert.True(saved.CompatibilityMode);
        Assert.Equal(CorrectAfterStartMode.Off, saved.CorrectAfterStart);
        Assert.Equal("chi", Assert.Single(saved.LanguageAliases).Raw);
    }

    [Fact]
    public void TheShippedDefaultsHaveTheSwitchOn()
    {
        var response = ApiSafetyHost.Admin(new ApiSafetyStore()).GetShippedDefaults();

        var shipped = Assert.IsType<PluginConfiguration>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.True(shipped.PreferPlayableTracks);
    }
}
