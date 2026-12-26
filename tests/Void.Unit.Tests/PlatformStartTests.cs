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
using Void.Proxy.Api.Events.Proxy;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Logging;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Settings;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests;

public class PlatformStartTests
{
    private readonly TaskCompletionSource<TcpClient> _accepted = new();
    private int _loggedErrors;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListenerThatFailsDoesNotKeepPlayersOut(bool isTimeout)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Exception failure = isTimeout ? new OperationCanceledException() : new InvalidOperationException();
        var platform = CreatePlatform(stopping.Token, _ => ValueTask.FromException(failure));

        await platform.StartAsync(TestContext.Current.CancellationToken);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, platform.Port, TestContext.Current.CancellationToken);
        using var accepted = await _accepted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await stopping.CancelAsync();
        await platform.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, _loggedErrors);
    }

    [Fact]
    public async Task ListenerThatStillWaitsWhenTheProxyStopsDidNotFail()
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var waiting = new TaskCompletionSource();

        var platform = CreatePlatform(stopping.Token, async cancellationToken =>
        {
            waiting.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        });

        await platform.StartAsync(TestContext.Current.CancellationToken);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await stopping.CancelAsync();
        await platform.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, _loggedErrors);
    }

    private Platform CreatePlatform(CancellationToken stopping, Func<CancellationToken, ValueTask> onProxyStarted)
    {
        return new Platform(
            StandIn.Create<ILogger<Platform>>((_, arguments) =>
            {
                _loggedErrors += arguments is [LogLevel.Error, ..] ? 1 : 0;
                return null;
            }),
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
            StandIn.Create<IEventService>((method, arguments) => method.IsGenericMethod && method.GetGenericArguments()[0] == typeof(ProxyStartedEvent) && arguments is [CancellationToken cancellationToken] ? onProxyStarted(cancellationToken) : null),
            StandIn.Create<IPlayerService>((method, arguments) =>
            {
                // Something has to keep the connection, or a garbage collection closes it while the client still connects
                if (method.Name is nameof(IPlayerService.AcceptPlayerAsync) && arguments is [TcpClient client, ..])
                    _accepted.TrySetResult(client);

                return method.Name is "get_All" ? Array.Empty<IPlayer>() : null;
            }),
            StandIn.Create<ISettings>((method, _) => method.Name is "get_Address" ? IPAddress.Loopback : null),
            StandIn.Create<IHostApplicationLifetime>((method, _) => method.Name is "get_ApplicationStopping" ? stopping : null));
    }
}
