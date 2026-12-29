using Void.Minecraft.Components.Text.Transformers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Registries.Transformations.Mappings;

namespace Void.Proxy.Plugins.Common.Network.Packets.Transformations.v1_21_4_to_v1_21_5;

public record JsonDisconnectTransformation1_21_5() : PacketTransformation(ProtocolVersion.MINECRAFT_1_21_4, ProtocolVersion.MINECRAFT_1_21_5)
{
    public override void Upgrade(IMinecraftBinaryPacketWrapper wrapper)
    {
        ComponentJsonTransformers.Passthrough_v1_21_4_to_v1_21_5(wrapper);
    }

    public override void Downgrade(IMinecraftBinaryPacketWrapper wrapper)
    {
        ComponentJsonTransformers.Passthrough_v1_21_5_to_v1_21_4(wrapper);
    }
}
