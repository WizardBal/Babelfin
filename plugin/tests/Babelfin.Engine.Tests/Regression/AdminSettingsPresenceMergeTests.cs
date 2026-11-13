using System;
using System.Collections.Generic;
using System.Text.Json;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Settings;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>PUT Admin/Settings without a field list changes only the top-level properties the body names, as docs/API.md promises.</summary>
[Collection("Preservation safety globals")]
public sealed class AdminSettingsPresenceMergeTests
{
    private static readonly Guid Library = new("b0000000-0000-0000-0000-000000000001");
    private static readonly Guid Title = new("b0000000-0000-0000-0000-000000000002");

    private static JsonElement Body(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static PluginConfiguration Customized()
    {
        var config = new PluginConfiguration
        {
            ConfigVersion = PluginConfiguration.CurrentVersion,
            Enabled = false,
            DryRun = true,
            CompatibilityMode = true,
            UnknownAppMode = AppModeKind.ReplaceUnlessManual,
            ServedWindowMinutes = 45,
            Everyday = new SettingsLayer { Reads = new[] { "fr" } },
            Libraries = new List<LibraryDefault> { new() { LibraryId = Library.ToString("N"), Name = "Anime", OriginalAudio = OriginalAudioChoice.Yes } },
            LanguageAliases = new List<LanguageAlias> { new() { Raw = "chi", Code = "zh-Hant" } },
            NewUserTemplate = new PersonSettings { Everyday = new SettingsLayer { Understood = new[] { "de" } } },
        };
        config.Keywords.CommentaryWords.Add("custom commentary");
        config.AppModes.Add(new AppMode { Client = "MyCustomClient", Mode = AppModeKind.ReplaceUnlessManual });
        config.Retired.Titles.Add(new TitleDefault { ItemId = Title.ToString("N"), Scope = OverrideScope.Title, Settings = new SettingsLayer { Reads = new[] { "fr" } } });
        return config;
    }

    private static void AssertUntouchedExceptScalars(PluginConfiguration config)
    {
        Assert.Equal(AppModeKind.ReplaceUnlessManual, config.UnknownAppMode);
        Assert.Equal(45, config.ServedWindowMinutes);
        Assert.Equal(new[] { "fr" }, config.Everyday.Reads);
        Assert.Equal(OriginalAudioChoice.Yes, Assert.Single(config.Libraries).OriginalAudio);
        Assert.Contains("custom commentary", config.Keywords.CommentaryWords);
        Assert.Contains(config.AppModes, a => a.Client == "MyCustomClient" && a.Mode == AppModeKind.ReplaceUnlessManual);
        Assert.Equal(new[] { "de" }, config.NewUserTemplate!.Everyday.Understood);
        Assert.Single(config.Retired.Titles);
    }

    [Theory]
    [InlineData("{\"CompatibilityMode\":false}")]
    [InlineData("{\"compatibilityMode\":false}")]
    public void ABodyNamingOnlyCompatibilityModeLeavesEverythingElseAsStored(string json)
    {
        using var host = new LocalStorageTestHost();
        var plugin = host.CreatePlugin(Customized());

        var response = ApiSafetyHost.Admin(host.Store).PutSettingsRequest(Body(json));

        Assert.IsType<OkObjectResult>(response.Result);
        var saved = plugin.Configuration;
        Assert.False(saved.CompatibilityMode);
        Assert.False(saved.Enabled);
        Assert.True(saved.DryRun);
        Assert.Equal("chi", Assert.Single(saved.LanguageAliases).Raw);
        AssertUntouchedExceptScalars(saved);
    }

    [Fact]
    public void AFullerBodyReplacesEveryPropertyItNames_AndOnlyThose()
    {
        using var host = new LocalStorageTestHost();
        var plugin = host.CreatePlugin(Customized());
        var body = Body("{\"Enabled\":true,\"DryRun\":false,\"CompatibilityMode\":true,\"LanguageAliases\":[{\"Raw\":\"jpn\",\"Code\":\"ja\"}],\"Keywords\":{\"CommentaryWords\":[\"director\"]}}");

        var response = ApiSafetyHost.Admin(host.Store).PutSettingsRequest(body);

        Assert.IsType<OkObjectResult>(response.Result);
        var saved = plugin.Configuration;
        Assert.True(saved.Enabled);
        Assert.False(saved.DryRun);
        Assert.True(saved.CompatibilityMode);
        Assert.Equal("jpn", Assert.Single(saved.LanguageAliases).Raw);

        // A named object is replaced as a whole: the body's keyword lists, the shipped ones for lists it leaves out.
        Assert.Equal(new[] { "director" }, saved.Keywords.CommentaryWords);
        Assert.Equal(PluginConfiguration.Distinct(new KeywordSettings().FullWords), PluginConfiguration.Distinct(saved.Keywords.FullWords));
        Assert.Equal(AppModeKind.ReplaceUnlessManual, saved.UnknownAppMode);
        Assert.Equal(45, saved.ServedWindowMinutes);
        Assert.Single(saved.Libraries);
        Assert.Equal(new[] { "de" }, saved.NewUserTemplate!.Everyday.Understood);
        Assert.Single(saved.Retired.Titles);
    }

    [Fact]
    public void ANamedNullListIsCleared_AndAnInvalidMergedResultIsRefusedWithoutChangingAnything()
    {
        using var host = new LocalStorageTestHost();
        var plugin = host.CreatePlugin(Customized());
        var admin = ApiSafetyHost.Admin(host.Store);

        Assert.IsType<OkObjectResult>(admin.PutSettingsRequest(Body("{\"LanguageAliases\":null}")).Result);
        Assert.Empty(plugin.Configuration.LanguageAliases);
        AssertUntouchedExceptScalars(plugin.Configuration);

        Assert.IsType<BadRequestObjectResult>(admin.PutSettingsRequest(Body("{\"ServedWindowMinutes\":0}")).Result);
        Assert.Equal(45, plugin.Configuration.ServedWindowMinutes);
        Assert.True(plugin.Configuration.DryRun);
    }

    [Fact]
    public void FieldIntentStillChangesOnlyTheNamedFields()
    {
        using var host = new LocalStorageTestHost();
        var plugin = host.CreatePlugin(Customized());

        var response = ApiSafetyHost.Admin(host.Store).PutSettingsRequest(Body("{\"DryRun\":false,\"Enabled\":true,\"LanguageAliases\":[]}"), "dryRun");

        Assert.IsType<OkObjectResult>(response.Result);
        var saved = plugin.Configuration;
        Assert.False(saved.DryRun);
        Assert.False(saved.Enabled);
        Assert.True(saved.CompatibilityMode);
        Assert.Equal("chi", Assert.Single(saved.LanguageAliases).Raw);
        AssertUntouchedExceptScalars(saved);
    }

    [Fact]
    public void TheDecodedOverloadWithoutFieldsStillReplacesTheWholeConfiguration()
    {
        using var host = new LocalStorageTestHost();
        var plugin = host.CreatePlugin(Customized());

        Assert.IsType<OkObjectResult>(ApiSafetyHost.Admin(host.Store).PutSettings(new PluginConfiguration { DryRun = true }).Result);

        Assert.True(plugin.Configuration.DryRun);
        Assert.Empty(plugin.Configuration.LanguageAliases);
        Assert.Empty(plugin.Configuration.Libraries);
    }
}
