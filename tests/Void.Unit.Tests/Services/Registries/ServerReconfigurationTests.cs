using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Channels.Extensions;
using Void.Minecraft.Network.Messages.Packets;
using Void.Minecraft.Network.Registries.PacketId;
using Void.Minecraft.Players;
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
using Void.Proxy.Plugins.Common.Extensions;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Void.Proxy.Plugins.Dependencies;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Channels;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Clientbound;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Serverbound;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Registries;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Services.Registries;

public class ServerReconfigurationTests
{
    [Fact]
    public async Task ServerSendsAPlayingPlayerBackToConfiguration()
    {
        foreach (var protocolVersion in Plugin.SupportedVersions)
        {
            var connection = await Connection.CreatePlayingAsync(protocolVersion);
            Assert.Equal((Phase.Play, Phase.Play, Phase.Play, Phase.Play), connection.Phases);

            await connection.ForwardAsync(new StartConfigurationPacket());
            Assert.True(connection.IsServerPaused);

            await connection.ForwardAsync(new AcknowledgeConfigurationPacket());
            Assert.False(connection.IsServerPaused);
            Assert.Equal((Phase.Configuration, Phase.Configuration, Phase.Configuration, Phase.Configuration), connection.Phases);

            await connection.ForwardAsync(new FinishConfigurationPacket());
            await connection.ForwardAsync(new AcknowledgeFinishConfigurationPacket());
            Assert.Equal((Phase.Play, Phase.Play, Phase.Play, Phase.Play), connection.Phases);
        }
    }

    [Fact]
    public async Task ServerIsReadOnlyOnceItsSideIsInConfiguration()
    {
        var connection = await Connection.CreatePlayingAsync(ProtocolVersion.Latest);
        var phases = new List<Phase>();
        connection.ServerResumed += () => phases.Add(connection.Phases.FromServer);

        await connection.ForwardAsync(new StartConfigurationPacket());
        await connection.ForwardAsync(new AcknowledgeConfigurationPacket());

        Assert.Equal([Phase.Configuration], phases);
    }

    [Fact]
    public async Task ServerStaysAsItIsWhenTheProxyStartsTheConfiguration()
    {
        var connection = await Connection.CreatePlayingAsync(ProtocolVersion.Latest);
        await connection.SendAsync(Side.Proxy, new StartConfigurationPacket());

        Assert.False(connection.IsServerPaused);
        Assert.Equal((Phase.Play, Phase.Play, Phase.Play, Phase.Play), connection.Phases);
    }

    private class Connection
    {
        private readonly EventService _events;
        private readonly MinecraftPlayer _player;
        private readonly INetworkChannel _playerChannel;
        private readonly INetworkChannel _serverChannel;
        private readonly ILink _link;

        private Connection(ProtocolVersion protocolVersion)
        {
            _playerChannel = CreateChannel(new MinecraftPacketMessageStream());
            _serverChannel = CreateChannel(new MinecraftPacketMessageStream());

            var container = new Container();
            _events = new EventService(NullLogger<EventService>.Instance, container);
            container.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, container));

            var plugin = new Plugin(StandIn.Create<IDependencyService>((_, _) => null));
            _events.RegisterListeners(new RegistryService(NullLogger<RegistryService>.Instance, plugin, StandIn.Create<IPlayerService>((_, _) => null), StandIn.Create<ILinkService>((_, _) => false), _events), new ChannelService());

            var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] as Type == typeof(ILoggerFactory) ? NullLoggerFactory.Instance : _events);
            var context = StandIn.Create<IPlayerContext>((method, _) => method.Name switch
            {
                "get_Services" => services,
                "get_Channel" => _playerChannel,
                _ => null
            });

            _player = new MinecraftPlayer(new TcpClient(), context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, protocolVersion);
            _link = StandIn.Create<ILink>((method, _) => method.Name switch
            {
                "get_IsAlive" => true,
                "get_Player" => _player,
                "get_PlayerChannel" => _playerChannel,
                "get_ServerChannel" => _serverChannel,
                _ => null
            });
        }

        public event Action? ServerResumed;

        public bool IsServerPaused { get; private set; }

        /// <summary>The phase whose packets are read from the server, written to the player, read from the player and written to the server.</summary>
        public (Phase FromServer, Phase ToPlayer, Phase FromPlayer, Phase ToServer) Phases
        {
            get
            {
                var player = _playerChannel.MinecraftRegistries.PacketIdSystem;
                var server = _serverChannel.MinecraftRegistries.PacketIdSystem;
                return (GetPhase(server.Read), GetPhase(player.Write), GetPhase(player.Read), GetPhase(server.Write));
            }
        }

        public static async Task<Connection> CreatePlayingAsync(ProtocolVersion protocolVersion)
        {
            var connection = new Connection(protocolVersion);

            foreach (var phase in new[] { Phase.Handshake, Phase.Configuration })
            {
                await connection._player.SetPhaseAsync(connection._link, Side.Client, phase, connection._playerChannel, TestContext.Current.CancellationToken);
                await connection._player.SetPhaseAsync(connection._link, Side.Server, phase, connection._serverChannel, TestContext.Current.CancellationToken);
            }

            await connection.ForwardAsync(new FinishConfigurationPacket());
            await connection.ForwardAsync(new AcknowledgeFinishConfigurationPacket());

            return connection;
        }

        public async Task ForwardAsync(INetworkMessage message)
        {
            var (from, direction) = message is IMinecraftServerboundPacket ? (Side.Client, Direction.Serverbound) : (Side.Server, Direction.Clientbound);
            await _events.ThrowAsync(new MessageReceivedEvent(from, from, Side.Proxy, direction, message, _link, _player), TestContext.Current.CancellationToken);
            await SendAsync(from, message);
        }

        public async Task SendAsync(Side origin, INetworkMessage message)
        {
            var (to, direction) = message is IMinecraftServerboundPacket ? (Side.Server, Direction.Serverbound) : (Side.Client, Direction.Clientbound);
            await _events.ThrowAsync(new MessageSentEvent(origin, Side.Proxy, to, direction, message, _link, _player), TestContext.Current.CancellationToken);
        }

        private static Phase GetPhase(IMinecraftPacketIdRegistry registry)
        {
            if (registry.Contains<StartConfigurationPacket>() || registry.Contains<AcknowledgeConfigurationPacket>())
                return Phase.Play;

            Assert.True(registry.Contains<FinishConfigurationPacket>() || registry.Contains<AcknowledgeFinishConfigurationPacket>());
            return Phase.Configuration;
        }

        private INetworkChannel CreateChannel(MinecraftPacketMessageStream stream)
        {
            return StandIn.Create<INetworkChannel>((method, arguments) =>
            {
                switch (method.Name)
                {
                    case nameof(INetworkChannel.TryGet):
                        arguments[0] = stream;
                        return true;
                    case nameof(INetworkChannel.Pause):
                        Assert.False(IsServerPaused);
                        IsServerPaused = true;
                        return null;
                    case nameof(INetworkChannel.Resume):
                        Assert.True(IsServerPaused);
                        IsServerPaused = false;
                        ServerResumed?.Invoke();
                        return null;
                    default:
                        return null;
                }
            });
        }
    }
}
