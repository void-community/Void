using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Void.Minecraft.Links.Extensions;
using Void.Minecraft.Network;
using Void.Minecraft.Players.Extensions;
using Void.Proxy.Api.Crypto;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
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

        // The key pair serves this exchange only, as the server's side of it isn't constant-time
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
        if (message is LoginKeyResponsePacket)
        {
            // The secret is agreed on, not sent
            sharedSecret = [];
            return true;
        }

        if (message is EncryptionResponsePacket encryptionResponse)
        {
            sharedSecret = encryptionResponse.SharedSecret;
            return true;
        }

        sharedSecret = [];
        return false;
    }
}
