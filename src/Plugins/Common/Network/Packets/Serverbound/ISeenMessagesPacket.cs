using System.Collections;
using Void.Minecraft.Network.Messages.Packets;

namespace Void.Proxy.Plugins.Common.Network.Packets.Serverbound;

/// <summary>
/// A chat message or command that also tells the server which signed messages the player has seen.
/// </summary>
public interface ISeenMessagesPacket : IMinecraftServerboundPacket
{
    public DateTimeOffset Timestamp { get; }

    /// <summary>
    /// How many messages the player has received since it last told the server.
    /// </summary>
    public int MessageCount { get; set; }

    /// <summary>
    /// Which of the last messages the player has seen, from the oldest to the newest.
    /// </summary>
    public BitArray Acknowledged { get; }
}
