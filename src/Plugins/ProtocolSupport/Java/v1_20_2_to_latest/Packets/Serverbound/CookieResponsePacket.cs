using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Messages.Packets;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Clientbound;

namespace Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Serverbound;

/// <summary>
/// The cookie the player's game keeps under the key it was asked for.
/// </summary>
public class CookieResponsePacket : IMinecraftServerboundPacket<CookieResponsePacket>
{
    public required string Key { get; set; }

    /// <summary>
    /// The cookie, or <see langword="null" /> when the game keeps none under the key.
    /// </summary>
    public required byte[]? Payload { get; set; }

    public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        buffer.WriteString(Key);
        buffer.WriteBoolean(Payload is not null);

        if (Payload is null)
            return;

        buffer.WriteVarInt(Payload.Length);
        buffer.Write(Payload);
    }

    public static CookieResponsePacket Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        var key = buffer.ReadString();

        if (!buffer.ReadBoolean())
            return new CookieResponsePacket { Key = key, Payload = null };

        var payloadLength = buffer.ReadVarInt();

        if (payloadLength is < 0 or > StoreCookiePacket.MaximumPayloadLength)
            throw new InvalidDataException($"Cookie length {payloadLength} is not between 0 and {StoreCookiePacket.MaximumPayloadLength}");

        return new CookieResponsePacket { Key = key, Payload = buffer.Read(payloadLength).ToArray() };
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
