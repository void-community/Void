using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api.Events.Authentication;
using Void.Proxy.Api.Events.Channels;
using Void.Proxy.Api.Events.Links;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Servers;
using Void.Proxy.Links;
using Void.Proxy.Players;
using Void.Proxy.Plugins.Common.Network.Channels.Services;
using Void.Proxy.Plugins.Common.Network.Streams.Network;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Links;

public class LinkServiceTests
{
    [Fact]
    public async Task OnlyTheFirstServerIsAPlayersFirstLink()
    {
        // The player joins its first server on the second try, moves to another one on the second try, and goes back there when a third
        // one doesn't let it in.
        var test = new Proxy(closingAuthentications: 1);
        await test.Links.ConnectAsync(test.Player, test.Server, TestContext.Current.CancellationToken);

        var secondServer = StandIn.Create<IServer>((_, _) => null);
        test.ClosingAuthentications = 1;
        await test.Links.ConnectAsync(test.Player, secondServer, TestContext.Current.CancellationToken);

        test.ClosingAuthentications = 2;
        await test.Links.ConnectAsync(test.Player, StandIn.Create<IServer>((_, _) => null), TestContext.Current.CancellationToken);

        Assert.Equal([(test.Server, true), (secondServer, false), (secondServer, false)], test.StartedLinks);
    }

    [Fact]
    public async Task FirstServerThatLetsAConnectingPlayerInIsItsFirstLink()
    {
        var test = new Proxy(closingAuthentications: 0, isConnecting: true);
        await test.Links.ConnectAnywhereAsync(test.Player, TestContext.Current.CancellationToken);

        Assert.Equal([(test.Server, true)], test.StartedLinks);
    }

    [Fact]
    public async Task ServerAPlayerJoinsAfterItsFirstChoiceRefusedIsItsFirstLink()
    {
        // The first server closes the connection on both tries, and the second one lets the player in.
        var test = new Proxy(closingAuthentications: 2, isConnecting: true);
        await test.Links.ConnectAnywhereAsync(test.Player, TestContext.Current.CancellationToken);

        Assert.Equal([(test.LastServer, true)], test.StartedLinks);
    }

