using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Commands.Brigadier.ArgumentTypes;
using Void.Minecraft.Network;

namespace Void.Minecraft.Commands.Brigadier.Serializers.Passthrough;

/// <summary>Preserves the minimum time value introduced in protocol 1.19.4.</summary>
/// <param name="Serializer">The serializer that created the value.</param>
/// <param name="Value">The raw minimum value, or zero for older protocols.</param>
/// <param name="HasMinimum">Whether there is a minimum, which only 26.4 and later can leave out.</param>
/// <param name="Maximum">The maximum number of ticks, which only 26.4 and later send.</param>
public record TimePassthroughArgumentValue(IArgumentSerializer Serializer, int Value, bool HasMinimum = true, int? Maximum = null) : IPassthroughArgumentValue;
/// <summary>Reads and writes the time-argument integer payload used since protocol 1.19.4.</summary>
public class TimeArgumentPassthroughSerializer : IArgumentSerializer
{
    private const byte HasMinimumFlag = 0x01;
    private const byte HasMaximumFlag = 0x02;

    /// <summary>Gets the shared stateless serializer.</summary>
    public static IArgumentSerializer Instance { get; } = new TimeArgumentPassthroughSerializer();

    /// <inheritdoc/>
    public IArgumentType Deserialize(ref BufferSpan buffer, ProtocolVersion protocolVersion)
    {
        if (protocolVersion < ProtocolVersion.MINECRAFT_1_19_4)
            return new TimePassthroughArgumentValue(this, 0);

        if (protocolVersion < ProtocolVersion.MINECRAFT_26_4)
            return new TimePassthroughArgumentValue(this, buffer.ReadInt());

        var flags = buffer.ReadUnsignedByte();
        var hasMinimum = (flags & HasMinimumFlag) != 0;
        var minimum = hasMinimum ? buffer.ReadInt() : 0;
        int? maximum = (flags & HasMaximumFlag) != 0 ? buffer.ReadInt() : null;

        return new TimePassthroughArgumentValue(this, minimum, hasMinimum, maximum);
    }

    /// <inheritdoc/>
    public void Serialize(IArgumentType value, ref BufferSpan buffer, ProtocolVersion protocolVersion)
    {
        if (protocolVersion < ProtocolVersion.MINECRAFT_1_19_4)
            return;

        var time = value.As<TimePassthroughArgumentValue>();

        if (protocolVersion < ProtocolVersion.MINECRAFT_26_4)
        {
            buffer.WriteInt(time.Value);
            return;
        }

        buffer.WriteUnsignedByte((byte)((time.HasMinimum ? HasMinimumFlag : 0) | (time.Maximum.HasValue ? HasMaximumFlag : 0)));

        if (time.HasMinimum)
            buffer.WriteInt(time.Value);

        if (time.Maximum is { } maximum)
            buffer.WriteInt(maximum);
    }
}
