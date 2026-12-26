using System;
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

    private static Platform CreatePlatform(ILogger<Platform> logger, IPlayerService players, CancellationToken stopping)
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
            StandIn.Create<ISettings>((method, _) => method.Name is "get_Address" ? IPAddress.Any : null),
            StandIn.Create<IHostApplicationLifetime>((method, _) => method.Name is "get_ApplicationStopping" ? stopping : null));
    }
}
