using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Events;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Messages.Packets;
using Void.Minecraft.Players;
using Void.Minecraft.Players.Extensions;
using Void.Minecraft.Profiles;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events.Authentication;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Servers;
using Void.Proxy.Plugins.Common.Events;
using Void.Proxy.Plugins.Common.Network.Messages.Binary;
using Void.Proxy.Plugins.Common.Services.Authentication;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Compression;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Clientbound;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Serverbound;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;
using AuthenticationService = Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Authentication.AuthenticationService;

namespace Void.Unit.Tests.Services.Authentication;

public class AuthenticationServiceTests
{
    [Fact]
    public async Task PlayerThatStopsLoggingInAfterLoginStartLeaves()
    {
        // Login Start gives the player its profile, and a player with a profile counts as logged in when the proxy tries the next server.
        var channelClosed = false;
        var channel = StandIn.Create<INetworkChannel>((method, _) =>
        {
            if (method.Name is nameof(INetworkChannel.Close))
                channelClosed = true;

            return method.Name is "get_IsAlive" ? !channelClosed : null;
        });

        var player = new MinecraftPlayer(new TcpClient(), StandIn.Create<IPlayerContext>((_, _) => null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_20_2);
        var link = StandIn.Create<ILink>((method, _) => method.Name switch
        {
            "get_Player" => player,
            "get_PlayerChannel" => channel,
            _ => null
        });

        // The player never answers the encryption request.
        var events = StandIn.Create<IEventService>((method, arguments) => arguments is [PlayerVerifyingEncryptionEvent, ..] ? throw new StreamTimeoutException(Operation.Read) : null);
        var service = new LoginStartOnlyAuthenticationService(events);

        await Assert.ThrowsAsync<StreamTimeoutException>(() => service.AuthenticateAsync(link).AsTask());

        Assert.True(channelClosed);
    }

    [Fact]
    public async Task ServerThatSendsWhatNoLoginReadsIsDroppedAsIfItClosed()
    {
        // A server that broke down during login can send a packet of another phase, which neither the proxy nor the player can read.
        var serverClosed = false;
        var server = StandIn.Create<INetworkChannel>((method, _) =>
        {
            if (method.Name is nameof(INetworkChannel.Close))
                serverClosed = true;

            return method.Name switch
            {
                "get_IsAlive" => !serverClosed,
                nameof(INetworkChannel.ReadMessageAsync) => ValueTask.FromResult<INetworkMessage>(new MinecraftBinaryPacket(id: 0x1A, new MemoryStream([1, 2, 3]))),
                _ => null
            };
        });

        var forwardedToPlayer = false;
        var playerChannel = StandIn.Create<INetworkChannel>((method, _) =>
        {
            if (method.Name is nameof(INetworkChannel.WriteMessageAsync))
                forwardedToPlayer = true;

            return method.Name is "get_IsAlive" ? true : null;
        });

        var events = StandIn.Create<IEventService>((_, _) => null);
        var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] switch
        {
            Type type when type == typeof(IEventService) => events,
            Type type when type == typeof(ILoggerFactory) => NullLoggerFactory.Instance,
            _ => null
        });

        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Services" ? services : null);
        var player = new MinecraftPlayer(new TcpClient(), context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_14_4) { Profile = new GameProfile("Notch") };
        var link = StandIn.Create<ILink>((method, _) => method.Name switch
        {
            "get_Player" => player,
            "get_PlayerChannel" => playerChannel,
            "get_ServerChannel" => server,
            _ => null
        });

        var service = new LoginStartOnlyAuthenticationService(events);

        await Assert.ThrowsAsync<StreamClosedException>(() => service.AuthenticateServerAsync(link).AsTask());

