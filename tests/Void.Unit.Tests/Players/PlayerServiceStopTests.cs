using System;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api.Events.Links;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Settings;
using Void.Proxy.Players;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Players;

public class PlayerServiceStopTests
{
    [Fact]
    public async Task PlayerWhoseLinkStopsWithTheProxyIsNotListed()
    {
        var isAnnounced = false;

        var events = StandIn.Create<IEventService>((method, arguments) =>
        {
            isAnnounced |= arguments is [PlayerDisconnectedEvent, ..];

            return arguments[0] is PlayerConnectingEvent @event ? Activator.CreateInstance(method.ReturnType, CreatePlayer(@event.Client)) : null;
        });

        var links = StandIn.Create<ILinkService>((method, _) => method.Name is nameof(ILinkService.ConnectAnywhereAsync) ? ValueTask.FromResult(ConnectionResult.Connected) : null);
        var players = new PlayerService(NullLogger<PlayerService>.Instance, StandIn.Create<IDependencyService>((_, _) => null), links, events, StandIn.Create<ISettings>((_, _) => null));

        using var client = new TcpClient();
        await players.AcceptPlayerAsync(client, TestContext.Current.CancellationToken);
        await players.AcceptPlayerAsync(client, TestContext.Current.CancellationToken);

        var player = players.All.First();
        var otherPlayer = players.All.Last();

        // The list is locked while the other player is upgraded, which takes until the end of the upgrade is allowed
        using var upgradeStarted = new ManualResetEventSlim();
        using var upgradeCanEnd = new ManualResetEventSlim();

        var upgradedPlayer = CreatePlayer(client, () =>
        {
            upgradeStarted.Set();
            upgradeCanEnd.Wait();
        });

        var upgrade = Task.Run(async () => await players.UpgradeAsync(otherPlayer, upgradedPlayer, CancellationToken.None), TestContext.Current.CancellationToken);
        upgradeStarted.Wait(TestContext.Current.CancellationToken);

        // The proxy stops, which cancels the token, and the link stops
        var stop = players.OnLinkStopped(new LinkStoppedEvent(StandIn.Create<ILink>((_, _) => null), player, LinkStopReason.PlayerDisconnected), new CancellationToken(canceled: true)).AsTask();
        upgradeCanEnd.Set();
        await Task.WhenAll(upgrade, stop);

        Assert.DoesNotContain(player, players.All);
        Assert.Single(players.All);
        Assert.True(isAnnounced);
    }

    private static IPlayer CreatePlayer(TcpClient client, Action? onClientRead = null)
    {
        var context = StandIn.Create<IPlayerContext>((_, _) => null);
        return StandIn.Create<IPlayer>((method, _) =>
        {
            if (method.Name is "get_Client")
                onClientRead?.Invoke();

            return method.Name switch
            {
                "get_Client" => client,
                "get_Context" => context,
                _ => null
            };
        });
    }
}
