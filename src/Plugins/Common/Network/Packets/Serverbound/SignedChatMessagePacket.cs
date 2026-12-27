using System.Collections;
using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Messages.Packets;

namespace Void.Proxy.Plugins.Common.Network.Packets.Serverbound;

public class SignedChatMessagePacket : IMinecraftServerboundPacket<SignedChatMessagePacket>, ISeenMessagesPacket
{
    private const int SignatureSize = 256;

    public required string Message { get; set; }
    public required DateTimeOffset Timestamp { get; set; }
    public required long Salt { get; set; }
    public required byte[]? Signature { get; set; }
    public required int MessageCount { get; set; }
    public required BitArray Acknowledged { get; set; }

    public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        buffer.WriteString(Message);
        buffer.WriteLong(Timestamp.ToUnixTimeMilliseconds());
        buffer.WriteLong(Salt);
        buffer.WriteBoolean(Signature is not null);

        if (Signature is not null)
            buffer.Write(Signature);

        buffer.WriteVarInt(MessageCount);

        var acknowledged = new byte[SignedChatCommandPacket.DivFloor];
        Acknowledged.CopyTo(acknowledged, 0);
        buffer.Write(acknowledged);
    }

    public static SignedChatMessagePacket Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        return new SignedChatMessagePacket
        {
            Message = buffer.ReadString(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(buffer.ReadLong()),
            Salt = buffer.ReadLong(),
            Signature = buffer.ReadBoolean() ? buffer.Read(SignatureSize).ToArray() : null,
            MessageCount = buffer.ReadVarInt(),
            Acknowledged = new BitArray(buffer.Read(SignedChatCommandPacket.DivFloor).ToArray())
        };
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
