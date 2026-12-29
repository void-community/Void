using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Void.Minecraft.Network;
using Void.Minecraft.Players.Extensions;
using Void.Proxy.Api.Crypto;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Encryption;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Settings;
using Void.Proxy.Plugins.Common.Crypto;
using Void.Proxy.Plugins.Common.Events;
using Void.Proxy.Plugins.Common.Network.Streams.Encryption;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Void.Proxy.Plugins.Common.Network.Streams.Transparent;

namespace Void.Proxy.Plugins.Common.Services.Encryption;

public abstract class AbstractEncryptionService(IEventService events, ICryptoService crypto, ISettings settings) : IPluginCommonService
{
    [Subscribe(PostOrder.First)]
    public async ValueTask OnMessageSent(MessageSentEvent @event, CancellationToken cancellationToken)
    {
        if (!@event.Player.IsMinecraft)
            return;

        if (!IsSupportedVersion(@event.Player.ProtocolVersion))
            return;

        if (@event.Origin is Side.Proxy)
            return;

        if (!IsEncryptionResponsePacket(@event.Message, out var sharedSecret))
            return;

        var privateKey = await SearchServerPrivateKeyAsync(@event.Link, cancellationToken);

        if (privateKey is null)
        {
            PassOnUnread(@event.Link);
        }
        else
        {
            var secret = Decrypt(privateKey, sharedSecret);

            @event.Link.PlayerChannel.AddBefore<MinecraftPacketMessageStream, AesCfb8BufferedStream>(new AesCfb8BufferedStream(secret));
            @event.Link.ServerChannel.AddBefore<MinecraftPacketMessageStream, AesCfb8BufferedStream>(new AesCfb8BufferedStream(secret));
        }
    }

    [Subscribe]
    public async ValueTask OnPlayerVerifyingEncryption(PlayerVerifyingEncryptionEvent @event, CancellationToken cancellationToken)
    {
        if (!@event.Player.IsMinecraft)
            return;

        if (!IsSupportedVersion(@event.Player.ProtocolVersion))
            return;

        if (settings.Offline)
        {
            @event.Result = true;
            return;
        }

        @event.Result = await VerifyEncryptionAsync(@event.Player, @event.Link, cancellationToken);
    }

    /// <summary>
    /// Agrees on encryption keys with the player and starts encrypting the player's channel.
    /// </summary>
    /// <returns><see langword="true" /> when the player proved the keys it agreed on.</returns>
    protected virtual async ValueTask<bool> VerifyEncryptionAsync(IPlayer player, ILink link, CancellationToken cancellationToken)
    {
        var tokens = player.Context.Services.GetRequiredService<ITokenHolder>();
        tokens.Store(TokenType.VerifyToken, BitConverter.GetBytes(Random.Shared.Next()));

        var request = new EncryptionRequest(crypto.Instance.ExportSubjectPublicKeyInfo(), tokens.Get(TokenType.VerifyToken).ToArray());
        await SendEncryptionRequestAsync(link, request, cancellationToken);

        var response = await ReceiveEncryptionResponseAsync(link, cancellationToken);

        if (!VerifyToken(player, tokens.Get(TokenType.VerifyToken).Span, response.VerifyToken, response.Salt))
            return false; // invalid verify token

        var sharedSecret = crypto.Instance.Decrypt(response.SharedSecret, RSAEncryptionPadding.Pkcs1);
        tokens.Store(TokenType.SharedSecret, sharedSecret);

        link.PlayerChannel.AddBefore<MinecraftPacketMessageStream, AesCfb8BufferedStream>(new AesCfb8BufferedStream(sharedSecret));
        return true;
    }

    /// <summary>
    /// Asks the listeners for the private key of the server that logs the link's player in itself.
    /// </summary>
    protected async ValueTask<byte[]?> SearchServerPrivateKeyAsync(ILink link, CancellationToken cancellationToken)
    {
        return await events.ThrowWithResultAsync(new SearchServerPrivateKeyEvent(link.Server), cancellationToken);
    }

    /// <summary>
    /// Passes on what the player and the server send from now on without reading it, as they encrypt it with keys the proxy doesn't have.
    /// </summary>
    protected static void PassOnUnread(ILink link)
    {
        link.ServerChannel.Remove<MinecraftPacketMessageStream>();
        link.PlayerChannel.Remove<MinecraftPacketMessageStream>();

        link.ServerChannel.Add<TransparentMessageStream>();
        link.PlayerChannel.Add<TransparentMessageStream>();
    }

    protected bool VerifyToken(IPlayer player, ReadOnlySpan<byte> original, ReadOnlySpan<byte> encrypted, long salt = 0)
    {
        if (!player.IsMinecraft)
            return false;

        if (player.IdentifiedKey is { } identifiedKey)
        {
            Span<byte> saltBytes = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64BigEndian(saltBytes, salt);

            Span<byte> combined = stackalloc byte[original.Length + saltBytes.Length];
            original.CopyTo(combined);
            saltBytes.CopyTo(combined[original.Length..]);

            return identifiedKey.VerifyDataSignature(encrypted, combined);
        }

        return original.SequenceEqual(crypto.Instance.Decrypt(encrypted, RSAEncryptionPadding.Pkcs1));
    }

    protected static byte[] Decrypt(byte[] key, byte[] data)
    {
        using var rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(key, out _);
        return rsa.Decrypt(data, RSAEncryptionPadding.Pkcs1);
    }

    protected abstract ValueTask SendEncryptionRequestAsync(ILink link, EncryptionRequest request, CancellationToken cancellationToken);

    protected abstract ValueTask<EncryptionResponse> ReceiveEncryptionResponseAsync(ILink link, CancellationToken cancellationToken);

    protected abstract bool IsEncryptionResponsePacket(INetworkMessage message, out byte[] sharedSecret);

    protected abstract bool IsSupportedVersion(ProtocolVersion version);
}
