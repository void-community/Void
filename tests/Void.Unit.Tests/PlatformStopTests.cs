using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Void.Proxy;
using Void.Proxy.Api;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Events.Proxy;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Logging;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Settings;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests;

public class PlatformStopTests
{
    [Theory]
    [InlineData(typeof(ProxyStoppingEvent), typeof(InvalidOperationException))]
    [InlineData(typeof(ProxyStoppingEvent), typeof(TaskCanceledException))]
    [InlineData(typeof(PlayerKickEvent), typeof(InvalidOperationException))]
    [InlineData(typeof(PlayerKickEvent), typeof(TaskCanceledException))]
    [InlineData(typeof(PlayerKickEvent), typeof(StreamClosedException))]
    [InlineData(typeof(ProxyStoppedEvent), typeof(InvalidOperationException))]
    [InlineData(typeof(ProxyStoppedEvent), typeof(TaskCanceledException))]
    public async Task ListenerThatFailsDoesNotEndTheStop(Type failingEvent, Type exceptionType)
    {
        var raised = new List<Type>();
        var loggedErrors = 0;
        var unloaded = false;

        var logger = StandIn.Create<ILogger<Platform>>((_, arguments) =>
        {
            loggedErrors += arguments is [LogLevel.Error, ..] ? 1 : 0;
            return null;
        });

        var events = StandIn.Create<IEventService>((method, _) => method.IsGenericMethod ? Raise(method.GetGenericArguments()[0]) : null);
        var player = StandIn.Create<IPlayer>((_, _) => null);

        var players = StandIn.Create<IPlayerService>((method, arguments) => method.Name switch
        {
            "get_All" => new[] { player, player },
            nameof(IPlayerService.ForEachAsync) when arguments is [Func<IPlayer, CancellationToken, ValueTask> action, CancellationToken cancellationToken] => InvokeTwiceAsync(action, cancellationToken),
            nameof(IPlayerService.KickPlayerAsync) => Raise(typeof(PlayerKickEvent)),
            _ => null
        });

        var plugins = StandIn.Create<IPluginService>((method, _) =>
        {
            unloaded |= method.Name is nameof(IPluginService.UnloadPluginsAsync);
            return null;
        });

        var platform = new Platform(
            logger,
            StandIn.Create<ILogLevelSwitch>((_, _) => null),
            StandIn.Create<IRunOptions>((_, _) => null),
            StandIn.Create<IConsoleService>((_, _) => null),
            plugins,
            events,
            players,
            StandIn.Create<ISettings>((_, _) => null),
            StandIn.Create<IHostApplicationLifetime>((_, _) => null));

        await platform.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal([typeof(ProxyStoppingEvent), typeof(PlayerKickEvent), typeof(PlayerKickEvent), typeof(ProxyStoppedEvent)], raised);
        Assert.Equal(raised.Count(eventType => eventType == failingEvent), loggedErrors);
        Assert.True(unloaded);

        return;

        async ValueTask InvokeTwiceAsync(Func<IPlayer, CancellationToken, ValueTask> action, CancellationToken cancellationToken)
        {
            await action(player, cancellationToken);
            await action(player, cancellationToken);
        }

        ValueTask Raise(Type eventType)
        {
            raised.Add(eventType);
            return eventType == failingEvent && Activator.CreateInstance(exceptionType) is Exception exception ? ValueTask.FromException(exception) : ValueTask.CompletedTask;
        }
    }
}
