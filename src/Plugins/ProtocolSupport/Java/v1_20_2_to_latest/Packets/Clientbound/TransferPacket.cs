using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Messages.Packets;

namespace Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Clientbound;

/// <summary>
/// Tells the player's game to close its connection and to connect to an address, where it logs in anew.
/// </summary>
public class TransferPacket : IMinecraftClientboundPacket<TransferPacket>
{
    public required string Host { get; set; }
    public required int Port { get; set; }

    /// <summary>
    /// Since 26.4, the properties the game adds to the host name it connects to the address with.
    /// </summary>
    public Dictionary<string, string> Properties { get; set; } = [];

    public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        buffer.WriteString(Host);
        buffer.WriteVarInt(Port);

        if (protocolVersion < ProtocolVersion.MINECRAFT_26_4)
            return;

        buffer.WriteVarInt(Properties.Count);

        foreach (var (name, value) in Properties)
        {
            buffer.WriteString(name);
            buffer.WriteString(value);
        }
    }

    public static TransferPacket Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        var packet = new TransferPacket { Host = buffer.ReadString(), Port = buffer.ReadVarInt() };

        if (protocolVersion < ProtocolVersion.MINECRAFT_26_4)
            return packet;

        for (var count = buffer.ReadVarInt(); count > 0; count--)
            packet.Properties[buffer.ReadString()] = buffer.ReadString();

        return packet;
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
