using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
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

        var platform = CreatePlatform(logger, CreatePlayers(accepted), stopping.Token);
        await platform.StartAsync(TestContext.Current.CancellationToken);
        platform.PauseAcceptingConnections();
        await platform.StartAcceptingConnectionsAsync(TestContext.Current.CancellationToken);

        // It already accepts connections, so this changes nothing
        await platform.StartAcceptingConnectionsAsync(TestContext.Current.CancellationToken);

        await JoinAsync(platform, accepted);

        await stopping.CancelAsync();
        await platform.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, loggedErrors);
    }

    [Fact]
    public async Task PlayersCanJoinAfterAFailedConnection()
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var accepted = new TaskCompletionSource<TcpClient>();
        var failed = new TaskCompletionSource();

        var logger = StandIn.Create<ILogger<Platform>>((_, arguments) =>
        {
            if (arguments is [LogLevel.Error, ..])
                failed.TrySetResult();

            return null;
        });

        var platform = CreatePlatform(logger, CreatePlayers(accepted), stopping.Token);
        await platform.StartAsync(TestContext.Current.CancellationToken);

        // Accepting now fails, although nothing paused the proxy
        var listener = typeof(Platform).GetField("_listener", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(platform) as TcpListener;
        Assert.NotNull(listener);
        listener.Stop();

        await failed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await platform.StartAcceptingConnectionsAsync(TestContext.Current.CancellationToken);
        await JoinAsync(platform, accepted);

        await stopping.CancelAsync();
        await platform.StopAsync(TestContext.Current.CancellationToken);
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
                Task.Run(async () => await platform.StartAcceptingConnectionsAsync(TestContext.Current.CancellationToken), TestContext.Current.CancellationToken),
                Task.Run(() => Enumerable.Range(0, 100).Max(_ => platform.Port), TestContext.Current.CancellationToken));

            // The system chooses the port when the proxy starts to listen
            Assert.Equal(platform.Status is ProxyStatus.Alive, platform.Port is not 0);
        }

        await stopping.CancelAsync();
        await platform.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact(Timeout = 30_000)]
    public async Task ContinueDuringAPauseCounts()
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pausing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var logger = StandIn.Create<ILogger<Platform>>((_, arguments) =>
        {
            // The proxy logs this in the middle of its pause, so it is still pausing when the other call arrives
            if (arguments is [_, _, { } message, ..] && message.ToString() is "Proxy is Paused")
            {
                pausing.SetResult();
                Thread.Sleep(100);
            }

            return null;
        });

        var platform = CreatePlatform(logger, StandIn.Create<IPlayerService>((method, _) => method.Name is "get_All" ? Array.Empty<IPlayer>() : null), stopping.Token);
        await platform.StartAsync(TestContext.Current.CancellationToken);

        var continued = Task.Run(async () =>
        {
            await pausing.Task;
            await platform.StartAcceptingConnectionsAsync(TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        platform.PauseAcceptingConnections();
        await continued;

        Assert.Equal(ProxyStatus.Alive, platform.Status);

        await stopping.CancelAsync();
        await platform.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact(Timeout = 30_000)]
    public async Task StopDuringAContinueCounts()
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var continuing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = false;

        var logger = StandIn.Create<ILogger<Platform>>((_, arguments) =>
        {
            // The proxy logs this before it sets the status, so it is still continuing when the stop arrives
            if (paused && arguments is [_, _, { } message, ..] && message.ToString() is "Proxy is Alive")
            {
                continuing.SetResult();
                Thread.Sleep(100);
            }

            return null;
        });

        var platform = CreatePlatform(logger, StandIn.Create<IPlayerService>((method, _) => method.Name is "get_All" ? Array.Empty<IPlayer>() : null), stopping.Token);
        await platform.StartAsync(TestContext.Current.CancellationToken);
        platform.PauseAcceptingConnections();
        paused = true;

        await stopping.CancelAsync();
        var continued = Task.Run(async () => await platform.StartAcceptingConnectionsAsync(TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        await continuing.Task;
        await platform.StopAsync(TestContext.Current.CancellationToken);
        await continued;

        Assert.Equal(ProxyStatus.Stopping, platform.Status);
    }

    [Fact(Timeout = 30_000)]
    public async Task ProxyCanStopWhileItWaitsForThePort()
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var otherProgram = new TcpListener(IPAddress.IPv6Any, 0) { Server = { DualMode = true } };
        otherProgram.Start();

        var platform = CreatePlatform(StandIn.Create<ILogger<Platform>>((_, _) => null), StandIn.Create<IPlayerService>((method, _) => method.Name is "get_All" ? Array.Empty<IPlayer>() : null), stopping.Token, ((IPEndPoint)otherProgram.LocalEndpoint).Port);

        // The host cancels this token too when the proxy stops
        var started = platform.StartAsync(stopping.Token);
        Assert.False(started.IsCompleted);

        await stopping.CancelAsync();
        await started;
        await platform.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(ProxyStatus.Stopping, platform.Status);
    }

    [Fact]
    public async Task ProxyThatIsStoppedBeforeItListensDoesNotStart()
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var messages = new List<string?>();

        var logger = StandIn.Create<ILogger<Platform>>((_, arguments) =>
        {
            if (arguments is [_, _, { } message, ..])
                messages.Add(message.ToString());

            return null;
        });

        var platform = CreatePlatform(logger, StandIn.Create<IPlayerService>((method, _) => method.Name is "get_All" ? Array.Empty<IPlayer>() : null), stopping.Token);

        await stopping.CancelAsync();
        await platform.StartAsync(stopping.Token);
        await platform.StopAsync(TestContext.Current.CancellationToken);

        Assert.Contains("Proxy was stopped before it started", messages);
    }

    [Fact(Timeout = 30_000)]
    public async Task StartThatIsCanceledOnceTheProxyListensSucceeds()
    {
        using var starting = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var logger = StandIn.Create<ILogger<Platform>>((_, arguments) =>
        {
            if (arguments is [_, _, { } message, ..] && message.ToString()?.StartsWith("Connection listener started") is true)
                starting.Cancel();

            return null;
        });

        var platform = CreatePlatform(logger, StandIn.Create<IPlayerService>((method, _) => method.Name is "get_All" ? Array.Empty<IPlayer>() : null), stopping.Token);

        await platform.StartAsync(starting.Token);
        Assert.True(starting.IsCancellationRequested);

        await stopping.CancelAsync();
        await platform.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact(Timeout = 30_000)]
    public async Task StartThatIsCanceledWithoutAStopFails()
    {
        using var starting = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var otherProgram = new TcpListener(IPAddress.IPv6Any, 0) { Server = { DualMode = true } };
        otherProgram.Start();

        var platform = CreatePlatform(StandIn.Create<ILogger<Platform>>((_, _) => null), StandIn.Create<IPlayerService>((_, _) => null), TestContext.Current.CancellationToken, ((IPEndPoint)otherProgram.LocalEndpoint).Port);
        var started = platform.StartAsync(starting.Token);
        await starting.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => started);
    }

    [Fact(Timeout = 30_000)]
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
        Assert.Equal(ProxyStatus.Paused, stoppedPlatform.Status);

        pausedPlatform.PauseAcceptingConnections();
        var continued = pausedPlatform.StartAcceptingConnectionsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(ProxyStatus.Paused, pausedPlatform.Status);

        pausedPlatform.PauseAcceptingConnections();
        await stoppedPlatform.StopAsync(TestContext.Current.CancellationToken);
        otherProgram.Stop();

        await pausedStart;
        await continued;
        await Assert.ThrowsAsync<InvalidOperationException>(() => stoppedStart);
        Assert.Throws<InvalidOperationException>(stoppedPlatform.PauseAcceptingConnections);

        Assert.Equal(ProxyStatus.Paused, pausedPlatform.Status);
        Assert.Equal(ProxyStatus.Stopping, stoppedPlatform.Status);

        await stopping.CancelAsync();
        await pausedPlatform.StopAsync(TestContext.Current.CancellationToken);
    }

    private static async Task JoinAsync(Platform platform, TaskCompletionSource<TcpClient> accepted)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, platform.Port, TestContext.Current.CancellationToken);
        using var player = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    private static IPlayerService CreatePlayers(TaskCompletionSource<TcpClient> accepted)
    {
        return StandIn.Create<IPlayerService>((method, arguments) =>
        {
            // Something has to keep the connection, or a garbage collection closes it while the client still connects
            if (method.Name is nameof(IPlayerService.AcceptPlayerAsync) && arguments is [TcpClient client, ..])
                accepted.TrySetResult(client);

            return method.Name is "get_All" ? Array.Empty<IPlayer>() : null;
        });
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
