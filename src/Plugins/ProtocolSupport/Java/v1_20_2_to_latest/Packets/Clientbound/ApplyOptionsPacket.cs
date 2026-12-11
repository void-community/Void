using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Messages.Packets;

namespace Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Clientbound;

public class ApplyOptionsPacket : IMinecraftClientboundPacket<ApplyOptionsPacket>
{
    public required ConnectionOptions Options { get; set; }

    public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        buffer.WriteUnsignedByte((byte)Options);
    }

    public static ApplyOptionsPacket Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        return new ApplyOptionsPacket { Options = (ConnectionOptions)buffer.ReadUnsignedByte() };
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
