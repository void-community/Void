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
    public async Task OnlyALinkThatStartsKeepsItsServerConnection(bool isListenerFailing)
    {
        var test = new Proxy(closingAuthentications: 0) { IsLinkStartedListenerFailing = isListenerFailing };

        var result = await test.Links.ConnectAsync(test.Player, test.Server, TestContext.Current.CancellationToken);

        Assert.Equal(isListenerFailing ? ConnectionResult.NotConnected : ConnectionResult.Connected, result);
        Assert.Equal(!isListenerFailing, test.Links.HasLink(test.Player));
        Assert.Equal(!isListenerFailing, test.Links.TryGetWeakLink(test.Player, out _));
        Assert.Equal(isListenerFailing, test.IsServerConnectionClosed);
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
            Type type when type == typeof(IPlayerService) => StandIn.Create<IPlayerService>((_, _) => null),
            _ => null
        });

        var servers = StandIn.Create<IServerService>((method, _) => method.Name is "get_All" ? Array.Empty<IServer>() : null);
        var links = new LinkService(NullLogger<LinkService>.Instance, servers, events, StandIn.Create<IHostApplicationLifetime>((_, _) => null));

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
        private int _authentications;

        public Proxy(int closingAuthentications)
        {
            var playerChannel = StandIn.Create<INetworkChannel>((method, _) => method.Name is "get_IsAlive" ? true : null);

            var channelBuilder = StandIn.Create<IChannelBuilderService>((method, _) =>
            {
                if (method.Name is nameof(IChannelBuilderService.BuildPlayerChannelAsync))
                    PlayerChannelsBuilt++;
                else if (method.Name is nameof(IChannelBuilderService.BuildServerChannelAsync))
                    ServerConnections++;
                else
                    return null;

                return ValueTask.FromResult(StandIn.Create<INetworkChannel>((channelMethod, _) =>
                {
                    IsServerConnectionClosed |= channelMethod.Name is nameof(INetworkChannel.Close);
                    return null;
                }));
            });

            var events = StandIn.Create<IEventService>((_, arguments) => arguments[0] switch
            {
                CreateLinkEvent => ValueTask.FromResult<ILink?>(StandIn.Create<ILink>((linkMethod, _) => linkMethod.Name is "get_Player" ? Player : null)),
                LinkStartedEvent when IsLinkStartedListenerFailing => throw new InvalidOperationException(),
                AuthenticationStartingEvent => ValueTask.FromResult(AuthenticationSide.Server),
                AuthenticationStartedEvent => ++_authentications <= closingAuthentications
                    ? ValueTask.FromException<AuthenticationResult?>(new StreamClosedException())
                    : ValueTask.FromResult<AuthenticationResult?>(AuthenticationResult.Authenticated),
                _ => null
            });

            var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] switch
            {
                Type type when type == typeof(IChannelBuilderService) => channelBuilder,
                Type type when type == typeof(IEventService) => events,
                Type type when type == typeof(IPlayerService) => StandIn.Create<IPlayerService>((_, _) => null),
                Type type when type == typeof(ILinkService) => Links,
                _ => null
            });

            var context = StandIn.Create<IPlayerContext>((method, _) => method.Name switch
            {
                "get_Channel" => playerChannel,
                "get_Services" => services,
                _ => null
            });

            Player = StandIn.Create<IPlayer>((method, _) => method.Name switch
            {
                "get_Context" => context,
                "get_Name" => "Steve",
                _ => null
            });

            Links = new LinkService(NullLogger<LinkService>.Instance, StandIn.Create<IServerService>((method, _) => method.Name is "get_All" ? new[] { Server } : null), events, StandIn.Create<IHostApplicationLifetime>((_, _) => null));
        }

        public LinkService Links { get; }

        public IPlayer Player { get; }

        public IServer Server { get; } = StandIn.Create<IServer>((method, _) => method.Name is "get_Name" ? "args-server-1" : null);

        public bool IsLinkStartedListenerFailing { get; init; }

        public bool IsServerConnectionClosed { get; private set; }

        public int ServerConnections { get; private set; }

        public int PlayerChannelsBuilt { get; private set; }
    }
}
