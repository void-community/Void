using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Messages.Packets;

namespace Void.Proxy.Plugins.ModsSupport.Fabric.Packets;

public class PluginMessagePacket : IMinecraftPacket<PluginMessagePacket>
{
    public required string Channel { get; set; }
    public ReadOnlyMemory<byte> Data { get; set; }

    public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        buffer.WriteString(Channel);
        buffer.Write(Data.Span);
    }

    public static PluginMessagePacket Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        return new PluginMessagePacket
        {
            Channel = buffer.ReadString(),
            Data = buffer.ReadToEnd().ToArray()
        };
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
