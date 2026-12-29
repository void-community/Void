using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Minecraft.Profiles;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Links;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Dependencies;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1.Lifecycle;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1.Packets.Serverbound;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Services.Lifecycle;

public class ServerClosesDuringLoginTests
{
    [Theory]
    [InlineData(Phase.Login, LinkStopReason.ServerDisconnected, true)]
    [InlineData(Phase.Login, LinkStopReason.PlayerDisconnected, false)]
    [InlineData(Phase.Login, LinkStopReason.Requested, false)] // Such as a plugin that moves the player
    [InlineData(Phase.Configuration, LinkStopReason.ServerDisconnected, false)] // Can go on with another server
    [InlineData(Phase.Play, LinkStopReason.ServerDisconnected, false)]
    public async Task OnlyAPlayerThatIsLoggingInIsKicked(Phase phase, LinkStopReason reason, bool isKicked)
    {
        using var connection = new Connection();
        await connection.SendLoginAsync();
        await connection.StopLinkAsync(reason, phase);

        Assert.Equal(isKicked ? ["The server closed the connection while you were logging in"] : [], connection.KicksBeforeNextServer);
    }

    [Fact]
    public async Task PlayerWhoseServerGotNothingOfItsLoginGoesToTheNextServer()
    {
        using var connection = new Connection();
        await connection.ReceiveAsync(Side.Server, new LoginPluginRequestPacket { MessageId = 1, Channel = "test", Data = Array.Empty<byte>() });
        await connection.StopLinkAsync(LinkStopReason.ServerDisconnected, Phase.Login);

        Assert.Empty(connection.KicksBeforeNextServer);
    }

    [Fact]
    public async Task StoppedLinkIsForgotten()
    {
        using var connection = new Connection();
        await connection.SendLoginAsync();
        await connection.StopLinkAsync(LinkStopReason.Requested, Phase.Login);
        await connection.StopLinkAsync(LinkStopReason.ServerDisconnected, Phase.Login);

        Assert.Empty(connection.KicksBeforeNextServer);
    }

    [Fact]
    public async Task LoginThatTheProxyReadsItselfIsNoReasonToKick()
    {
        // The link doesn't run yet while the proxy logs the player in
        using var connection = new Connection { IsLinkAlive = false };
        await connection.SendLoginAsync();
        await connection.StopLinkAsync(LinkStopReason.ServerDisconnected, Phase.Login);

        Assert.Empty(connection.KicksBeforeNextServer);
    }

    [Fact]
    public async Task PlayerThatHasLeftIsNotKicked()
    {
        using var connection = new Connection { IsPlayerConnected = false };
        await connection.SendLoginAsync();
        await connection.StopLinkAsync(LinkStopReason.ServerDisconnected, Phase.Login);

        Assert.Empty(connection.KicksBeforeNextServer);
    }

    [Fact]
    public async Task PlayerOfAnotherVersionIsLeftToItsOwnPlugin()
    {
        using var connection = new Connection(ProtocolVersion.MINECRAFT_1_12_2);
        await connection.SendLoginAsync();
        await connection.StopLinkAsync(LinkStopReason.ServerDisconnected, Phase.Login);

        Assert.Empty(connection.KicksBeforeNextServer);
    }

    [Fact]
    public async Task PlayerOfAnotherGameIsLeftAlone()
    {
        using var connection = new Connection();
        await connection.StopLinkAsync(StandIn.Create<IPlayer>((_, _) => null), LinkStopReason.ServerDisconnected);

        Assert.Empty(connection.ListenerExceptions);
    }

    private class Connection : IDisposable
    {
        private readonly TcpClient _client = new();
        private readonly List<string?> _kicks = [];
        private readonly MinecraftPlayer _player;
        private readonly EventService _events;
        private readonly ILink _link;

        public Connection(ProtocolVersion? version = null)
        {
            var players = StandIn.Create<IPlayerService>((method, arguments) =>
            {
                if (method.Name is nameof(IPlayerService.KickPlayerAsync))
                    _kicks.Add(arguments[1] as string);

                return null;
            });

            var services = StandIn.Create<IServiceProvider>((_, _) => players);
            var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Services" ? services : null);
            _player = new MinecraftPlayer(_client, context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, version ?? ProtocolVersion.MINECRAFT_1_20) { Phase = Phase.Login };

            var channel = StandIn.Create<INetworkChannel>((method, _) => method.Name is "get_IsAlive" ? IsPlayerConnected : null);
            _link = StandIn.Create<ILink>((method, _) => method.Name switch
            {
                "get_IsAlive" => IsLinkAlive,
                "get_PlayerChannel" => channel,
                _ => null
            });

            var container = new Container();
            container.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, container));

            _events = new EventService(StandIn.Create<ILogger<EventService>>((method, arguments) =>
            {
                if (method.Name is nameof(ILogger.Log))
                    ListenerExceptions.Add(arguments[3]);

                return null;
            }), container);

            // The platform looks for the next server. It registers its listener before the plugins do.
            _events.RegisterListeners(new NextServerSearch(() => KicksBeforeNextServer.AddRange(_kicks)), new LifecycleService(NullLogger<LifecycleService>.Instance, _events, players));
        }

        public bool IsLinkAlive { get; init; } = true;

        public bool IsPlayerConnected { get; init; } = true;

        public List<string?> KicksBeforeNextServer { get; } = [];

        public List<object?> ListenerExceptions { get; } = [];

        public async Task SendLoginAsync()
        {
            await ReceiveAsync(Side.Client, new LoginStartPacket { Profile = new GameProfile("Steve"), Key = null });
        }

        public async Task ReceiveAsync(Side side, INetworkMessage message)
        {
            await _events.ThrowAsync(new MessageReceivedEvent(side, side, Side.Proxy, side is Side.Client ? Direction.Serverbound : Direction.Clientbound, message, _link, _player), TestContext.Current.CancellationToken);
        }

        public async Task StopLinkAsync(LinkStopReason reason, Phase phase)
        {
            _player.Phase = phase;
            await StopLinkAsync(_player, reason);
        }

        public async Task StopLinkAsync(IPlayer player, LinkStopReason reason)
        {
            await _events.ThrowAsync(new LinkStoppedEvent(_link, player, reason), TestContext.Current.CancellationToken);
        }

        public void Dispose()
        {
            _client.Dispose();
        }
    }

    private class NextServerSearch(Action search) : IEventListener
    {
        [Subscribe]
        public void OnLinkStopped(LinkStoppedEvent @event)
        {
            search();
        }
    }
}
