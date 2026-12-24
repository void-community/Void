using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Registries;
using Void.Minecraft.Network.Registries.PacketId;
using Void.Minecraft.Network.Streams.Packet;
using Void.Minecraft.Players;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Servers;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1.Authentication;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1.Lifecycle;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1.Packets.Clientbound;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Services;

/// <summary>Whether a kick counts as made once the proxy has handled <see cref="PlayerKickEvent"/>, which decides if it waits for the player to leave.</summary>
public class PlayerKickResultTests
{
    private readonly IEventService _events = StandIn.Create<IEventService>((_, _) => null);
    private readonly IPlayerService _players = StandIn.Create<IPlayerService>((_, _) => null);
    private readonly List<object?> _sent = [];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KickAPluginMadeStaysMade(bool isMade)
    {
        // No packet that tells this player why it is kicked is registered.
        var @event = new PlayerKickEvent(CreatePlayer(nextState: 2)) { Result = isMade };
        await new LifecycleService(NullLogger<LifecycleService>.Instance, _events, _players).OnPlayerKickEvent(@event, TestContext.Current.CancellationToken);

        Assert.Equal(isMade, @event.Result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KickThatReachesThePlayerIsMade(bool isMade)
    {
        // The player is also told the reason when a plugin already made the kick.
        var @event = new PlayerKickEvent(CreatePlayer(nextState: 2, typeof(LoginSuccessPacket))) { Result = isMade };
        await new LifecycleService(NullLogger<LifecycleService>.Instance, _events, _players).OnPlayerKickEvent(@event, TestContext.Current.CancellationToken);

        Assert.True(@event.Result);
        Assert.IsType<JsonDisconnectPacket>(Assert.Single(_sent));
    }

    [Fact]
    public async Task KickOfAStatusQueryIsNotMade()
    {
        // The proxy waits for a player whose kick was made to leave, but nothing tells a status query that it is kicked.
        var player = CreatePlayer(nextState: 1, typeof(HandshakePacket));
        var @event = new PlayerKickEvent(player);
        await CreateAuthenticationService().OnPlayerKickEvent(@event, TestContext.Current.CancellationToken);

        Assert.False(@event.Result);
        Assert.NotEqual(Phase.Login, player.Phase);
    }

    [Fact]
    public async Task KickedLoginIsReadyToBeToldTheReason()
    {
        var player = CreatePlayer(nextState: 2, typeof(HandshakePacket));
        await CreateAuthenticationService().OnPlayerKickEvent(new PlayerKickEvent(player), TestContext.Current.CancellationToken);

        Assert.Equal(Phase.Login, player.Phase);
    }

    private AuthenticationService CreateAuthenticationService()
    {
        return new AuthenticationService(NullLogger<AuthenticationService>.Instance, _events, _players, StandIn.Create<IServerService>((_, _) => null), StandIn.Create<IConsoleService>((_, _) => null), StandIn.Create<IDependencyService>((_, _) => null));
    }

    private MinecraftPlayer CreatePlayer(int nextState, params Type[] registeredPackets)
    {
        var handshake = new HandshakePacket { ProtocolVersion = ProtocolVersion.MINECRAFT_1_20.Value, ServerAddress = "play.example.com", ServerPort = 25565, NextState = nextState };
        var packetIds = StandIn.Create<IMinecraftPacketIdSystemRegistry>((method, _) => method.Name is nameof(IMinecraftPacketIdSystemRegistry.Contains) ? registeredPackets.Contains(method.GetGenericArguments()[0]) : null);
        var registries = StandIn.Create<IRegistryHolder>((method, _) => method.Name is "get_PacketIdSystem" ? packetIds : null);
        var stream = StandIn.Create<IMinecraftPacketMessageStream>((method, _) => method.Name is "get_Registries" ? registries : null);

        var channel = StandIn.Create<INetworkChannel>((method, arguments) =>
        {
            switch (method.Name)
            {
                case nameof(INetworkChannel.ReadMessageAsync):
                    return ValueTask.FromResult<INetworkMessage>(handshake);
                case nameof(INetworkChannel.Get):
                    return stream;
                case nameof(INetworkChannel.WriteMessageAsync):
                    _sent.Add(arguments[0]);
                    return null;
                case nameof(INetworkChannel.TryGet) when registeredPackets.Length > 0:
                    arguments[0] = stream;
                    return true;
                default:
                    return null;
            }
        });

        var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments is [Type type] && type == typeof(ILoggerFactory) ? NullLoggerFactory.Instance : _events);
        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name switch
        {
            "get_Channel" => channel,
            "get_Services" => services,
            _ => null
        });

        return new MinecraftPlayer(new TcpClient(), context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_20);
    }
}
