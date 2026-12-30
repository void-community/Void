using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Void.Minecraft.Buffers.Exceptions;
using Void.Minecraft.Network.Streams.Packet;
using Void.Minecraft.Links.Extensions;
using Void.Minecraft.Mojang;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Definitions;
using Void.Minecraft.Network.Messages.Binary;
using Void.Minecraft.Network.Messages.Packets;
using Void.Minecraft.Players.Extensions;
using Void.Minecraft.Profiles;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Console.Extensions;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Authentication;
using Void.Proxy.Api.Events.Links;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Events.Proxy;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Extensions;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Servers;
using Void.Proxy.Plugins.Common.Events;
using Void.Proxy.Plugins.Common.Extensions;
using Void.Proxy.Plugins.Common.Mojang;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;

namespace Void.Proxy.Plugins.Common.Services.Authentication;

public abstract class AbstractAuthenticationService(IEventService events, IPlayerService players, IServerService servers, IConsoleService console, IDependencyService dependencies) : IPluginCommonService
{
    public static readonly Option<string[]> OverridesOption = new("--override", "-o") { Description = "Register an additional server override to redirect players based on hostname they are connecting with.\nExample:\n--ignore-file-servers\n--server 127.0.0.1:25565\n--override vanilla.example.org=args-server-1\nIf you configured server in file:\n--override vanilla.example.org=lobby" };

