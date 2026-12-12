using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Messages.Packets;

namespace Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Clientbound;

/// <summary>
/// The key packet a 26.4 or later server starts the session key exchange with, in place of the Encryption Request.
/// </summary>
public class LoginKeyRequestPacket : IMinecraftClientboundPacket<LoginKeyRequestPacket>
{
    // Vanilla reads keys of up to 256 header bytes and 128 key bytes
    public const int MaximumPublicKeyLength = 256 + 128;

    public required long Salt { get; set; }
    public required string ServerId { get; set; }

    /// <summary>
    /// The server's X25519 public key as an X.509 SubjectPublicKeyInfo.
    /// </summary>
    public required byte[] PublicKey { get; set; }
    public required bool ShouldAuthenticate { get; set; }

    public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        buffer.WriteLong(Salt);
        buffer.WriteString(ServerId);
        buffer.WriteVarInt(PublicKey.Length);
        buffer.Write(PublicKey);
        buffer.WriteBoolean(ShouldAuthenticate);
    }

    public static LoginKeyRequestPacket Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        var salt = buffer.ReadLong();
        var serverId = buffer.ReadString();
        var publicKeyLength = buffer.ReadVarInt();

        if (publicKeyLength is < 0 or > MaximumPublicKeyLength)
            throw new InvalidDataException($"Public key length {publicKeyLength} is not between 0 and {MaximumPublicKeyLength}");

        var publicKey = buffer.Read(publicKeyLength).ToArray();
        var shouldAuthenticate = buffer.ReadBoolean();

        return new LoginKeyRequestPacket
        {
            Salt = salt,
            ServerId = serverId,
            PublicKey = publicKey,
            ShouldAuthenticate = shouldAuthenticate
        };
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