        Assert.True(serverClosed);
        Assert.False(forwardedToPlayer);
    }

    [Fact]
    public async Task ServerThatAsksForACookieIsAnsweredThatThePlayerKeepsNone()
    {
        // A game keeps cookies for the server it is transferred to, and the proxy connects to every server anew.
        var sent = new List<INetworkMessage>();
        var server = StandIn.Create<INetworkChannel>((method, arguments) =>
        {
            if (method.Name is nameof(INetworkChannel.WriteMessageAsync) && arguments is [INetworkMessage message, ..])
                sent.Add(message);

            return null;
        });

        var events = StandIn.Create<IEventService>((_, _) => null);
        var services = StandIn.Create<IServiceProvider>((_, _) => events);
        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Services" ? services : null);
        using var client = new TcpClient();
        var player = new MinecraftPlayer(client, context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_20_5);
        var link = StandIn.Create<ILink>((method, _) => method.Name switch
        {
            "get_Player" => player,
            "get_ServerChannel" => server,
            _ => null
        });

        var result = await new ExposedAuthenticationService(events).HandleAsync(link, new CookieRequestPacket { Key = "example:session" });

        Assert.Equal(AuthenticationResult.NoResult, result);
        var response = Assert.IsType<CookieResponsePacket>(Assert.Single(sent));
        Assert.Equal("example:session", response.Key);
        Assert.Null(response.Payload);
    }

    [Theory]
    [InlineData(AuthenticationSide.Proxy, 2, true)]
    [InlineData(AuthenticationSide.Server, 2, true)]
    [InlineData(AuthenticationSide.Server, 3, true)] // Another server transferred the player
    [InlineData(AuthenticationSide.Server, 2, false)]
    public async Task ServerGetsAHandshakeWhoeverLogsThePlayerIn(AuthenticationSide side, int nextState, bool isBuiltByPlugin)
    {
        var handshake = isBuiltByPlugin ? StandIn.Create<IMinecraftServerboundPacket>((_, _) => null) : null;
        Phase? serverPhase = null;
        var events = StandIn.Create<IEventService>((_, arguments) =>
        {
            if (arguments[0] is PhaseChangedEvent { Side: Side.Server } phaseChanged)
                serverPhase = phaseChanged.Phase;

            return isBuiltByPlugin && arguments[0] is HandshakeBuildEvent ? ValueTask.FromResult<HandshakeBuildEventResult?>(new HandshakeBuildEventResult(handshake, ServerAddress: null, nextState)) : null;
        });

        var service = new LoginStartOnlyAuthenticationService(events);
        var player = CreatePlayer(events, isFallbackBuilder: false);
        player.Profile = new GameProfile("Notch");

        Assert.Equal(AuthenticationResult.Authenticated, await AuthenticateAsync(service, player, side));
        Assert.Same(handshake, service.Handshake);
        Assert.Equal(nextState, service.HandshakeNextState);
        Assert.Equal(Phase.Login, serverPhase);
    }

    [Theory]
    [InlineData(true, false, false)] // Another plugin handles the version of the player
    [InlineData(true, true, true)] // The plugin that handled the version was unloaded since
    [InlineData(false, true, true)] // No plugin handles the version
    public async Task PlayerThisProtocolDoesNotHandleIsLeftAlone(bool isMinecraft, bool isFallbackBuilder, bool isVersionSupported)
    {
        var events = StandIn.Create<IEventService>((_, _) => null);
        var service = new LoginStartOnlyAuthenticationService(events) { IsVersionSupported = isVersionSupported };
        var player = isMinecraft ? CreatePlayer(events, isFallbackBuilder) : StandIn.Create<IPlayer>((_, _) => null);

        // The player's own bytes are the login then, so nothing is left to do for a server that logs it in
        Assert.Equal(AuthenticationResult.Authenticated, await AuthenticateAsync(service, player, AuthenticationSide.Server));
        Assert.Null(await AuthenticateAsync(service, player, AuthenticationSide.Proxy));
        Assert.Null(service.HandshakeNextState);
    }

    private static MinecraftPlayer CreatePlayer(IEventService events, bool isFallbackBuilder)
    {
        var channelBuilder = StandIn.Create<IChannelBuilderService>((method, _) => method.Name is "get_IsFallbackBuilder" ? isFallbackBuilder : null);
        var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] switch
        {
            Type type when type == typeof(IEventService) => events,
            Type type when type == typeof(IChannelBuilderService) => channelBuilder,
            Type type when type == typeof(ILoggerFactory) => NullLoggerFactory.Instance,
            _ => null
        });

        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Services" ? services : null);
        return new MinecraftPlayer(new TcpClient(), context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_20_3);
    }

    private static async Task<AuthenticationResult?> AuthenticateAsync(LoginStartOnlyAuthenticationService service, IPlayer player, AuthenticationSide side)
    {
        var server = StandIn.Create<INetworkChannel>((method, _) => method.Name switch
        {
            "get_IsAlive" => true,
            nameof(INetworkChannel.ReadMessageAsync) => ValueTask.FromResult<INetworkMessage>(StandIn.Create<IMinecraftClientboundPacket>((_, _) => null)),
            _ => null
        });

        var link = StandIn.Create<ILink>((method, _) => method.Name switch
        {
            "get_Player" => player,
            "get_ServerChannel" => server,
            _ => null
        });

        var authentication = new AuthenticationStartedEvent(link, player, side);
        await service.OnAuthenticationStarted(authentication, TestContext.Current.CancellationToken);

        return authentication.Result;
    }

    private sealed class LoginStartOnlyAuthenticationService(IEventService events) : AbstractAuthenticationService(
        events,
        StandIn.Create<IPlayerService>((_, _) => null),
        StandIn.Create<IServerService>((_, _) => null),
        StandIn.Create<IConsoleService>((_, _) => null),
        StandIn.Create<IDependencyService>((_, _) => null))
    {
        public bool IsVersionSupported { get; init; } = true;

        public IMinecraftServerboundPacket? Handshake { get; private set; }

        public int? HandshakeNextState { get; private set; }

        public ValueTask<AuthenticationResult> AuthenticateAsync(ILink link)
        {
            return AuthenticatePlayerAsync(link, CancellationToken.None);
        }

        public ValueTask<AuthenticationResult> AuthenticateServerAsync(ILink link)
        {
            return AuthenticateServerAsync(link, AuthenticationResult.Authenticated, new HandshakeBuildEventResult(NextState: 2), CancellationToken.None);
        }

        protected override bool IsSupportedVersion(ProtocolVersion version)
        {
            return IsVersionSupported;
        }

        protected override ValueTask<bool> IsPlayerAuthenticatedAsync(IPlayer player, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(false);
        }

        protected override ValueTask<bool> IsPlayerPlayingAsync(IPlayer player, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(false);
        }

        protected override ValueTask<bool> StartPlayerLoginAsync(ILink link, CancellationToken cancellationToken)
        {
            link.Player.Profile = new GameProfile("Notch");
            return ValueTask.FromResult(true);
        }

        protected override ValueTask FinishPlayerLoginAsync(ILink link, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        protected override ValueTask HandshakeWithServerAsync(ILink link, IMinecraftServerboundPacket? packet, int nextState, CancellationToken cancellationToken)
        {
            Handshake = packet;
            HandshakeNextState = nextState;
            return ValueTask.CompletedTask;
        }

        protected override ValueTask StartServerLoginAsync(ILink link, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        protected override ValueTask<AuthenticationResult> HandleServerPacketAsync(ILink link, IMinecraftClientboundPacket packet, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(AuthenticationResult.Authenticated);
        }

        protected override GameProfile? GetLoginSuccessProfile(INetworkMessage message)
        {
            return null;
        }
    }

    private sealed class ExposedAuthenticationService(IEventService events) : AuthenticationService(
        NullLogger<AuthenticationService>.Instance,
        events,
        StandIn.Create<IPlayerService>((_, _) => null),
        StandIn.Create<IServerService>((_, _) => null),
        StandIn.Create<IConsoleService>((_, _) => null),
        StandIn.Create<IDependencyService>((_, _) => null),
        new CompressionService(NullLogger<CompressionService>.Instance))
    {
        public ValueTask<AuthenticationResult> HandleAsync(ILink link, IMinecraftClientboundPacket packet)
        {
            return HandleServerPacketAsync(link, packet, TestContext.Current.CancellationToken);
        }
    }
}
