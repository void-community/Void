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
    public async Task PlayersWhoseLinksStopWithTheProxyAreNotListed()
    {
        const int count = 2_000;

        var events = StandIn.Create<IEventService>((method, arguments) => arguments[0] is PlayerConnectingEvent @event ? Activator.CreateInstance(method.ReturnType, CreatePlayer(@event.Client)) : null);
        var links = StandIn.Create<ILinkService>((method, _) => method.Name is nameof(ILinkService.ConnectAnywhereAsync) ? ValueTask.FromResult(ConnectionResult.Connected) : null);
        var players = new PlayerService(NullLogger<PlayerService>.Instance, StandIn.Create<IDependencyService>((_, _) => null), links, events, StandIn.Create<ISettings>((_, _) => null));

        using var client = new TcpClient();

        for (var i = 0; i < count; i++)
            await players.AcceptPlayerAsync(client, TestContext.Current.CancellationToken);

        Assert.Equal(count, players.All.Count());

        // The proxy stops, which cancels the token, and all links stop at once
        var link = StandIn.Create<ILink>((_, _) => null);
        var stops = players.All.ToArray().Select(player => Task.Run(() => players.OnLinkStopped(new LinkStoppedEvent(link, player, LinkStopReason.PlayerDisconnected), new CancellationToken(canceled: true)).AsTask()));
        await Task.WhenAll(stops);

        Assert.Empty(players.All);
    }

    private static IPlayer CreatePlayer(TcpClient client)
    {
        var context = StandIn.Create<IPlayerContext>((_, _) => null);
        return StandIn.Create<IPlayer>((method, _) => method.Name switch
        {
            "get_Client" => client,
            "get_Context" => context,
            _ => null
        });
    }
}
