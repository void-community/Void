using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Commands.Brigadier.ArgumentTypes;
using Void.Minecraft.Network;

namespace Void.Minecraft.Commands.Brigadier.Serializers.Passthrough;

/// <summary>Holds the properties of a <c>minecraft:vec2</c> or <c>minecraft:vec3</c> argument.</summary>
/// <param name="Serializer">The serializer that read the value.</param>
/// <param name="CenterCorrect">Whether whole coordinates are moved to the block center, which is sent since 26.4.</param>
public record CenterCorrectPassthroughArgumentValue(IArgumentSerializer Serializer, bool CenterCorrect) : IPassthroughArgumentValue;

/// <summary>Reads and writes vector arguments, which have no properties before 26.4 and one boolean since.</summary>
public class CenterCorrectArgumentPassthroughSerializer : IArgumentSerializer
{
    /// <summary>Gets the shared serializer instance.</summary>
    public static IArgumentSerializer Instance { get; } = new CenterCorrectArgumentPassthroughSerializer();

    /// <inheritdoc />
    public IArgumentType Deserialize(ref BufferSpan buffer, ProtocolVersion protocolVersion)
    {
        if (protocolVersion < ProtocolVersion.MINECRAFT_26_4)
            return new CenterCorrectPassthroughArgumentValue(this, true);

        return new CenterCorrectPassthroughArgumentValue(this, buffer.ReadBoolean());
    }

    /// <inheritdoc />
    public void Serialize(IArgumentType value, ref BufferSpan buffer, ProtocolVersion protocolVersion)
    {
        if (protocolVersion < ProtocolVersion.MINECRAFT_26_4)
            return;

        buffer.WriteBoolean(value.As<CenterCorrectPassthroughArgumentValue>().CenterCorrect);
    }
}
