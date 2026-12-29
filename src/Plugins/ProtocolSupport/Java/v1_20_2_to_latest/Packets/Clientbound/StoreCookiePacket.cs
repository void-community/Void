using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Messages.Packets;

namespace Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Clientbound;

/// <summary>
/// Gives the player's game a cookie to keep under a key. The game keeps its cookies when it is transferred, and loses them when it leaves.
/// </summary>
public class StoreCookiePacket : IMinecraftClientboundPacket<StoreCookiePacket>
{
    // Vanilla reads cookies of up to this many bytes
    public const int MaximumPayloadLength = 5120;

    public required string Key { get; set; }
    public required byte[] Payload { get; set; }

    public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        buffer.WriteString(Key);
        buffer.WriteVarInt(Payload.Length);
        buffer.Write(Payload);
    }

    public static StoreCookiePacket Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        var key = buffer.ReadString();
        var payloadLength = buffer.ReadVarInt();

        if (payloadLength is < 0 or > MaximumPayloadLength)
            throw new InvalidDataException($"Cookie length {payloadLength} is not between 0 and {MaximumPayloadLength}");

        return new StoreCookiePacket { Key = key, Payload = buffer.Read(payloadLength).ToArray() };
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
