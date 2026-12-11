using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Messages.Packets;

namespace Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Serverbound;

public class OptionsAppliedPacket : IMinecraftServerboundPacket<OptionsAppliedPacket>
{
    public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
    }

    public static OptionsAppliedPacket Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        return new OptionsAppliedPacket();
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
