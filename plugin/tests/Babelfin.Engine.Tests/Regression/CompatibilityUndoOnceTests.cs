using System;
using System.Threading;
using System.Threading.Tasks;
using Babelfin.Engine.Tests.Settings;
using Jellyfin.Plugin.Babelfin.Api;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Settings;
using Jellyfin.Plugin.Babelfin.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Babelfin.Engine.Tests.Regression;

/// <summary>
/// Turning compatibility mode off through Babelfin's API starts the undo exactly once: from the plugin's ConfigurationChanged handler, which the
/// startup filter installs and which also covers Jellyfin's generic plugin-configuration endpoint. The admin controller no longer starts its own.
/// The controller is built from the same service provider that holds the counted writer and is the request's RequestServices, so an undo the
/// controller started (through its constructor or the request's services) would be counted too.
/// </summary>
[Collection("Babelfin process globals")]
public sealed class CompatibilityUndoOnceTests
{
    private static async Task<int> UndoRunsAfter(Action<IServiceProvider> switchOff)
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
        using var services = new ServiceCollection()
            .AddSingleton(writer)
            .AddSingleton(ApiSafetyHost.Library())
            .AddSingleton(ApiSafetyHost.Users())
            .AddSingleton<IPersonStore>(new ApiSafetyStore())
            .AddSingleton<ILibraryFacts>(new FakeLibraryFacts())
            .AddSingleton(CallProxy.Create<IProfileResolver>().Proxy)
            .BuildServiceProvider();
        BabelfinStartupFilter.WatchCompatibilityMode(services);

        switchOff(services);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        WaitUntilQuiet(() => Volatile.Read(ref undone) > 1);
        return Volatile.Read(ref undone);
    }

    /// <summary>
    /// Every undo the switch-off started was queued on the thread pool before it returned. Waits until the pool has run its queue, gives a
    /// second undo a short bounded chance to show up, then checks a second time that the pool is idle, so a late second undo is still counted.
    /// </summary>
    private static void WaitUntilQuiet(Func<bool> secondUndo)
    {
        SpinWait.SpinUntil(() => secondUndo() || ThreadPool.PendingWorkItemCount == 0, TimeSpan.FromSeconds(5));
        SpinWait.SpinUntil(secondUndo, TimeSpan.FromMilliseconds(100));
        SpinWait.SpinUntil(() => secondUndo() || ThreadPool.PendingWorkItemCount == 0, TimeSpan.FromSeconds(5));
    }

    /// <summary>The admin controller as ASP.NET Core activates it for a request: from the services, with them as RequestServices.</summary>
    private static AdminController Admin(IServiceProvider services)
    {
        var controller = ActivatorUtilities.CreateInstance<AdminController>(services);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = services } };
        return controller;
    }

    [Fact]
    public async Task AnAdminSettingsSaveThatTurnsItOffUndoesOnce()
    {
        var runs = await UndoRunsAfter(services =>
        {
            var response = Admin(services).PutSettings(new PluginConfiguration { CompatibilityMode = false }, "compatibilityMode");
            Assert.IsType<OkObjectResult>(response.Result);
        });

        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task AFullAdminSettingsSaveThatTurnsItOffUndoesOnce()
    {
        var runs = await UndoRunsAfter(services =>
        {
            var body = System.Text.Json.JsonDocument.Parse("{\"CompatibilityMode\":false}").RootElement.Clone();
            Assert.IsType<OkObjectResult>(Admin(services).PutSettingsRequest(body).Result);
        });

        Assert.Equal(1, runs);
    }
}
