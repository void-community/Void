using System;
using System.Net.Sockets;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Minecraft.Profiles;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Servers;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Network.Streams.Encryption;
using Void.Proxy.Plugins.Dependencies;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Compression;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;
using Latest = Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest;
using Middle = Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1;
using Oldest = Void.Proxy.Plugins.ProtocolSupport.Java.v1_7_2_to_1_12_2;

namespace Void.Unit.Tests.Services.Authentication;

public class ServerLoginProfileTests
{
    private static readonly GameProfile ProxyProfile = new("Notch");
    private static readonly GameProfile ServerProfile = new("Notch");

    private static readonly INetworkMessage[] LoginSuccessPackets =
    [
        new Oldest.Packets.Clientbound.LoginSuccessPacket { GameProfile = ServerProfile },
        new Middle.Packets.Clientbound.LoginSuccessPacket { GameProfile = ServerProfile },
        new Latest.Packets.Clientbound.LoginSuccessPacket { GameProfile = ServerProfile, StrictErrorHandling = null, SessionId = null }
    ];

    [Fact]
    public async Task PlayerThatAServerVerifiedGetsItsProfile()
    {
        await Assert.AllAsync(LoginSuccessPackets, async packet => Assert.Same(ServerProfile, await LogInAsync(packet, isEncrypted: true, profile: null)));
    }

    [Fact]
    public async Task PlayerThatNobodyVerifiedStaysUnknown()
    {
        await Assert.AllAsync(LoginSuccessPackets, async packet => Assert.Null(await LogInAsync(packet, isEncrypted: false, profile: null)));
    }

    [Fact]
    public async Task PlayerThatTheProxyLoggedInKeepsItsProfile()
    {
        await Assert.AllAsync(LoginSuccessPackets, async packet => Assert.Same(ProxyProfile, await LogInAsync(packet, isEncrypted: true, ProxyProfile)));
    }

    private static async Task<GameProfile?> LogInAsync(INetworkMessage loginSuccess, bool isEncrypted, GameProfile? profile)
    {
        using var client = new TcpClient();
        var player = new MinecraftPlayer(client, StandIn.Create<IPlayerContext>((_, _) => null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_20) { Profile = profile };
        var server = StandIn.Create<INetworkChannel>((method, _) => method.Name is nameof(INetworkChannel.Has) ? isEncrypted && method.GetGenericArguments()[0] == typeof(AesCfb8BufferedStream) : null);
        var link = StandIn.Create<ILink>((method, _) => method.Name is "get_ServerChannel" ? server : null);

        var container = new Container();
        var events = new EventService(NullLogger<EventService>.Instance, container);
        var dependencies = new DependencyService(NullLogger<DependencyService>.Instance, container);
        container.RegisterInstance<IDependencyService>(dependencies);

        var players = StandIn.Create<IPlayerService>((_, _) => null);
        var servers = StandIn.Create<IServerService>((_, _) => null);
        var console = StandIn.Create<IConsoleService>((_, _) => null);
        events.RegisterListeners(
            new Oldest.Authentication.AuthenticationService(NullLogger<Oldest.Authentication.AuthenticationService>.Instance, events, players, servers, console, dependencies),
            new Middle.Authentication.AuthenticationService(NullLogger<Middle.Authentication.AuthenticationService>.Instance, events, players, servers, console, dependencies),
            new Latest.Authentication.AuthenticationService(NullLogger<Latest.Authentication.AuthenticationService>.Instance, events, players, servers, console, dependencies, new CompressionService(NullLogger<CompressionService>.Instance)));

        await events.ThrowAsync(new MessageReceivedEvent(Side.Server, Side.Server, Side.Proxy, Direction.Clientbound, loginSuccess, link, player), TestContext.Current.CancellationToken);
        return player.Profile;
    }
}
