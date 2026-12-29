using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Buffers;
using Void.Minecraft.Events.Chat;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Channels.Extensions;
using Void.Minecraft.Network.Definitions;
using Void.Minecraft.Network.Messages.Packets;
using Void.Minecraft.Network.Registries.PacketId;
using Void.Minecraft.Network.Registries.PacketId.Extensions;
using Void.Minecraft.Players;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Authentication;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Servers;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Extensions;
using Void.Proxy.Plugins.Common.Network.Bundles;
using Void.Proxy.Plugins.Common.Network.Messages.Binary;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Void.Proxy.Plugins.Dependencies;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Authentication;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Channels;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Commands;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Compression;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Lifecycle;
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
            Assert.Equal((Phase.Play, Phase.Configuration, Phase.Play, Phase.Play), connection.Phases);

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
        Assert.Equal((Phase.Play, Phase.Configuration, Phase.Play, Phase.Play), connection.Phases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlayerIsToldToConfigureOnlyOnceWhenItsServerCloses(bool isTold)
    {
        var connection = await Connection.CreatePlayingAsync(ProtocolVersion.Latest);

        if (isTold)
            await connection.ForwardAsync(new StartConfigurationPacket());

        // The player still moves in the world it leaves, and then answers
        connection.PlayerMessages.Enqueue(new MinecraftBinaryPacket(id: 0x1D, new MemoryStream([0])));
        connection.PlayerMessages.Enqueue(new AcknowledgeConfigurationPacket());
        await connection.StartMoveAsync();

        Assert.Empty(connection.PlayerMessages);
        Assert.Equal(isTold ? 0 : 1, connection.SentToPlayer.Count(message => message is StartConfigurationPacket));
        Assert.Equal((Phase.Configuration, Phase.Configuration), (connection.Phases.ToPlayer, connection.Phases.FromPlayer));
    }

    [Fact]
    public async Task PlayerThatHasAnsweredIsNotAskedAgain()
    {
        var connection = await Connection.CreatePlayingAsync(ProtocolVersion.Latest);
        await connection.ForwardAsync(new StartConfigurationPacket());
        await connection.ForwardAsync(new AcknowledgeConfigurationPacket());

        await connection.StartMoveAsync();

        Assert.Empty(connection.SentToPlayer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlayerIsMovedWhenItsServerClosesAsTheConfigurationEnds(bool hasAnswered)
    {
        var connection = await Connection.CreatePlayingAsync(ProtocolVersion.Latest);
        await connection.ForwardAsync(new StartConfigurationPacket());
        await connection.ForwardAsync(new AcknowledgeConfigurationPacket());
        await connection.ForwardAsync(new FinishConfigurationPacket());

        if (hasAnswered)
            await connection.ReceiveAsync(new AcknowledgeFinishConfigurationPacket());
        else
            connection.PlayerMessages.Enqueue(new AcknowledgeFinishConfigurationPacket());

        // The server doesn't have the answer yet
        Assert.Equal(Phase.Configuration, connection.Phases.ToServer);

        connection.PlayerMessages.Enqueue(new AcknowledgeConfigurationPacket());
        await connection.StartMoveAsync();

        Assert.Empty(connection.PlayerMessages);
        Assert.IsType<StartConfigurationPacket>(Assert.Single(connection.SentToPlayer));
        Assert.Equal((Phase.Configuration, Phase.Configuration), (connection.Phases.ToPlayer, connection.Phases.FromPlayer));
    }

    [Fact]
    public async Task PluginSeesTheConfigurationThatTheProxyStarts()
    {
        var connection = await Connection.CreatePlayingAsync(ProtocolVersion.Latest);
        var listener = new PluginListener();
        connection.AddPlugin(listener);

        await connection.SendAsync(Side.Proxy, new StartConfigurationPacket());

        Assert.IsType<PluginPacket>(Assert.Single(listener.PluginPackets));
    }

    [Fact]
    public async Task KickBeforeTheAnswerSendsItsReasonInConfiguration()
    {
        var connection = await Connection.CreatePlayingAsync(ProtocolVersion.Latest);
        await connection.ForwardAsync(new StartConfigurationPacket());

        Assert.True(await connection.KickAsync());
        Assert.IsType<NbtDisconnectPacket>(Assert.Single(connection.SentToPlayer));
        Assert.Equal(Phase.Configuration, connection.Phases.ToPlayer);
    }

    [Fact]
    public async Task CommandBeforeTheAnswerIsNotSentToTheServer()
    {
        foreach (var protocolVersion in Plugin.SupportedVersions)
        {
            var connection = await Connection.CreatePlayingAsync(protocolVersion);
            await connection.ForwardAsync(new StartConfigurationPacket());
            await connection.ForwardAsync(new AcknowledgeConfigurationPacket());
            await connection.ForwardAsync(new FinishConfigurationPacket());

            // The player was told that its configuration ends. The server takes no play packets before it has the player's answer.
            Assert.Equal(ChatSendResult.NotPlaying, await connection.RunCommandAsync());

            // The proxy has the player's answer, but the server doesn't have it yet
            Assert.False(await connection.ReceiveAsync(new AcknowledgeFinishConfigurationPacket()));
            Assert.Equal(ChatSendResult.NotPlaying, await connection.RunCommandAsync());
            Assert.Empty(connection.SentToServer);

            await connection.SendAsync(Side.Client, new AcknowledgeFinishConfigurationPacket());
            Assert.Equal(ChatSendResult.Success, await connection.RunCommandAsync());
            Assert.Single(connection.SentToServer);
        }
    }

    private class PluginListener : IEventListener
    {
        public List<INetworkMessage> PluginPackets { get; } = [];

        [Subscribe]
        public void OnMessageSent(MessageSentEvent @event)
        {
            if (@event.Message is PluginPacket)
                PluginPackets.Add(@event.Message);
        }
    }

    // A plugin's own type for Start Configuration
    private class PluginPacket : IMinecraftClientboundPacket<PluginPacket>
    {
        public static PluginPacket Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
        {
            return new PluginPacket();
        }

        public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
        {
        }

        public void Dispose()
        {
            GC.SuppressFinalize(this);
        }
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
            _playerChannel = CreateChannel(new MinecraftPacketMessageStream(), SentToPlayer);
            _serverChannel = CreateChannel(new MinecraftPacketMessageStream(), SentToServer);

            var container = new Container();
            _events = new EventService(NullLogger<EventService>.Instance, container);
            container.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, container));

            var plugin = new Plugin(StandIn.Create<IDependencyService>((_, _) => null));
            var players = StandIn.Create<IPlayerService>((_, _) => null);
            var bundles = StandIn.Create<IServiceProvider>((_, _) => StandIn.Create<IBundleService>((_, _) => null));
            var dependencies = StandIn.Create<IDependencyService>((_, _) => bundles);

            _events.RegisterListeners(
                new RegistryService(NullLogger<RegistryService>.Instance, plugin, players, StandIn.Create<ILinkService>((_, _) => false), _events),
                new ChannelService(),
                new AuthenticationService(NullLogger<AuthenticationService>.Instance, _events, players, StandIn.Create<IServerService>((_, _) => null), StandIn.Create<IConsoleService>((_, _) => null), dependencies, new CompressionService(NullLogger<CompressionService>.Instance)),
                new LifecycleService(NullLogger<LifecycleService>.Instance, _events, players),
                new CommandService(NullLogger<CommandService>.Instance, _events, StandIn.Create<ICommandService>((_, _) => null)));

            var links = StandIn.Create<ILinkService>((_, arguments) =>
            {
                arguments[1] = _link;
                return true;
            });

            var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] as Type switch
            {
                { } type when type == typeof(ILoggerFactory) => NullLoggerFactory.Instance,
                { } type when type == typeof(IDependencyService) => dependencies,
                { } type when type == typeof(IChannelBuilderService) => StandIn.Create<IChannelBuilderService>((_, _) => null),
                { } type when type == typeof(ILinkService) => links,
                _ => _events
            });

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

        public Queue<INetworkMessage> PlayerMessages { get; } = [];

        public List<INetworkMessage> SentToPlayer { get; } = [];

        public List<INetworkMessage> SentToServer { get; } = [];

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
            Assert.False(await ReceiveAsync(message));
            await SendAsync(message is IMinecraftServerboundPacket ? Side.Client : Side.Server, message);
        }

        /// <summary>Tells whether the proxy keeps the message.</summary>
        public async Task<bool> ReceiveAsync(INetworkMessage message)
        {
            var (from, direction) = message is IMinecraftServerboundPacket ? (Side.Client, Direction.Serverbound) : (Side.Server, Direction.Clientbound);
            return await _events.ThrowWithResultAsync(new MessageReceivedEvent(from, from, Side.Proxy, direction, message, _link, _player), TestContext.Current.CancellationToken);
        }

        public async Task SendAsync(Side origin, INetworkMessage message)
        {
            var (to, direction) = message is IMinecraftServerboundPacket ? (Side.Server, Direction.Serverbound) : (Side.Client, Direction.Clientbound);
            await _events.ThrowAsync(new MessageSentEvent(origin, Side.Proxy, to, direction, message, _link, _player), TestContext.Current.CancellationToken);
        }

        /// <summary>A plugin that has its own type for Start Configuration. The link is new, so the server's side has only the packets of the handshake.</summary>
        public void AddPlugin(IEventListener listener)
        {
            _serverChannel.MinecraftRegistries.PacketIdSystem.Reset();
            _playerChannel.MinecraftRegistries.PacketIdPlugins.Get(Operation.Write, StandIn.Create<IPlugin>((_, _) => null)).RegisterPacket<PluginPacket>(ProtocolVersion.Latest, PacketIdDefinitions.ClientboundStartConfiguration);
            _events.RegisterListeners(listener);
        }

        /// <summary>The server is gone, and the proxy starts to connect the player to another one.</summary>
        public async Task StartMoveAsync()
        {
            await _events.ThrowAsync(new AuthenticationStartingEvent(_link, _player), TestContext.Current.CancellationToken);
        }

        /// <summary>A plugin runs a command for the player.</summary>
        public async Task<ChatSendResult> RunCommandAsync()
        {
            return await _events.ThrowWithResultAsync(new ChatCommandSendEvent(_player, "spawn", Side.Proxy), TestContext.Current.CancellationToken);
        }

        public async Task<bool> KickAsync()
        {
            return await _events.ThrowWithResultAsync(new PlayerKickEvent(_player, "Reason"), TestContext.Current.CancellationToken);
        }

        private static Phase GetPhase(IMinecraftPacketIdRegistry registry)
        {
            if (registry.Contains<StartConfigurationPacket>() || registry.Contains<AcknowledgeConfigurationPacket>())
                return Phase.Play;

            Assert.True(registry.Contains<FinishConfigurationPacket>() || registry.Contains<AcknowledgeFinishConfigurationPacket>());
            return Phase.Configuration;
        }

        private INetworkChannel CreateChannel(MinecraftPacketMessageStream stream, List<INetworkMessage> sent)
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
                    case nameof(INetworkChannel.ReadMessageAsync):
                        // Any other packet arrives as a binary message
                        Assert.True(PlayerMessages.Peek() is MinecraftBinaryPacket || stream.Registries.PacketIdSystem.Read.Contains(PlayerMessages.Peek()));
                        return ValueTask.FromResult(PlayerMessages.Dequeue());
                    case nameof(INetworkChannel.WriteMessageAsync):
                        sent.Add(Assert.IsAssignableFrom<INetworkMessage>(arguments[0]));
                        return null;
                    default:
                        return null;
                }
            });
        }
    }
}
