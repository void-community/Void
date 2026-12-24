using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Messages.Packets;

namespace Void.Proxy.Plugins.Common.Network.Packets.Serverbound;

public class ChatAcknowledgementPacket : IMinecraftServerboundPacket<ChatAcknowledgementPacket>
{
    public required int MessageCount { get; set; }

    public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        buffer.WriteVarInt(MessageCount);
    }

    public static ChatAcknowledgementPacket Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        return new ChatAcknowledgementPacket { MessageCount = buffer.ReadVarInt() };
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
