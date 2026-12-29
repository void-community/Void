using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Void.Minecraft.Links.Extensions;
using Void.Minecraft.Network;
using Void.Minecraft.Players.Extensions;
using Void.Proxy.Api.Crypto;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Settings;
using Void.Proxy.Plugins.Common.Crypto;
using Void.Proxy.Plugins.Common.Extensions;
using Void.Proxy.Plugins.Common.Network.Streams.Encryption;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Void.Proxy.Plugins.Common.Services.Encryption;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Clientbound;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Serverbound;

namespace Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Encryption;

public class EncryptionService(IEventService events, ICryptoService crypto, ISettings settings) : AbstractEncryptionService(events, crypto, settings)
{
    // How far a 26.4 or later player and a server that logs it in itself have agreed on their keys, by the link they do it over
    private readonly ConditionalWeakTable<ILink, KeyExchange> _keyExchanges = [];

    /// <summary>
    /// Notes what a 26.4 or later player and a server that logs it in itself agree on their keys with, before the other of them gets it and
    /// can answer. A player that the proxy logs in itself leaves its name here, which nothing reads and which goes with its link.
    /// </summary>
    [Subscribe(PostOrder.First)]
    public void OnKeyExchangeMessageReceived(MessageReceivedEvent @event)
    {
        if (!@event.Player.IsMinecraft || @event.Player.ProtocolVersion < ProtocolVersion.MINECRAFT_26_4)
            return;

        switch (@event.Message)
        {
            case LoginStartPacket loginStart:
                _keyExchanges.AddOrUpdate(@event.Link, new KeyExchange(loginStart.Profile.Username));
                break;
            case LoginKeyRequestPacket request when _keyExchanges.TryGetValue(@event.Link, out var exchange):
                exchange.Request = request;
                break;
        }
    }

    /// <summary>
    /// Reads what a 26.4 or later player and a server that logs it in itself send once they have agreed on their keys, when a listener gives
    /// the private key the server agreed with. Both start encrypting once the player has confirmed that it will.
    /// </summary>
    [Subscribe(PostOrder.First)]
    public async ValueTask OnKeyExchangeMessageSent(MessageSentEvent @event, CancellationToken cancellationToken)
    {
        if (!@event.Player.IsMinecraft || @event.Player.ProtocolVersion < ProtocolVersion.MINECRAFT_26_4)
            return;

        switch (@event.Message)
        {
            case LoginKeyResponsePacket response:
            {
                if (_keyExchanges.TryGetValue(@event.Link, out var exchange) && exchange.Request is { } request && await SearchServerPrivateKeyAsync(@event.Link, cancellationToken) is { } privateKeyInfo)
                {
                    exchange.Keys = DeriveKeys(privateKeyInfo, exchange.Username, request, response, @event.Player.ProtocolVersion);

                    // A server makes its key pair anew from time to time, so a key that was read earlier may not be the one it agreed with,
                    // and a player may answer with what no keys follow from
                    if (exchange.Keys is null)
                        @event.Player.Logger.LogWarning("The keys {Player} and {Server} agreed on don't follow from the private key given for the server, so what they send is passed on unread", @event.Player, @event.Link.Server);
                }

                if (exchange?.Keys is null)
                {
                    _keyExchanges.Remove(@event.Link);
                    PassOnUnread(@event.Link);
                }

                break;
            }
            case OptionsAppliedPacket when _keyExchanges.TryGetValue(@event.Link, out var exchange) && exchange.Keys is { } keys:
                _keyExchanges.Remove(@event.Link);
                @event.Link.PlayerChannel.AddBefore<MinecraftPacketMessageStream, AesCfb8BufferedStream>(new AesCfb8BufferedStream(keys.ClientToServerKey, keys.ClientToServerIv, keys.ServerToClientKey, keys.ServerToClientIv));
                @event.Link.ServerChannel.AddBefore<MinecraftPacketMessageStream, AesCfb8BufferedStream>(new AesCfb8BufferedStream(keys.ServerToClientKey, keys.ServerToClientIv, keys.ClientToServerKey, keys.ClientToServerIv));
                break;
        }
    }

    protected override bool IsSupportedVersion(ProtocolVersion protocolVersion)
    {
        return Plugin.SupportedVersions.Contains(protocolVersion);
    }

    protected override async ValueTask SendEncryptionRequestAsync(ILink link, EncryptionRequest request, CancellationToken cancellationToken)
    {
        var encryptionRequest = new EncryptionRequestPacket
        {
            PublicKey = request.PublicKey,
            ServerId = request.ServerId,
            VerifyToken = request.VerifyToken,
            ShouldAuthenticate = request.ShouldAuthenticate
        };

        await link.SendPacketAsync(encryptionRequest, cancellationToken);
    }

