using System;
using System.Threading;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Web;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// Turning compatibility mode off through Babelfin's API starts the undo exactly once: from the plugin's ConfigurationChanged handler, which the
/// startup filter installs and which also covers Jellyfin's generic plugin-configuration endpoint. The admin controller no longer starts its own.
/// </summary>
[Collection("Preservation safety globals")]
public sealed class CompatibilityUndoOnceTests
{
    private static async Task<int> UndoRunsAfter(Action switchOff)
    {
        using var host = new LocalStorageTestHost();
        host.CreatePlugin(new PluginConfiguration { ConfigVersion = PluginConfiguration.CurrentVersion, CompatibilityMode = true });
        var undone = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = CallProxy.Create<ICompatibilityWriter>((method, _) =>
        {
            if (method.Name == nameof(ICompatibilityWriter.UndoAllAsync))
            {
                Interlocked.Increment(ref undone);
                started.TrySetResult();
            }

            return Task.CompletedTask;
        }).Proxy;
        using var services = new ServiceCollection().AddSingleton(writer).BuildServiceProvider();
        BabelfinStartupFilter.WatchCompatibilityMode(services);

        switchOff();

        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // A second trigger would start right after the first; give it ample time to show up.
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        return Volatile.Read(ref undone);
    }

    [Fact]
    public async Task AnAdminSettingsSaveThatTurnsItOffUndoesOnce()
    {
        var runs = await UndoRunsAfter(() =>
        {
            var response = ApiSafetyHost.Admin(new ApiSafetyStore()).PutSettings(new PluginConfiguration { CompatibilityMode = false }, "compatibilityMode");
            Assert.IsType<OkObjectResult>(response.Result);
        });

        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task AFullAdminSettingsSaveThatTurnsItOffUndoesOnce()
    {
        var runs = await UndoRunsAfter(() =>
        {
            var body = System.Text.Json.JsonDocument.Parse("{\"CompatibilityMode\":false}").RootElement.Clone();
            Assert.IsType<OkObjectResult>(ApiSafetyHost.Admin(new ApiSafetyStore()).PutSettingsRequest(body).Result);
        });

        Assert.Equal(1, runs);
    }
}
