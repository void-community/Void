using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Network;

namespace Void.Proxy.Plugins.Common.Network.Packets.Clientbound;

/// <summary>
/// The suggestions a server names for a command argument. Before 26.4 they are named by an identifier, and since 26.4 by an ID of the
/// <c>minecraft:command_suggestion_type</c> registry, where <c>minecraft:literal</c> also lists the values to suggest.
/// </summary>
/// <param name="Name">The identifier of the suggestions, such as <c>minecraft:ask_server</c>.</param>
/// <param name="Literals">The values <c>minecraft:literal</c> suggests, or <see langword="null"/> for any other suggestions.</param>
internal sealed record CommandSuggestionType(string Name, string[]? Literals = null)
{
    public const string AskServer = "minecraft:ask_server";
    public const string Literal = "minecraft:literal";

    // Indexed by the ID that 26.4 and later write.
    private static readonly string[] RegistryNames = [AskServer, "minecraft:available_sounds", "minecraft:summonable_entities", "minecraft:post_effects", Literal];

    public static CommandSuggestionType Read(ref BufferSpan buffer, ProtocolVersion protocolVersion)
    {
        if (protocolVersion < ProtocolVersion.MINECRAFT_26_4)
            return new CommandSuggestionType(buffer.ReadString());

        var id = buffer.ReadVarInt();

        if (id < 0 || id >= RegistryNames.Length)
            throw new InvalidDataException($"Suggestion type ID {id} unknown for protocol version {protocolVersion}.");

        var name = RegistryNames[id];

        if (name is not Literal)
            return new CommandSuggestionType(name);

        var literals = new string[buffer.ReadVarInt()];

        for (var i = 0; i < literals.Length; i++)
            literals[i] = buffer.ReadString();

        return new CommandSuggestionType(name, literals);
    }

    public void Write(ref BufferSpan buffer, ProtocolVersion protocolVersion)
    {
        if (protocolVersion < ProtocolVersion.MINECRAFT_26_4)
        {
            buffer.WriteString(Name);
            return;
        }

        // Suggestions the registry doesn't have, as well as literals whose values are unknown, are asked of the server.
        var id = Array.IndexOf(RegistryNames, Name);

        if (id < 0 || (Name is Literal && Literals is null))
            id = 0;

        buffer.WriteVarInt(id);

        if (RegistryNames[id] is not Literal || Literals is null)
            return;

        buffer.WriteVarInt(Literals.Length);

        foreach (var literal in Literals)
            buffer.WriteString(literal);
    }
}