    [Fact]
    public async Task ServerAPluginSelectsForAConnectingPlayerIsItsFirstLink()
    {
        var test = new Proxy(closingAuthentications: 0, isConnecting: true);
        test.SearchServer = () => ValueTask.FromResult<IServer?>(test.LastServer);

        await test.Links.ConnectAnywhereAsync(test.Player, TestContext.Current.CancellationToken);

        Assert.Equal([(test.LastServer, true)], test.StartedLinks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServerAfterOneAPluginConnectedThePlayerToIsNotItsFirstLink(bool isServerSelected)
    {
        var pluginServer = StandIn.Create<IServer>((_, _) => null);
        var test = new Proxy(closingAuthentications: 0, isConnecting: true);

        test.SearchServer = async () =>
        {
            await test.Links.ConnectAsync(test.Player, pluginServer, TestContext.Current.CancellationToken);
            return isServerSelected ? test.Server : null;
        };

        await test.Links.ConnectAnywhereAsync(test.Player, TestContext.Current.CancellationToken);

        Assert.Equal([(pluginServer, true), (test.Server, false)], test.StartedLinks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServerAfterOneThatStoppedIsNotAPlayersFirstLink(bool isLastServerLeft)
    {
        var test = new Proxy(closingAuthentications: 0);
        await test.Links.ConnectAsync(test.Player, test.Server, TestContext.Current.CancellationToken);

        Assert.True(test.Links.TryGetLink(test.Player, out var link));
        await test.Links.OnLinkStopped(new LinkStoppedEvent(link, test.Player, LinkStopReason.Requested), TestContext.Current.CancellationToken);
        await test.Links.ConnectAnywhereAsync(test.Player, isLastServerLeft ? [test.Server] : [], TestContext.Current.CancellationToken);

        Assert.Equal([(test.Server, true), (isLastServerLeft ? test.LastServer : test.Server, false)], test.StartedLinks);
    }

    [Fact]
    public async Task PlayerGoesBackAlthoughTheLinkItMovedFromStopped()
    {
        var test = new Proxy(closingAuthentications: 0);
        await test.Links.ConnectAsync(test.Player, test.Server, TestContext.Current.CancellationToken);

        // The next server closes the connection on both tries. The link that stops can cancel the token of the command that started the move.
        test.ClosingAuthentications = 2;
        using var command = new CancellationTokenSource();
        test.ServerConnecting = command.CancelAsync;
        await test.Links.ConnectAsync(test.Player, test.LastServer, command.Token);

        Assert.Equal([(test.Server, true), (test.Server, false)], test.StartedLinks);
    }

    [Fact]
    public async Task PlayerGetsTheNextServerAlthoughTheLinkItMovedFromStopped()
    {
        var test = new Proxy(closingAuthentications: 2);

        using var command = new CancellationTokenSource();
        test.ServerConnecting = command.CancelAsync;
        await test.Links.ConnectAnywhereAsync(test.Player, command.Token);

        Assert.Equal([(test.LastServer, false)], test.StartedLinks);
    }

    [Fact]
    public async Task StoppingProxyTriesNoFurtherServer()
    {
        var test = new Proxy(closingAuthentications: 2);
        test.ServerConnecting = test.Stopping.CancelAsync;

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await test.Links.ConnectAnywhereAsync(test.Player, TestContext.Current.CancellationToken));
        Assert.Equal(1, test.ServerConnections);
    }

    [Fact]
    public async Task StoppingProxyTriesTheSameServerOnlyOnce()
    {
        var test = new Proxy(closingAuthentications: 2);
        test.ServerConnecting = test.Stopping.CancelAsync;

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await test.Links.ConnectAsync(test.Player, test.Server, TestContext.Current.CancellationToken));
        Assert.Equal(1, test.ServerConnections);
    }

    [Fact]
    public async Task MoveThatIsCanceledBeforeItStartsLeavesThePlayerOnItsServer()
    {
        var test = new Proxy(closingAuthentications: 0);
        await test.Links.ConnectAsync(test.Player, test.Server, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await test.Links.ConnectAsync(test.Player, test.LastServer, new CancellationToken(canceled: true)));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await test.Links.ConnectAnywhereAsync(test.Player, new CancellationToken(canceled: true)));

        Assert.True(test.Links.HasLink(test.Player));
        Assert.Equal([(test.Server, true)], test.StartedLinks);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task PlayerThatIsJoiningAServerIsNotMoved(bool isAskedForServer, bool isAskedForServerAgain)
    {
        ConnectionResult? other = null, again = null;
        var test = new Proxy(closingAuthentications: 0, isConnecting: !isAskedForServer);

        // For example because the player typed the command twice
        test.ServerConnecting = async () =>
        {
            test.ServerConnecting = null;
            other = await MoveAsync(test.OtherPlayer, isAskedForServer);

            // The other player's next move fails
            test.ClosingAuthentications = 4;
            await MoveAsync(test.OtherPlayer, isAskedForServer);
            again = await MoveAsync(new PlayerProxy(test.Player), isAskedForServerAgain);
        };

        Assert.Equal(ConnectionResult.Connected, await MoveAsync(test.Player, isAskedForServer));
        Assert.Equal((ConnectionResult.Connected, ConnectionResult.StillJoining), (other, again));
        Assert.Equal(6, test.ServerConnections); // One of the player, the others of the other player
        Assert.Equal(ConnectionResult.Connected, await MoveAsync(test.Player, isAskedForServerAgain));

        ValueTask<ConnectionResult> MoveAsync(IPlayer player, bool isAskedForServer) => isAskedForServer
            ? test.Links.ConnectAsync(player, test.Server, TestContext.Current.CancellationToken)
            : test.Links.ConnectAnywhereAsync(player, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PlayerWhoseNewServerClosesAtOnceIsMovedOn()
    {
        var test = new Proxy(closingAuthentications: 0);
        var serverReached = new TaskCompletionSource();
        Task<ConnectionResult>? next = null;

        test.LinkStarting = async () =>
        {
            test.LinkStarting = null;
            test.ServerConnecting = () => serverReached.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            Assert.True(test.Links.TryGetLink(test.Player, out var link));
            await link.StopAsync(TestContext.Current.CancellationToken);
            next = test.Links.ConnectAnywhereAsync(test.Player, [link.Server], TestContext.Current.CancellationToken).AsTask();
        };

        await test.Links.ConnectAsync(test.Player, test.Server, TestContext.Current.CancellationToken);

        // The first move has ended, but the next one is still running
        Assert.Equal(ConnectionResult.StillJoining, await test.Links.ConnectAsync(test.Player, test.Server, TestContext.Current.CancellationToken));

        serverReached.SetResult();
        Assert.NotNull(next);
        Assert.Equal(ConnectionResult.Connected, await next);
    }

    [Fact]
    public async Task PlayerCanMoveAfterAMoveThrewAnException()
    {
        var test = new Proxy(closingAuthentications: 1) { HasPlayerLeft = true };
        await Assert.ThrowsAsync<StreamClosedException>(async () => await test.Links.ConnectAsync(test.Player, test.Server, TestContext.Current.CancellationToken));

        test.HasPlayerLeft = false;
        Assert.Equal(ConnectionResult.Connected, await test.Links.ConnectAsync(test.Player, test.Server, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ServerThatClosesTheConnectionOfAJoiningPlayerIsJoinedOnceMore()
    {
        // A server can drop a player that joins it by a race of its own, which another try usually passes.
        var test = new Proxy(closingAuthentications: 1);

        var result = await test.Links.ConnectAsync(test.Player, test.Server, TestContext.Current.CancellationToken);

        Assert.Equal(ConnectionResult.Connected, result);
        Assert.Equal(2, test.ServerConnections);
    }

    [Fact]
    public async Task ServerThatClosesTheConnectionAgainIsLeft()
    {
        var test = new Proxy(closingAuthentications: 2);

        var result = await test.Links.ConnectAsync(test.Player, test.Server, TestContext.Current.CancellationToken);

        Assert.Equal(ConnectionResult.NotConnected, result);
        Assert.Equal(2, test.ServerConnections);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlayerThatLeavesDuringAMoveThatFailsIsKicked(bool isAnyServerFine)
    {
        var test = new Proxy(closingAuthentications: 0);
        await test.Links.ConnectAsync(test.Player, test.Server, TestContext.Current.CancellationToken);

        test.ServerConnecting = () =>
        {
            test.HasPlayerLeft = true;
            throw new SocketException();
        };

        var result = isAnyServerFine
            ? await test.Links.ConnectAnywhereAsync(test.Player, TestContext.Current.CancellationToken)
            : await test.Links.ConnectAsync(test.Player, test.LastServer, TestContext.Current.CancellationToken);

        Assert.Equal(ConnectionResult.NotConnected, result);
        Assert.Equal(2, test.ServerConnections);
        Assert.Equal(1, test.Kicks);
    }

    [Fact]
    public async Task ProtocolThatLoadsWhileAPlayerConnectsLeavesThePlayerItsHandshake()
    {
        using var listener = new TcpListener(IPAddress.Loopback, port: 0);
        listener.Start();

        using var game = new TcpClient();
        await game.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, TestContext.Current.CancellationToken);
        using var client = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken);

        byte[] handshake = [1, 2, 3];
        await game.GetStream().WriteAsync(handshake, TestContext.Current.CancellationToken);
        game.Client.Shutdown(SocketShutdown.Send);

        IPlayer? upgradedPlayer = null, announcedPlayer = null;
        INetworkChannel? channel = null;
        IServiceProvider? services = null;
        PlayerProxy? player = null;
        LinkService? links = null;

        var context = StandIn.Create<IPlayerContext>((method, arguments) => method.Name switch
        {
            "get_Channel" => channel,
            "set_Channel" => channel = (INetworkChannel?)arguments[0],
            "get_Services" => services,
            _ => null
        });

        IPlayer CreatePlayer() => StandIn.Create<IPlayer>((method, _) => method.Name switch
        {
            "get_Context" => context,
            "get_Client" => client,
            _ => null
        });

        var events = StandIn.Create<IEventService>((_, arguments) =>
        {
            switch (arguments[0])
            {
                // The protocol that knows the handshake upgrades the player.
                case DetectChannelBuilderEvent:
                    upgradedPlayer = CreatePlayer();
                    player?.Replace(upgradedPlayer);
                    break;

                case ChannelCreatedEvent created:
                    announcedPlayer = created.Player;
                    break;
            }

            return null;
        });

        // Each protocol plugin registers the service, so which one a player gets changes as they load and unload.
        services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] switch
        {
            Type type when type == typeof(IChannelBuilderService) => new SimpleMinecraftChannelBuilderService(NullLogger<SimpleMinecraftChannelBuilderService>.Instance, events),
            Type type when type == typeof(IEventService) => events,
            Type type when type == typeof(ILinkService) => links,
            Type type when type == typeof(IPlayerService) => StandIn.Create<IPlayerService>((_, _) => null),
            _ => null
        });

        var servers = StandIn.Create<IServerService>((method, _) => method.Name is "get_All" ? Array.Empty<IServer>() : null);
        links = new LinkService(NullLogger<LinkService>.Instance, servers, events, StandIn.Create<IHostApplicationLifetime>((_, _) => null));

        player = new PlayerProxy(CreatePlayer());
        await links.ConnectAnywhereAsync(player, TestContext.Current.CancellationToken);

        Assert.NotNull(channel);
        Assert.NotNull(upgradedPlayer);
        Assert.Same(upgradedPlayer, announcedPlayer);

        var received = new byte[handshake.Length];
        await channel.Get<SimpleNetworkStream>().ReadExactlyAsync(received, TestContext.Current.CancellationToken);
        Assert.Equal(handshake, received);
    }

    [Fact]
    public async Task PlayerThatMovesToAnotherServerKeepsItsChannel()
    {
        var test = new Proxy(closingAuthentications: 0);

        var result = await test.Links.ConnectAnywhereAsync(test.Player, TestContext.Current.CancellationToken);

        Assert.Equal(ConnectionResult.Connected, result);
        Assert.Equal(0, test.PlayerChannelsBuilt);
    }

    /// <summary>
    /// A link service with stand-ins around it, and a player joining a server that closes the connection while some of its authentications run.
    /// </summary>
    private sealed class Proxy
    {
        public Proxy(int closingAuthentications, bool isConnecting = false)
        {
            ClosingAuthentications = closingAuthentications;

            ILink CreateLink(CreateLinkEvent @event)
            {
                ILink? link = null;

                return link = StandIn.Create<ILink>((method, _) => method.Name switch
                {
                    "get_Player" => @event.Player,
                    "get_Server" => @event.Server,
                    "get_ServerChannel" => @event.ServerChannel,
                    nameof(ILink.StartAsync) when LinkStarting is not null => new ValueTask(LinkStarting()),
                    nameof(ILink.StopAsync) when link is not null => Links.OnLinkStopped(new LinkStoppedEvent(link, @event.Player, LinkStopReason.Requested), TestContext.Current.CancellationToken),
                    _ => null
                });
            }

            ValueTask OnLinkStarted(LinkStartedEvent @event)
            {
                StartedLinks = [.. StartedLinks, (@event.Link.Server, @event.IsFirstLink)];
                return ValueTask.CompletedTask;
            }

            var playerChannel = StandIn.Create<INetworkChannel>((method, _) => method.Name is "get_IsAlive" ? !HasPlayerLeft : null);
            var contextChannel = isConnecting ? null : playerChannel;

            var channelBuilder = StandIn.Create<IChannelBuilderService>((method, _) =>
            {
                if (method.Name is nameof(IChannelBuilderService.BuildPlayerChannelAsync))
                {
                    PlayerChannelsBuilt++;
                    return ValueTask.FromResult(playerChannel);
                }

                return method.Name is nameof(IChannelBuilderService.BuildServerChannelAsync) ? ConnectAsync() : null;
            });

            async ValueTask<INetworkChannel> ConnectAsync()
            {
                ServerConnections++;

                if (ServerConnecting is not null)
                    await ServerConnecting();

                return StandIn.Create<INetworkChannel>((_, _) => null);
            }

            var events = StandIn.Create<IEventService>((_, arguments) => arguments[0] switch
            {
                CreateLinkEvent createLink => ValueTask.FromResult<ILink?>(CreateLink(createLink)),
                LinkStartedEvent linkStarted => OnLinkStarted(linkStarted),
                PlayerSearchServerEvent => SearchServer(),
                AuthenticationStartingEvent => ValueTask.FromResult(AuthenticationSide.Server),
                AuthenticationStartedEvent => ClosingAuthentications-- > 0
                    ? ValueTask.FromException<AuthenticationResult?>(new StreamClosedException())
                    : ValueTask.FromResult<AuthenticationResult?>(AuthenticationResult.Authenticated),
                _ => null
            });

            var players = StandIn.Create<IPlayerService>((method, _) =>
            {
                if (method.Name is nameof(IPlayerService.KickPlayerAsync))
                    Kicks++;

                return null;
            });

            var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] switch
            {
                Type type when type == typeof(IChannelBuilderService) => channelBuilder,
                Type type when type == typeof(IEventService) => events,
                Type type when type == typeof(IPlayerService) => players,
                Type type when type == typeof(ILinkService) => Links,
                _ => null
            });

            var context = StandIn.Create<IPlayerContext>((method, methodArguments) =>
            {
                if (method.Name is "set_Channel")
                    contextChannel = (INetworkChannel?)methodArguments[0];

                return method.Name switch
                {
                    "get_Channel" => contextChannel,
                    "get_Services" => services,
                    _ => null
                };
            });

            Player = CreatePlayer("Steve");
            OtherPlayer = CreatePlayer("Alex");

            IPlayer CreatePlayer(string name) => StandIn.Create<IPlayer>((method, _) => method.Name switch
            {
                "get_Context" => context,
                "get_Name" => name,
                _ => null
            });

            Links = new LinkService(NullLogger<LinkService>.Instance, StandIn.Create<IServerService>((method, _) => method.Name is "get_All" ? new[] { Server, LastServer } : null), events, StandIn.Create<IHostApplicationLifetime>((method, _) => method.Name is "get_ApplicationStopping" ? Stopping.Token : null));
        }

        public LinkService Links { get; }

        public Func<ValueTask<IServer?>> SearchServer { get; set; } = () => ValueTask.FromResult<IServer?>(null);

        public CancellationTokenSource Stopping { get; } = new();

        public Func<Task>? ServerConnecting { get; set; }

        public Func<Task>? LinkStarting { get; set; }

        public int ClosingAuthentications { get; set; }

        public (IServer Server, bool IsFirst)[] StartedLinks { get; private set; } = [];

        public IPlayer Player { get; }

        public IPlayer OtherPlayer { get; }

        public IServer Server { get; } = StandIn.Create<IServer>((method, _) => method.Name is "get_Name" ? "args-server-1" : null);

        public IServer LastServer { get; } = StandIn.Create<IServer>((_, _) => null);

        public bool HasPlayerLeft { get; set; }

        public int Kicks { get; private set; }

        public int ServerConnections { get; private set; }

        public int PlayerChannelsBuilt { get; private set; }
    }
}
