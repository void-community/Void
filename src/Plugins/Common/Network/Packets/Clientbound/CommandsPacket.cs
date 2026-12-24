using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Messages.Packets;

namespace Void.Proxy.Plugins.Common.Network.Packets.Clientbound;

public class CommandsPacket : IMinecraftClientboundPacket<CommandsPacket>
{
    /// <summary>Gets or sets the command tree as it is sent, from its node count to its root index.</summary>
    public required byte[] Tree { get; set; }

    public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        buffer.Write(Tree);
    }

    public static CommandsPacket Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        return new CommandsPacket { Tree = buffer.ReadToEnd().ToArray() };
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