    [Subscribe]
    public void OnProxyStarting(ProxyStartingEvent _)
    {
        dependencies.Register(services => services.AddSingleton<IMojangService, MojangService>());

        OverridesOption.Validators.Add(result =>
        {
            foreach (var option in result.GetValueOrDefault<string[]>())
            {
                var parts = option.Split('=');

                if (parts.Length is 2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]))
                    continue;

                result.AddError($"Override \"{option}\" must be in the format <hostname>=<server-name>.");
                return;
            }
        });

        dependencies.Register(services => services.AddCommandLineOption(OverridesOption));
    }

    [Subscribe]
    public async ValueTask OnPlayerConnected(PlayerConnectedEvent @event, CancellationToken cancellationToken)
    {
        if (!@event.Player.IsMinecraft)
            return;

        if (!IsSupportedVersion(@event.Player.ProtocolVersion))
            return;

        var channel = await @event.Player.GetChannelAsync(cancellationToken);

        var handshake = await channel.ReceivePacketAsync<HandshakePacket>(cancellationToken);
        await events.ThrowAsync(new MessageReceivedEvent(Side.Client, Side.Client, Side.Proxy, Direction.Serverbound, handshake, Link: null!, @event.Player), cancellationToken);

        // Player is anonymous
        @event.Result = handshake.IsStatusQuery;
        @event.ConnectedWith = new RuntimeServer(nameof(@event.ConnectedWith), handshake.ServerAddress, handshake.ServerPort);
    }

    [Subscribe]
    public async ValueTask OnPlayerSearchServer(PlayerSearchServerEvent @event, CancellationToken cancellationToken)
    {
        if (!@event.Player.IsMinecraft)
            return;

        if (!IsSupportedVersion(@event.Player.ProtocolVersion))
            return;

        if (@event.Result is not null)
            return;

        var serverOverrides = servers.All.Where(server => !string.IsNullOrWhiteSpace(server.Override)).Select(server => $"{server.Override}={server.Name}");
        var optionOverrides = console.GetOptionValue(OverridesOption) ?? [];

        foreach (var value in serverOverrides.Concat(optionOverrides))
        {
            var parts = value.Split("=");

            if (parts.Length is not 2)
                continue;

            var overrideName = parts[0];
            var serverName = parts[1];

            if (!string.Equals(@event.ConnectedWith?.Host, overrideName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!servers.TryGetByName(serverName, out var server))
            {
                @event.Player.Logger.LogWarning("Failed to find server {Server} from redirection override name {Name}", serverName, overrideName);
                continue;
            }

            @event.Result = server;
            @event.Player.Logger.LogTrace("Server overridden to {Server}", server.Name);
            break;
        }
    }

    [Subscribe]
    public async ValueTask OnAuthenticationStarting(AuthenticationStartingEvent @event, CancellationToken cancellationToken)
    {
        if (!@event.Player.IsMinecraft)
            return;

        if (!IsSupportedVersion(@event.Player.ProtocolVersion))
            return;

        if (!await @event.Player.IsProtocolSupportedAsync(cancellationToken))
        {
            @event.Result = AuthenticationSide.Server;
            return;
        }

        @event.Result = AuthenticationSide.Proxy;

        if (!await IsPlayerAuthenticatedAsync(@event.Player, cancellationToken))
            return;

        if (await IsPlayerPlayingAsync(@event.Player, cancellationToken))
            await FinishPlayingAsync(@event.Link, cancellationToken);
    }

    [Subscribe]
    public async ValueTask OnLinkStarted(LinkStartedEvent @event, CancellationToken cancellationToken)
    {
        if (!@event.Player.IsMinecraft)
            return;

        if (!IsSupportedVersion(@event.Player.ProtocolVersion))
            return;

        if (!@event.IsFirstLink || !@event.IsAnonymous)
            return;

        await @event.Link.SendPacketAsync(new HandshakePacket { NextState = 1, ProtocolVersion = @event.Player.ProtocolVersion.Value, ServerAddress = @event.Link.Server.Host, ServerPort = (ushort)@event.Link.Server.Port }, cancellationToken);
        await @event.Player.SetPhaseAsync(@event.Link, Side.Server, Phase.Status, @event.Link.ServerChannel, cancellationToken);
    }

    [Subscribe]
    public async ValueTask OnPlayerKickEvent(PlayerKickEvent @event, CancellationToken cancellationToken)
    {
        if (!@event.Player.IsMinecraft)
            return;

        if (!IsSupportedVersion(@event.Player.ProtocolVersion))
            return;

        if (@event.Player.Phase is not Phase.Handshake)
            return;

        var channel = await @event.Player.GetChannelAsync(cancellationToken);

        if (channel.IsPausedRead)
            channel.Resume(Operation.Read);

        // The reason can't always be sent. The player's handshake may already be read, as the search for its protocol reads it. Or the
        // player's channel may not read handshakes at all. In both cases the player is closed without a reason.
        if (!channel.TryGet<IMinecraftPacketMessageStream>(out var stream) || !stream.Registries.PacketIdSystem.Contains<HandshakePacket>())
            return;

        HandshakePacket handshake;

        try
        {
            handshake = await channel.ReceivePacketAsync<HandshakePacket>(cancellationToken);
        }
        catch (EndOfBufferException)
        {
            return;
        }

        if (!handshake.IsStatusQuery)
            await @event.Player.SetPhaseAsync(link: null, Side.Client, Phase.Login, await @event.Player.GetChannelAsync(cancellationToken), cancellationToken);
    }

    [Subscribe]
    public async ValueTask OnAuthenticationStarted(AuthenticationStartedEvent @event, CancellationToken cancellationToken)
    {
        var canLogin = @event.Player.IsMinecraft && IsSupportedVersion(@event.Player.ProtocolVersion) && await @event.Player.IsProtocolSupportedAsync(cancellationToken);

        if (@event.Side is AuthenticationSide.Server)
        {
            // The proxy has read the player's handshake already, while the rest of the login passes through the link
            if (canLogin)
                await StartServerHandshakeAsync(@event.Link, await BuildHandshakeAsync(@event.Link, cancellationToken), cancellationToken);

            @event.Result = AuthenticationResult.Authenticated;
            return;
        }

        if (!canLogin)
            return;

        var playerAuthenticationResult = await AuthenticatePlayerAsync(@event.Link, cancellationToken);
        var serverAuthenticationResult = playerAuthenticationResult;
        var handshakeBuildEventResult = new HandshakeBuildEventResult(NextState: 2);

        if (playerAuthenticationResult.IsAuthenticated)
        {
            handshakeBuildEventResult = await BuildHandshakeAsync(@event.Link, cancellationToken);
            serverAuthenticationResult = await AuthenticateServerAsync(@event.Link, playerAuthenticationResult, handshakeBuildEventResult, cancellationToken);
        }

        if (serverAuthenticationResult.IsAuthenticated)
        {
            if (playerAuthenticationResult != AuthenticationResult.AlreadyAuthenticated)
                await FinishPlayerLoginAsync(@event.Link, cancellationToken);

            if (!await FinishServerAuthenticationAsync(@event.Link, playerAuthenticationResult, handshakeBuildEventResult, cancellationToken))
                serverAuthenticationResult = AuthenticationResult.NotAuthenticatedServer;
        }

        @event.Result = serverAuthenticationResult;
    }

    /// <summary>
    /// Gives a player that a server logs in itself the profile that the server answers with, which the proxy reads only when a listener gave
    /// it the server's private key. Until the server answers, nobody has verified what the player's game says of itself.
    /// </summary>
    [Subscribe]
    public void OnMessageSent(MessageSentEvent @event)
    {
        if (!@event.Player.IsMinecraft)
            return;

        if (!IsSupportedVersion(@event.Player.ProtocolVersion))
            return;

        // What the proxy sends by itself belongs to a login that it does itself, where the player has its profile already
        if (@event.Origin is not Side.Server)
            return;

        if (GetLoginSuccessProfile(@event.Message) is { } profile)
            @event.Player.Profile = profile;
    }

    private async ValueTask<HandshakeBuildEventResult> BuildHandshakeAsync(ILink link, CancellationToken cancellationToken)
    {
        return await events.ThrowWithResultAsync(new HandshakeBuildEvent(link.Player, link), cancellationToken) ?? new(NextState: 2);
    }

    private async ValueTask StartServerHandshakeAsync(ILink link, HandshakeBuildEventResult handshakeBuildEventResult, CancellationToken cancellationToken)
    {
        await HandshakeWithServerAsync(link, handshakeBuildEventResult.Packet, handshakeBuildEventResult.NextState, cancellationToken);

        switch (handshakeBuildEventResult)
        {
            case { NextState: 2 or 3 }:
                await link.Player.SetPhaseAsync(link, Side.Server, Phase.Login, link.ServerChannel, cancellationToken);
                break;
        }
    }

    protected bool IsAlreadyOnline(string username)
    {
        return players.All.Any(player => player.IsMinecraft && player.Profile?.Username == username);
    }

    protected async ValueTask<AuthenticationResult> AuthenticatePlayerAsync(ILink link, CancellationToken cancellationToken)
    {
        if (await IsPlayerAuthenticatedAsync(link.Player, cancellationToken))
            return AuthenticationResult.AlreadyAuthenticated;

        // A player whose server failed before Login Success has logged in to the proxy already, and won't send Login Start again.
        if (link.Player.Profile is not null)
            return AuthenticationResult.Authenticated;

        if (!await StartPlayerLoginAsync(link, cancellationToken))
            return AuthenticationResult.NotAuthenticatedPlayer with { Message = "You are already online on this proxy." };

        try
        {
            if (!await events.ThrowWithResultAsync(new PlayerVerifyingEncryptionEvent(link.Player, link), cancellationToken))
                return AuthenticationResult.NotAuthenticatedPlayer with { Message = "Your encryption cannot be verified." };

            if (!await VerifyMojangProfile(link.Player, cancellationToken))
                return AuthenticationResult.NotAuthenticatedPlayer with { Message = "Mojang session server rejected your session." };
        }
        catch (StreamException)
        {
            // Login Start gave the player its profile, so a player that stopped logging in leaves rather than counting as logged in on the next server
            link.PlayerChannel.Close();
            throw;
        }

        await events.ThrowAsync(new PlayerVerifiedEncryptionEvent(link.Player, link), cancellationToken);

        return AuthenticationResult.Authenticated;
    }

    protected async ValueTask<AuthenticationResult> AuthenticateServerAsync(ILink link, AuthenticationResult authenticationResult, HandshakeBuildEventResult handshakeBuildEventResult, CancellationToken cancellationToken)
    {
        if (!link.Player.IsMinecraft)
            return AuthenticationResult.Authenticated;

        // Server channel might be closed very early, skip authentication, ILink should stop itself as soon as it executes
        if (!link.ServerChannel.IsAlive)
            return AuthenticationResult.Authenticated;

        if (link.Player.Profile is null)
            throw new InvalidOperationException("Player should be authenticated before Server");

        await StartServerHandshakeAsync(link, handshakeBuildEventResult, cancellationToken);
        await StartServerLoginAsync(link, cancellationToken);

        while (!cancellationToken.IsCancellationRequested)
        {
            var packet = await link.ReceiveCancellablePacketAsync<IMinecraftClientboundPacket>(cancellationToken);

            if (packet is null)
                continue;

            if (packet is IMinecraftBinaryMessage message)
            {
                // The server sent something no login reads, such as a packet of another phase after it broke down, which the player couldn't read
                // either. The server is dropped as if it had closed the connection, so the player joins another server instead.
                message.Dispose();
                link.ServerChannel.Close();
                throw new StreamClosedException();
            }

            var result = await HandleServerPacketAsync(link, packet, cancellationToken);

            if (result == AuthenticationResult.NoResult)
                continue;
            else if (result == AuthenticationResult.Authenticated)
                break;
            else
                return AuthenticationResult.NotAuthenticatedServer with { Message = "Disconnected by server." };
        }

        return AuthenticationResult.Authenticated;
    }

    protected virtual ValueTask FinishPlayingAsync(ILink link, CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }

    protected virtual ValueTask<bool> FinishServerAuthenticationAsync(ILink link, AuthenticationResult authenticationResult, HandshakeBuildEventResult handshakeBuildEventResult, CancellationToken cancellationToken)
    {
        return ValueTask.FromResult(true);
    }

    /// <summary>
    /// Waits for the Join Game of the server the player joins, forwarding what the server sends the player before it. Forge before 1.13
    /// handshakes with Plugin Message packets after Login Success, and Quilt syncs its registries with those and Ping packets. Both send Join
    /// Game only once the player has answered them, so the player's Plugin Messages and Pongs reach the server meanwhile.
    /// </summary>
    /// <returns>The server's Join Game, or <see langword="null" /> when the server disconnected the player instead, which kicks the player with the server's reason.</returns>
    protected async ValueTask<JoinGamePacket?> ReceiveJoinGameAsync(ILink link, CancellationToken cancellationToken)
    {
        using var relayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var serverPlaying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var relay = RelayPlayerAnswersAsync(link, serverPlaying.Task, relayCancellation, cancellationToken);

        IMinecraftClientboundPacket? packet;

        try
        {
            // Packets the proxy handles itself, such as Keep Alives it answers, are canceled
            while ((packet = await ReceiveServerPacketAsync()) is not (JoinGamePacket or DisconnectPacket))
            {
                // The server reads the player's packets as play ones only from its first packet after Login Success
                serverPlaying.TrySetResult();

                if (packet is not null)
                    await link.SendPacketAsync(packet, cancellationToken);
            }
        }
        finally
        {
            await relayCancellation.CancelAsync();
            await relay;
        }

        if (packet is DisconnectPacket disconnectPacket)
        {
            link.Player.Logger.LogInformation("Player {Player} cannot join {Server}: {Reason}", link.Player, link.Server, disconnectPacket.Reason);

            // As when the server disconnects the player during login, the player leaves with its reason, also because a Forge handshake the
            // player has started can't continue on another server
            await link.Player.KickAsync(disconnectPacket.Reason, cancellationToken);
            return null;
        }

        return (JoinGamePacket)packet;


        async ValueTask<IMinecraftClientboundPacket?> ReceiveServerPacketAsync()
        {
            // Forge servers send nothing while the player applies their data, which large modpacks take a while for, so only a packet that has
            // begun can time out
            var message = await link.ServerChannel.ReadMessageAsync(relayCancellation.Token, cancellationToken);

            if (message is not IMinecraftClientboundPacket serverPacket)
                throw new InvalidOperationException($"Received {message} packet is not {typeof(IMinecraftClientboundPacket)} packet");

            var cancelled = await events.ThrowWithResultAsync(new MessageReceivedEvent(Side.Server, Side.Server, Side.Proxy, Direction.Clientbound, serverPacket, link, link.Player), cancellationToken);
            return cancelled ? null : serverPacket;
        }
    }

    private async Task RelayPlayerAnswersAsync(ILink link, Task serverPlaying, CancellationTokenSource relayCancellation, CancellationToken cancellationToken)
    {
        var pluginMessageId = PacketIdDefinitions.ServerboundPlayPluginMessage.Last(mapping => mapping.ProtocolVersion <= link.Player.ProtocolVersion).Id;
        var pongId = PacketIdDefinitions.ServerboundPlayPong.LastOrDefault(mapping => mapping.ProtocolVersion <= link.Player.ProtocolVersion)?.Id;

        try
        {
            while (await ReadPlayerMessageAsync() is { } message)
            {
                using (message)
                {
                    // Anything the player sends before the server starts talking, and anything but plugin messages and pongs before Join Game,
                    // belongs to the world it is leaving, such as messages of its mods while it switches servers
                    if (!serverPlaying.IsCompleted || message is not IMinecraftBinaryMessage { Id: var id } answer || (id != pluginMessageId && id != pongId))
                    {
                        link.Player.Logger.LogTrace("Dropping {Message} that player {Player} sent before joining {Server}", message, link.Player, link.Server);
                        continue;
                    }

                    if (await events.ThrowWithResultAsync(new MessageReceivedEvent(Side.Client, Side.Client, Side.Proxy, Direction.Serverbound, message, link, link.Player), cancellationToken))
                        continue;

                    await link.SendPacketAsync(Side.Server, answer, cancellationToken);
                }
            }
        }
        finally
        {
            // Without the player's answers the server never sends Join Game, so a relay that failed stops waiting for it
            await relayCancellation.CancelAsync();
        }

        async ValueTask<INetworkMessage?> ReadPlayerMessageAsync()
        {
            try
            {
                return await link.PlayerChannel.ReadMessageAsync(relayCancellation.Token, cancellationToken);
            }
            catch (OperationCanceledException) when (relayCancellation.IsCancellationRequested)
            {
                return null;
            }
        }
    }


    protected static async ValueTask<bool> VerifyMojangProfile(IPlayer player, CancellationToken cancellationToken)
    {
        if (!player.IsMinecraft)
            return false;

        var mojang = player.Context.Services.GetRequiredService<IMojangService>();

        if (await mojang.VerifyAsync(player, cancellationToken) is not { } onlineProfile)
            return false;

        player.Profile = onlineProfile;
        return true;
    }

    protected abstract bool IsSupportedVersion(ProtocolVersion version);

    protected abstract ValueTask<bool> IsPlayerAuthenticatedAsync(IPlayer player, CancellationToken cancellationToken);

    protected abstract ValueTask<bool> IsPlayerPlayingAsync(IPlayer player, CancellationToken cancellationToken);

    protected abstract ValueTask<bool> StartPlayerLoginAsync(ILink link, CancellationToken cancellationToken);

    protected abstract ValueTask FinishPlayerLoginAsync(ILink link, CancellationToken cancellationToken);

    protected abstract ValueTask HandshakeWithServerAsync(ILink link, IMinecraftServerboundPacket? packet, int nextState, CancellationToken cancellationToken);

    protected abstract ValueTask StartServerLoginAsync(ILink link, CancellationToken cancellationToken);

    protected abstract ValueTask<AuthenticationResult> HandleServerPacketAsync(ILink link, IMinecraftClientboundPacket packet, CancellationToken cancellationToken);

    /// <returns>The profile of a Login Success packet, or <see langword="null" /> for any other message.</returns>
    protected abstract GameProfile? GetLoginSuccessProfile(INetworkMessage message);
}
