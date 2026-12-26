using Void.Minecraft.Components.Text.Transformers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Registries.Transformations.Mappings;

namespace Void.Proxy.Plugins.Common.Network.Packets.Transformations.v1_15_2_to_v1_16;

public record JsonDisconnectTransformation1_16() : PacketTransformation(ProtocolVersion.MINECRAFT_1_15_2, ProtocolVersion.MINECRAFT_1_16)
{
    public override void Upgrade(IMinecraftBinaryPacketWrapper wrapper)
    {
        ComponentJsonTransformers.Passthrough_v1_15_2_to_v1_16(wrapper);
    }

    public override void Downgrade(IMinecraftBinaryPacketWrapper wrapper)
    {
        ComponentJsonTransformers.Passthrough_v1_16_to_v1_15_2(wrapper);
    }
}
