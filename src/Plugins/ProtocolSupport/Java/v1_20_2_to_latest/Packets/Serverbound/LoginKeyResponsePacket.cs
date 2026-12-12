using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Messages.Packets;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Clientbound;

namespace Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Serverbound;

/// <summary>
/// The key packet a 26.4 or later player answers the session key exchange with, in place of the Encryption Response.
/// </summary>
public class LoginKeyResponsePacket : IMinecraftServerboundPacket<LoginKeyResponsePacket>
{
    public const int SignatureLength = 32;

    /// <summary>
    /// The player's X25519 public key as an X.509 SubjectPublicKeyInfo.
    /// </summary>
    public required byte[] PublicKey { get; set; }

    /// <summary>
    /// The integrity digest of the exchange, which has no length prefix.
    /// </summary>
    public required byte[] Signature { get; set; }

    public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        if (Signature.Length is not SignatureLength)
            throw new InvalidDataException($"{nameof(Signature)} must be {SignatureLength} bytes long");

        buffer.WriteVarInt(PublicKey.Length);
        buffer.Write(PublicKey);
        buffer.Write(Signature);
    }

    public static LoginKeyResponsePacket Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        var publicKeyLength = buffer.ReadVarInt();

        if (publicKeyLength is < 0 or > LoginKeyRequestPacket.MaximumPublicKeyLength)
            throw new InvalidDataException($"Public key length {publicKeyLength} is not between 0 and {LoginKeyRequestPacket.MaximumPublicKeyLength}");

        var publicKey = buffer.Read(publicKeyLength).ToArray();
        var signature = buffer.Read(SignatureLength).ToArray();

        return new LoginKeyResponsePacket
        {
            PublicKey = publicKey,
            Signature = signature
        };
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
