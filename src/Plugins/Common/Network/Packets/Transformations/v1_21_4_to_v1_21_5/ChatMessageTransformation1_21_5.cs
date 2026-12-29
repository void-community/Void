using Void.Minecraft.Components.Text.Transformers;
using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.Serializers.Json;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Registries.Transformations.Mappings;
using Void.Minecraft.Network.Registries.Transformations.Properties;

namespace Void.Proxy.Plugins.Common.Network.Packets.Transformations.v1_21_4_to_v1_21_5;

/// <summary>
/// Games only have this packet up to 1.18.2, but components are read and written with the click and hover events of 1.21.5.
/// </summary>
public record ChatMessageTransformation1_21_5() : PacketTransformation(ProtocolVersion.MINECRAFT_1_21_4, ProtocolVersion.MINECRAFT_1_21_5)
{
    public override void Upgrade(IMinecraftBinaryPacketWrapper wrapper)
    {
        Passthrough(wrapper, ComponentNbtTransformers.Upgrade_v1_21_4_to_v1_21_5);
    }

    public override void Downgrade(IMinecraftBinaryPacketWrapper wrapper)
    {
        Passthrough(wrapper, ComponentNbtTransformers.Downgrade_v1_21_5_to_v1_21_4);
    }

    private static void Passthrough(IMinecraftBinaryPacketWrapper wrapper, Func<NbtTag, NbtTag> transform)
    {
        var tag = transform(NbtJsonSerializer.Deserialize(wrapper.Read<StringProperty>().AsPrimitive));

        wrapper.Write(StringProperty.FromJsonNode(NbtJsonSerializer.Serialize(tag)));
        wrapper.Passthrough<ByteProperty>();
        wrapper.Passthrough<UuidProperty>();
    }
}
