using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api;
using Void.Proxy.Api.Configurations;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Plugins.Watchdog;
using Void.Proxy.Plugins.Watchdog.Services;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Plugins;

public class WatchdogWebServiceTests
{
    [Theory]
    [InlineData("/stop", true, "Stop False")]
    [InlineData("/stop", false, "Stop False")]
    [InlineData("/slow-stop", true, "Stop True")]
    [InlineData("/slow-stop", false, "Stop True")]
    public async Task PausesAndStopsTheProxy(string path, bool canPause, string stop)
    {
        // The proxy can't be paused before it listens, and while it stops. One that is already paused is paused again, because it may be about
        // to accept connections.
        var calls = new List<string>();
        var proxy = StandIn.Create<IProxy>((method, arguments) =>
        {
            switch (method.Name)
            {
                case "get_Status":
                    return ProxyStatus.Paused;
                case nameof(IProxy.PauseAcceptingConnections):
                    calls.Add("Pause");
                    return canPause ? null : throw new InvalidOperationException("Listener is not created yet.");
                case nameof(IProxy.Stop):
                    calls.Add($"Stop {arguments[0]}");
                    return null;
                default:
                    return null;
            }
        });

        var plugin = new WatchdogPlugin(StandIn.Create<IDependencyService>((_, _) => null), StandIn.Create<IConfigurationService>((_, _) => null));
        var settings = new Settings(Enabled: true, "127.0.0.1", GetFreePort());
        var service = new WebService(NullLogger.Instance, proxy, settings, plugin);

        await service.OnPluginLoading(new PluginLoadingEvent(plugin), TestContext.Current.CancellationToken);

        try
        {
            using var client = new HttpClient();
            using var response = await client.GetAsync($"http://127.0.0.1:{settings.Port}{path}", TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(["Pause", stop], calls);
        }
        finally
        {
            await service.OnPluginUnloading(new PluginUnloadingEvent(plugin), TestContext.Current.CancellationToken);
        }
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, port: 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
