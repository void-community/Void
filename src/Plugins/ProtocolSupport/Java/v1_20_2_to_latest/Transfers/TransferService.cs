using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Void.Minecraft.Buffers;
using Void.Minecraft.Links.Extensions;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Channels.Extensions;
using Void.Minecraft.Network.Messages.Packets;
using Void.Minecraft.Network.Streams.Packet;
using Void.Minecraft.Players.Extensions;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Authentication;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Extensions;
using Void.Proxy.Api.Servers;
using Void.Proxy.Api.Settings;
using Void.Proxy.Plugins.Common.Events;
using Void.Proxy.Plugins.Common.Extensions;
using Void.Proxy.Plugins.Common.Services;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Extensions;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Clientbound;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Serverbound;

namespace Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Transfers;

/// <summary>
/// Moves players to servers that log them in themselves. A server logs in only a player that connects anew. So a player that has logged in
/// already is transferred to the proxy itself, with a cookie that names the server it then joins. The game comes back as another player, so
/// listeners hand over what they keep about the player with <see cref="PlayerTransferringEvent"/> and <see cref="PlayerTransferredEvent"/>.
/// </summary>
public class TransferService(ISettings settings, TimeProvider timeProvider, IEventService events) : IPluginCommonService
{
    private const string CookieKey = "void:transfer";

    // What follows the host name that a game connects with: a mod loader's marker, or since 26.4 the game's own properties
    private static readonly char[] HostEnd = ['\0', '?'];

    // How long the proxy keeps the server of a player that it transferred
    private static readonly TimeSpan ReturnTimeout = TimeSpan.FromSeconds(30);

    // The address each player connected to the proxy with, which its game connects to anew
    private readonly ConditionalWeakTable<IPlayer, IServer> _addresses = [];

    // The players that are transferred, by the cookie each one got: its server, and what listeners keep of it
    private readonly ConcurrentDictionary<Guid, Transfer> _transfers = [];

    [Subscribe(PostOrder.First)]
    public async ValueTask OnPlayerSearchServer(PlayerSearchServerEvent @event, CancellationToken cancellationToken)
    {
        if (!@event.Player.IsMinecraft || @event.Player.ProtocolVersion < ProtocolVersion.MINECRAFT_1_20_5 || @event.Player.Phase is not Phase.Login)
            return;

        if (@event.ConnectedWith is { } address)
            _addresses.AddOrUpdate(@event.Player, address);

        var now = timeProvider.GetUtcNow();

        // Players that never came back
        foreach (var expired in _transfers.Where(transfer => transfer.Value.Expires <= now))
            _transfers.TryRemove(expired);

        // Nobody is transferred, so this player comes on its own
        if (_transfers.IsEmpty)
            return;

        var channel = await @event.Player.GetChannelAsync(cancellationToken);
        await channel.SendPacketAsync(new CookieRequestPacket { Key = CookieKey }, cancellationToken);

        var message = await channel.ReceivePacketAsync<IMinecraftServerboundPacket>(cancellationToken);

        // The game sends its Login Start by itself, and its answer once it has read the question, so either comes first. A Login Start
        // that the proxy has read goes back to where it came from, and whoever logs the player in reads it there.
        if (message is LoginStartPacket loginStart)
        {
            message = await channel.ReceivePacketAsync<CookieResponsePacket>(cancellationToken);
            channel.PrependBuffer(Frame(channel, loginStart));
        }

        if (message is not CookieResponsePacket cookie)
            throw new InvalidOperationException($"Received {message} packet is not {typeof(CookieResponsePacket)} packet");

        if (cookie.Payload is not { Length: 16 } payload || !_transfers.TryRemove(new Guid(payload), out var transfer))
            return;

        @event.Result = transfer.Server;
        await events.ThrowAsync(new PlayerTransferredEvent(@event.Player, transfer.State), cancellationToken);
    }

    [Subscribe(PostOrder.First)]
    public async ValueTask OnAuthenticationStarted(AuthenticationStartedEvent @event, CancellationToken cancellationToken)
    {
        // The address is noted only of a player whose game can be transferred. One that has just connected logs in over the link.
        if (@event.Side is not AuthenticationSide.Server || !_addresses.TryGetValue(@event.Player, out var address) || !await @event.Player.IsConfiguringAsync(cancellationToken))
            return;

        var transferring = new PlayerTransferringEvent(@event.Player, []);
        await events.ThrowAsync(transferring, cancellationToken);

        // The cookie alone says which server the player joins when it comes back, so nobody else may guess it
        var cookie = new Guid(RandomNumberGenerator.GetBytes(16));
        _transfers[cookie] = new Transfer(@event.Link.Server, [.. transferring.State], timeProvider.GetUtcNow() + ReturnTimeout);

        await @event.Link.SendPacketAsync(new StoreCookiePacket { Key = CookieKey, Payload = cookie.ToByteArray() }, cancellationToken);
        await @event.Link.SendPacketAsync(new TransferPacket { Host = address.Host.Split(HostEnd)[0], Port = address.Port }, cancellationToken);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.KickTimeout);

        try
        {
            // Closing a connection that the player still sends to resets it, and the player may then miss the transfer. Its game closes the
            // connection once it has read the transfer.
            while (@event.Link.PlayerChannel.IsAlive)
                (await @event.Link.PlayerChannel.ReadMessageAsync(timeout.Token)).Dispose();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The game didn't follow the transfer in time
        }
        finally
        {
            @event.Link.PlayerChannel.Close();
        }

        // The player has left this connection, so it joins no server over it
        throw new StreamClosedException();
    }

    /// <summary>
    /// Writes a Login Start as its game sends it, before anything compresses or encrypts the connection: its length, its ID and its fields.
    /// </summary>
    private static byte[] Frame(INetworkChannel channel, LoginStartPacket loginStart)
    {
        var registries = channel.Get<IMinecraftPacketMessageStream>().Registries;

        if (!registries.PacketIdSystem.Read.TryGetPacketId(loginStart, out var id))
            throw new InvalidOperationException($"{loginStart} is not registered for reading");

        using var packet = new MemoryStream();
        var buffer = new MinecraftBuffer(packet);
        buffer.WriteVarInt(id);
        loginStart.Encode(ref buffer, registries.ProtocolVersion);

        using var frame = new MemoryStream();
        buffer = new MinecraftBuffer(frame);
        buffer.WriteVarInt((int)packet.Length);
        packet.WriteTo(frame);

        return frame.ToArray();
    }

    private sealed record Transfer(IServer Server, IReadOnlyList<object> State, DateTimeOffset Expires);
}