    protected override async ValueTask<EncryptionResponse> ReceiveEncryptionResponseAsync(ILink link, CancellationToken cancellationToken)
    {
        var encryptionResponse = await link.ReceivePacketAsync<EncryptionResponsePacket>(cancellationToken);
        return new EncryptionResponse(encryptionResponse.SharedSecret, encryptionResponse.VerifyToken);
    }

    protected override async ValueTask<bool> VerifyEncryptionAsync(IPlayer player, ILink link, CancellationToken cancellationToken)
    {
        if (player.ProtocolVersion < ProtocolVersion.MINECRAFT_26_4)
            return await base.VerifyEncryptionAsync(player, link, cancellationToken);

        if (player.Profile is not { } profile)
            throw new InvalidOperationException("Player should have sent Login Start already");

        // The key pair serves this exchange only
        var privateKey = X25519.GeneratePrivateKey();
        LoginKeyResponsePacket response;
        SessionKeys keys;

        try
        {
            var publicKeyInfo = X25519.ExportSubjectPublicKeyInfo(X25519.GetPublicKey(privateKey));
            var salt = BinaryPrimitives.ReadInt64BigEndian(RandomNumberGenerator.GetBytes(sizeof(long)));

            await link.SendPacketAsync(new LoginKeyRequestPacket
            {
                Salt = salt,
                ServerId = SessionKeyExchange.DefaultServerName,
                PublicKey = publicKeyInfo,
                ShouldAuthenticate = true
            }, cancellationToken);

            response = await link.ReceivePacketAsync<LoginKeyResponsePacket>(cancellationToken);

            if (!X25519.TryImportSubjectPublicKeyInfo(response.PublicKey, out var playerPublicKey))
                return false; // not an X25519 key

            keys = SessionKeyExchange.Derive(privateKey, playerPublicKey, publicKeyInfo, response.PublicKey, SessionKeyExchange.DefaultServerName, profile.Username, player.ProtocolVersion.Value, salt, authenticationRequested: true);
        }
        catch (CryptographicException)
        {
            return false; // a key no secret can be shared with
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKey);
        }

        if (!CryptographicOperations.FixedTimeEquals(keys.IntegrityDigest, response.Signature))
            return false; // the player derived other keys, so something between changed the exchange

        var tokens = player.Context.Services.GetRequiredService<ITokenHolder>();
        tokens.Store(TokenType.SessionServerId, Encoding.UTF8.GetBytes(keys.AuthenticationDigest));

        // Both sides start encrypting once the player has confirmed that it will
        await link.SendPacketAsync(new ApplyOptionsPacket { Options = ConnectionOptions.Encryption }, cancellationToken);
        await link.ReceivePacketAsync<OptionsAppliedPacket>(cancellationToken);

        link.PlayerChannel.AddBefore<MinecraftPacketMessageStream, AesCfb8BufferedStream>(new AesCfb8BufferedStream(keys.ClientToServerKey, keys.ClientToServerIv, keys.ServerToClientKey, keys.ServerToClientIv));
        return true;
    }

    protected override bool IsEncryptionResponsePacket(INetworkMessage message, out byte[] sharedSecret)
    {
        if (message is EncryptionResponsePacket encryptionResponse)
        {
            sharedSecret = encryptionResponse.SharedSecret;
            return true;
        }

        sharedSecret = [];
        return false;
    }

    /// <summary>
    /// Derives the keys a server and a player agreed on, from the server's side of their exchange.
    /// </summary>
    /// <returns>The keys, or <see langword="null" /> when the player proved other keys than the private key gives.</returns>
    private static SessionKeys? DeriveKeys(byte[] privateKeyInfo, string username, LoginKeyRequestPacket request, LoginKeyResponsePacket response, ProtocolVersion protocolVersion)
    {
        if (!X25519.TryImportPrivateKeyInfo(privateKeyInfo, out var privateKey) || !X25519.TryImportSubjectPublicKeyInfo(response.PublicKey, out var playerPublicKey))
            return null;

        try
        {
            var keys = SessionKeyExchange.Derive(privateKey, playerPublicKey, request.PublicKey, response.PublicKey, request.ServerId, username, protocolVersion.Value, request.Salt, request.ShouldAuthenticate);
            return CryptographicOperations.FixedTimeEquals(keys.IntegrityDigest, response.Signature) ? keys : null;
        }
        catch (CryptographicException)
        {
            return null; // a key no secret can be shared with
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKey);
        }
    }

    private sealed class KeyExchange(string username)
    {
        public string Username => username;

        public LoginKeyRequestPacket? Request { get; set; }

        public SessionKeys? Keys { get; set; }
    }
}
