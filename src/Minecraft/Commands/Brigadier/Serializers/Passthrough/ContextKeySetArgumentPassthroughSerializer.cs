using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Commands.Brigadier.ArgumentTypes;
using Void.Minecraft.Network;

namespace Void.Minecraft.Commands.Brigadier.Serializers.Passthrough;

/// <summary>Holds the properties of an argument that is validated against a loot context, such as <c>minecraft:loot_table</c>.</summary>
/// <param name="Serializer">The serializer that read the value.</param>
/// <param name="ContextKeySet">The <c>minecraft:context_key_set</c> registry ID, which is sent since 26.4.</param>
public record ContextKeySetPassthroughArgumentValue(IArgumentSerializer Serializer, int ContextKeySet) : IPassthroughArgumentValue;

/// <summary>Reads and writes arguments that have no properties before 26.4 and a context key set registry ID since.</summary>
public class ContextKeySetArgumentPassthroughSerializer : IArgumentSerializer
{
    /// <summary>Gets the shared serializer instance.</summary>
    public static IArgumentSerializer Instance { get; } = new ContextKeySetArgumentPassthroughSerializer();

    /// <inheritdoc />
    public IArgumentType Deserialize(ref BufferSpan buffer, ProtocolVersion protocolVersion)
    {
        if (protocolVersion < ProtocolVersion.MINECRAFT_26_4)
            return new ContextKeySetPassthroughArgumentValue(this, 0);

        return new ContextKeySetPassthroughArgumentValue(this, buffer.ReadVarInt());
    }

    /// <inheritdoc />
    public void Serialize(IArgumentType value, ref BufferSpan buffer, ProtocolVersion protocolVersion)
    {
        if (protocolVersion < ProtocolVersion.MINECRAFT_26_4)
            return;

        buffer.WriteVarInt(value.As<ContextKeySetPassthroughArgumentValue>().ContextKeySet);
    }
}
