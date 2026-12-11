using System;
using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Commands.Brigadier.ArgumentTypes;
using Void.Minecraft.Network;

namespace Void.Minecraft.Commands.Brigadier.Serializers.Passthrough;

/// <summary>Holds the properties of a <c>minecraft:pattern</c> argument as the server wrote them.</summary>
/// <param name="Serializer">The serializer that read the value.</param>
/// <param name="Properties">The regular expression followed by the optional error message component.</param>
public record PatternPassthroughArgumentValue(IArgumentSerializer Serializer, ReadOnlyMemory<byte> Properties) : IPassthroughArgumentValue;

/// <summary>Reads and writes the pattern string argument added in 26.4: a regular expression and an optional error message.</summary>
public class PatternArgumentPassthroughSerializer : IArgumentSerializer
{
    /// <summary>Gets the shared serializer instance.</summary>
    public static IArgumentSerializer Instance { get; } = new PatternArgumentPassthroughSerializer();

    /// <inheritdoc />
    public IArgumentType Deserialize(ref BufferSpan buffer, ProtocolVersion protocolVersion)
    {
        var start = buffer.Position;

        buffer.ReadString();

        if (buffer.ReadBoolean())
            buffer.ReadTag(readName: false);

        var length = buffer.Position - start;
        buffer.Position = start;

        return new PatternPassthroughArgumentValue(this, buffer.Read(length).ToArray());
    }

    /// <inheritdoc />
    public void Serialize(IArgumentType value, ref BufferSpan buffer, ProtocolVersion protocolVersion)
    {
        buffer.Write(value.As<PatternPassthroughArgumentValue>().Properties.Span);
    }
}
