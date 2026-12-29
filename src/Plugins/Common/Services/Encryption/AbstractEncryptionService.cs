using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
using Void.Proxy.Api.Players.Extensions;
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

        // The secret of 26.4 and later is agreed on with keys the server makes anew, so no key of the server can read the connection.
        var privateKey = sharedSecret.Length is 0 ? null : await events.ThrowWithResultAsync(new SearchServerPrivateKeyEvent(@event.Link.Server), cancellationToken);

        if (privateKey is null)
        {
            @event.Link.ServerChannel.Remove<MinecraftPacketMessageStream>();
            @event.Link.PlayerChannel.Remove<MinecraftPacketMessageStream>();

            @event.Link.ServerChannel.Add<TransparentMessageStream>();
            @event.Link.PlayerChannel.Add<TransparentMessageStream>();
        }
        else
        {
            if (Decrypt(privateKey, sharedSecret) is not { } secret)
            {
                // Can also be the key of another server
                @event.Player.Context.Logger.LogWarning("Encryption secret of player {Player} cannot be decrypted with the private key of server {Server}", @event.Player, @event.Link.Server);
                await @event.Player.KickAsync("Your encryption cannot be verified.", cancellationToken);

                // A server that accepted the secret encrypts from now on, which the proxy can't read
                @event.Link.ServerChannel.Close();
                return;
            }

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

        byte[] sharedSecret;

        try
        {
            if (!VerifyToken(player, tokens.Get(TokenType.VerifyToken).Span, response.VerifyToken, response.Salt))
                return false; // invalid verify token

            sharedSecret = crypto.Instance.Decrypt(response.SharedSecret, RSAEncryptionPadding.Pkcs1);
        }
        catch (CryptographicException)
        {
            return false; // not encrypted with the proxy's key
        }

        if (sharedSecret.Length is not 16)
            return false; // not a key for AES-128

        tokens.Store(TokenType.SharedSecret, sharedSecret);

        link.PlayerChannel.AddBefore<MinecraftPacketMessageStream, AesCfb8BufferedStream>(new AesCfb8BufferedStream(sharedSecret));
        return true;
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

    private static byte[]? Decrypt(byte[] key, byte[] data)
    {
        using var rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(key, out _);

        try
        {
            var secret = rsa.Decrypt(data, RSAEncryptionPadding.Pkcs1);
            return secret.Length is 16 ? secret : null; // AES-128
        }
        catch (CryptographicException)
        {
            return null; // not encrypted with this key
        }
    }

    protected abstract ValueTask SendEncryptionRequestAsync(ILink link, EncryptionRequest request, CancellationToken cancellationToken);

    protected abstract ValueTask<EncryptionResponse> ReceiveEncryptionResponseAsync(ILink link, CancellationToken cancellationToken);

    protected abstract bool IsEncryptionResponsePacket(INetworkMessage message, out byte[] sharedSecret);

    protected abstract bool IsSupportedVersion(ProtocolVersion version);
}
