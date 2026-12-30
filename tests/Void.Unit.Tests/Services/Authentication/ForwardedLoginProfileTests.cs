using System;
using System.Net.Sockets;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Minecraft.Profiles;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Servers;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Services.Authentication;
using Void.Proxy.Plugins.Dependencies;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;
using Configured = Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest;
using Flattened = Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1;
using Legacy = Void.Proxy.Plugins.ProtocolSupport.Java.v1_7_2_to_1_12_2;

namespace Void.Unit.Tests.Services.Authentication;

/// <summary>The profile of a player that a server logs in itself, while the proxy passes that login on.</summary>
public class ForwardedLoginProfileTests
{
    // What the game says of itself, and what the server logs it in with
    private static readonly GameProfile Claimed = new("Notch", Uuid.CreateOfflinePlayer("Notch"));
    private static readonly GameProfile Verified = new("Notch", Uuid.Parse("069a79f4-44e9-4726-a5be-fca90e38aaf5"), [new Property("textures", "e30=", signature: "c2lnbmVk")]);

    // One protocol version of each plugin that logs players in
    public static TheoryData<int> Versions => new()
    {
        ProtocolVersion.MINECRAFT_1_12_2.Value,
        ProtocolVersion.MINECRAFT_1_16_4.Value,
        ProtocolVersion.MINECRAFT_1_21.Value
    };

