using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Network;

namespace Void.Proxy.Plugins.Common.Network.Packets.Clientbound;

/// <summary>
/// The suggestions a server names for a command argument. Before 26.4 they are named by an identifier, and since 26.4 by an ID of the
/// <c>minecraft:command_suggestion_type</c> registry, where <c>minecraft:literal</c> also lists the values to suggest.
/// </summary>
internal static class CommandSuggestionType
{
    private const int AskServerId = 0;
    private const int LiteralId = 4;

    /// <summary>Reads the suggestions as the server wrote them, which is how they are written back.</summary>
    public static ReadOnlyMemory<byte> Read(ref BufferSpan buffer, ProtocolVersion protocolVersion)
    {
        var start = buffer.Position;
        var strings = protocolVersion < ProtocolVersion.MINECRAFT_26_4 ? 1 : buffer.ReadVarInt() is LiteralId ? buffer.ReadVarInt() : 0;

        while (strings-- > 0)
            buffer.ReadString();

        var length = buffer.Position - start;
        buffer.Position = start;

        return buffer.Read(length).ToArray();
    }

    /// <summary>Writes <c>minecraft:ask_server</c>, the suggestions the proxy answers itself.</summary>
    public static void WriteAskServer(ref BufferSpan buffer, ProtocolVersion protocolVersion)
    {
        if (protocolVersion < ProtocolVersion.MINECRAFT_26_4)
            buffer.WriteString("minecraft:ask_server");
        else
            buffer.WriteVarInt(AskServerId);
    }
}
