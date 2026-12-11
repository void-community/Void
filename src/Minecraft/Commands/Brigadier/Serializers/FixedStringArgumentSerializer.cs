using Void.Minecraft.Buffers;
using Void.Minecraft.Commands.Brigadier.ArgumentTypes;
using Void.Minecraft.Network;

namespace Void.Minecraft.Commands.Brigadier.Serializers;

/// <summary>
/// Reads the string arguments of 26.4 and later, where each kind of string is an argument type of its own that has no properties.
/// </summary>
public class FixedStringArgumentSerializer(StringArgumentType.StringType type) : IArgumentSerializer
{
    /// <summary>Gets the serializer of <c>minecraft:word</c>.</summary>
    public static IArgumentSerializer Word { get; } = new FixedStringArgumentSerializer(StringArgumentType.StringType.SingleWord);

    /// <summary>Gets the serializer of <c>minecraft:quoted_string</c>.</summary>
    public static IArgumentSerializer QuotedString { get; } = new FixedStringArgumentSerializer(StringArgumentType.StringType.QuotablePhrase);

    /// <summary>Gets the serializer of <c>minecraft:greedy_string</c>.</summary>
    public static IArgumentSerializer GreedyString { get; } = new FixedStringArgumentSerializer(StringArgumentType.StringType.GreedyPhrase);

    /// <summary>Gets the kind of string this serializer reads.</summary>
    public StringArgumentType.StringType Type { get; } = type;

    /// <inheritdoc />
    public IArgumentType Deserialize(ref BufferSpan buffer, ProtocolVersion protocolVersion)
    {
        return Type switch
        {
            StringArgumentType.StringType.SingleWord => StringArgumentType.Word(),
            StringArgumentType.StringType.QuotablePhrase => StringArgumentType.String(),
            _ => StringArgumentType.GreedyString()
        };
    }

    /// <inheritdoc />
    public void Serialize(IArgumentType value, ref BufferSpan buffer, ProtocolVersion protocolVersion)
    {
        // The kind of string is the argument type itself.
    }
}