    [Theory]
    [MemberData(nameof(Versions))]
    public void PlayerThatAServerLogsInGetsTheProfileTheServerAnswersWith(int protocol)
    {
        var version = ProtocolVersion.Get(protocol);
        var player = CreatePlayer(version);

        CreateService(version).OnMessageSent(Sent(Side.Server, CreateLoginSuccess(version, Verified), player));

        Assert.Same(Verified, player.Profile);
        Assert.Equal("Notch", player.ToString());
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public void PlayerThatOnlyStartsItsLoginIsNobody(int protocol)
    {
        // The proxy takes a player that has a profile as logged in already, and nobody has verified what a game says of itself
        var version = ProtocolVersion.Get(protocol);
        var player = CreatePlayer(version);
        var service = CreateService(version);

        // Whoever passes a Login Start on, it holds only what the game says
        foreach (var origin in new[] { Side.Client, Side.Server })
            service.OnMessageSent(Sent(origin, CreateLoginStart(version, Claimed), player));

        Assert.Null(player.Profile);
        Assert.Equal("127.0.0.1:50000", player.ToString());
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public void PlayerThatAnswersItsLoginItselfIsNobody(int protocol)
    {
        var version = ProtocolVersion.Get(protocol);
        var player = CreatePlayer(version);

        CreateService(version).OnMessageSent(Sent(Side.Client, CreateLoginSuccess(version, Claimed), player));

        Assert.Null(player.Profile);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public void PlayerThatTheProxyLogsInKeepsItsProfile(int protocol)
    {
        var version = ProtocolVersion.Get(protocol);
        var player = CreatePlayer(version);
        var service = CreateService(version);

        // The proxy has the profile from Mojang, and writes both packets itself
        player.Profile = Verified;

        service.OnMessageSent(Sent(Side.Proxy, CreateLoginStart(version, Claimed), player));
        service.OnMessageSent(Sent(Side.Proxy, CreateLoginSuccess(version, Claimed), player));

        Assert.Same(Verified, player.Profile);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public void PlayerOfAVersionThatAnotherPluginHandlesIsLeftAlone(int protocol)
    {
        var version = ProtocolVersion.Get(protocol);

        foreach (var other in Versions)
        {
            if (other.Data == protocol)
                continue;

            var player = CreatePlayer(ProtocolVersion.Get(other.Data));

            CreateService(version).OnMessageSent(Sent(Side.Server, CreateLoginSuccess(version, Verified), player));

            Assert.Null(player.Profile);
        }
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public void PlayerOfAnotherGameIsLeftAlone(int protocol)
    {
        var version = ProtocolVersion.Get(protocol);
        var written = false;
        var player = StandIn.Create<IPlayer>((method, _) =>
        {
            written |= method.Name.StartsWith("set_", StringComparison.Ordinal);
            return null;
        });

        CreateService(version).OnMessageSent(Sent(Side.Server, CreateLoginSuccess(version, Verified), player));

        Assert.False(written);
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task PlayerGetsItsProfileAsTheLoginSuccessPassesThroughItsLink(int protocol)
    {
        // The listener is told by the proxy's events here, as it is when a link passes a message on
        var version = ProtocolVersion.Get(protocol);
        var player = CreatePlayer(version);

        var container = new Container();
        var events = new EventService(NullLogger<EventService>.Instance, container);
        container.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, container));
        events.RegisterListeners(CreateService(version));

        await events.ThrowAsync(Sent(Side.Client, CreateLoginStart(version, Claimed), player), TestContext.Current.CancellationToken);
        Assert.Null(player.Profile);

        await events.ThrowAsync(Sent(Side.Server, CreateLoginSuccess(version, Verified), player), TestContext.Current.CancellationToken);
        Assert.Same(Verified, player.Profile);
    }

    private static MinecraftPlayer CreatePlayer(ProtocolVersion version)
    {
        // Its channel reads no packets, as that of a player does that still logs in
        var channel = StandIn.Create<INetworkChannel>((_, _) => null);
        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Channel" ? channel : null);

        return new MinecraftPlayer(new TcpClient(), context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, version);
    }

    private static MessageSentEvent Sent(Side origin, INetworkMessage message, IPlayer player)
    {
        // A Login Start goes to the server and a Login Success to the player, whoever wrote it
        var isLoginSuccess = message is Legacy.Packets.Clientbound.LoginSuccessPacket or Flattened.Packets.Clientbound.LoginSuccessPacket or Configured.Packets.Clientbound.LoginSuccessPacket;

        return new MessageSentEvent(origin, Side.Proxy, isLoginSuccess ? Side.Client : Side.Server, isLoginSuccess ? Direction.Clientbound : Direction.Serverbound, message, StandIn.Create<ILink>((_, _) => null), player);
    }

    private static AbstractAuthenticationService CreateService(ProtocolVersion version)
    {
        var events = StandIn.Create<IEventService>((_, _) => null);
        var players = StandIn.Create<IPlayerService>((_, _) => null);
        var servers = StandIn.Create<IServerService>((_, _) => null);
        var console = StandIn.Create<IConsoleService>((_, _) => null);
        var dependencies = StandIn.Create<IDependencyService>((_, _) => null);

        if (version <= ProtocolVersion.MINECRAFT_1_12_2)
            return new Legacy.Authentication.AuthenticationService(NullLogger<Legacy.Authentication.AuthenticationService>.Instance, events, players, servers, console, dependencies);

        if (version <= ProtocolVersion.MINECRAFT_1_20)
            return new Flattened.Authentication.AuthenticationService(NullLogger<Flattened.Authentication.AuthenticationService>.Instance, events, players, servers, console, dependencies);

        return new Configured.Authentication.AuthenticationService(NullLogger<Configured.Authentication.AuthenticationService>.Instance, events, players, servers, console, dependencies, new Configured.Compression.CompressionService(NullLogger<Configured.Compression.CompressionService>.Instance));
    }

    private static INetworkMessage CreateLoginStart(ProtocolVersion version, GameProfile profile)
    {
        if (version <= ProtocolVersion.MINECRAFT_1_12_2)
            return new Legacy.Packets.Serverbound.LoginStartPacket { Profile = profile };

        if (version <= ProtocolVersion.MINECRAFT_1_20)
            return new Flattened.Packets.Serverbound.LoginStartPacket { Profile = profile, Key = null };

        return new Configured.Packets.Serverbound.LoginStartPacket { Profile = profile };
    }

    private static INetworkMessage CreateLoginSuccess(ProtocolVersion version, GameProfile profile)
    {
        if (version <= ProtocolVersion.MINECRAFT_1_12_2)
            return new Legacy.Packets.Clientbound.LoginSuccessPacket { GameProfile = profile };

        if (version <= ProtocolVersion.MINECRAFT_1_20)
            return new Flattened.Packets.Clientbound.LoginSuccessPacket { GameProfile = profile };

        return new Configured.Packets.Clientbound.LoginSuccessPacket { GameProfile = profile, SessionId = default, StrictErrorHandling = false };
    }
}
