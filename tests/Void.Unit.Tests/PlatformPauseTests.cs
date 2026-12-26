using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Void.Proxy;
using Void.Proxy.Api;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Logging;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Settings;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests;

public class PlatformPauseTests
{
    [Fact]
    public async Task PlayersCanJoinAfterAPause()
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var accepted = new TaskCompletionSource<TcpClient>();
        var loggedErrors = 0;

        var logger = StandIn.Create<ILogger<Platform>>((_, arguments) =>
        {
            loggedErrors += arguments is [LogLevel.Error or LogLevel.Critical, ..] ? 1 : 0;
            return null;
        });

        var players = StandIn.Create<IPlayerService>((method, arguments) =>
        {
            // Something has to keep the connection, or a garbage collection closes it while the client still connects
            if (method.Name is nameof(IPlayerService.AcceptPlayerAsync) && arguments is [TcpClient client, ..])
                accepted.TrySetResult(client);

            return method.Name is "get_All" ? Array.Empty<IPlayer>() : null;
        });

        var platform = CreatePlatform(logger, players, stopping.Token);
        await platform.StartAsync(TestContext.Current.CancellationToken);
        platform.PauseAcceptingConnections();
        await platform.StartAcceptingConnectionsAsync(TestContext.Current.CancellationToken);

        // It already accepts connections, so this changes nothing
        await platform.StartAcceptingConnectionsAsync(TestContext.Current.CancellationToken);

        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, platform.Port, TestContext.Current.CancellationToken);
        using var player = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await stopping.CancelAsync();
        await platform.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, loggedErrors);
    }

    [Fact]
    public async Task PauseAndContinueAtTheSameTimeAgreeWithTheStatus()
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var platform = CreatePlatform(StandIn.Create<ILogger<Platform>>((_, _) => null), StandIn.Create<IPlayerService>((method, _) => method.Name is "get_All" ? Array.Empty<IPlayer>() : null), stopping.Token);
        await platform.StartAsync(TestContext.Current.CancellationToken);

        for (var i = 0; i < 1_000; i++)
        {
            await Task.WhenAll(
                Task.Run(platform.PauseAcceptingConnections, TestContext.Current.CancellationToken),
                Task.Run(async () => await platform.StartAcceptingConnectionsAsync(TestContext.Current.CancellationToken), TestContext.Current.CancellationToken));

            // The system chooses the port when the proxy starts to listen
            Assert.Equal(platform.Status is ProxyStatus.Alive, platform.Port is not 0);
        }

        await stopping.CancelAsync();
        await platform.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ContinueThatWaitsForThePortKeepsAPauseAndAStop()
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var otherProgram = new TcpListener(IPAddress.IPv6Any, 0) { Server = { DualMode = true } };
        otherProgram.Start();

        var port = ((IPEndPoint)otherProgram.LocalEndpoint).Port;
        var logger = StandIn.Create<ILogger<Platform>>((_, _) => null);
        var players = StandIn.Create<IPlayerService>((method, _) => method.Name is "get_All" ? Array.Empty<IPlayer>() : null);

        // Both wait for the port when these calls return
        var pausedPlatform = CreatePlatform(logger, players, stopping.Token, port);
        var pausedStart = pausedPlatform.StartAsync(TestContext.Current.CancellationToken);
        var stoppedPlatform = CreatePlatform(logger, players, stopping.Token, port);
        var stoppedStart = stoppedPlatform.StartAsync(TestContext.Current.CancellationToken);

        pausedPlatform.PauseAcceptingConnections();
        var continued = pausedPlatform.StartAcceptingConnectionsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(ProxyStatus.Paused, pausedPlatform.Status);

        pausedPlatform.PauseAcceptingConnections();
        await stoppedPlatform.StopAsync(TestContext.Current.CancellationToken);
        otherProgram.Stop();

        await pausedStart;
        await continued;
        await Assert.ThrowsAsync<InvalidOperationException>(() => stoppedStart);

        Assert.Equal(ProxyStatus.Paused, pausedPlatform.Status);
        Assert.Equal(ProxyStatus.Stopping, stoppedPlatform.Status);

        await stopping.CancelAsync();
        await pausedPlatform.StopAsync(TestContext.Current.CancellationToken);
    }

    private static Platform CreatePlatform(ILogger<Platform> logger, IPlayerService players, CancellationToken stopping, int port = 0)
    {
        return new Platform(
            logger,
            StandIn.Create<ILogLevelSwitch>((_, _) => null),
            StandIn.Create<IRunOptions>((_, _) => null),
            StandIn.Create<IConsoleService>((method, arguments) =>
            {
                // No option is set, but the value it returns can't be null for a number
                if (method.Name is nameof(IConsoleService.TryGetOptionValue) && method.GetGenericArguments()[0] is { IsValueType: true } type)
                    arguments[1] = Activator.CreateInstance(type);

                return null;
            }),
            StandIn.Create<IPluginService>((_, _) => null),
            StandIn.Create<IEventService>((_, _) => null),
            players,
            StandIn.Create<ISettings>((method, _) => method.Name switch
            {
                "get_Address" => IPAddress.Any,
                "get_Port" => port,
                _ => null
            }),
            StandIn.Create<IHostApplicationLifetime>((method, _) => method.Name is "get_ApplicationStopping" ? stopping : null));
    }
}
