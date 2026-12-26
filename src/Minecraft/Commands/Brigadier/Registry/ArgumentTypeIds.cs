using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Void.Minecraft.Commands.Brigadier.Registry;

/// <summary>
/// The IDs a server gave command argument types, which mod loaders sync to players. A mod can register an argument type before the game's
/// own, so a server can number even the game's argument types differently from the protocol.
/// </summary>
public class ArgumentTypeIds
{
    private readonly Dictionary<int, string> _identifiers;
    private readonly Dictionary<string, int> _ids = [];

    /// <summary>Creates the IDs from each argument type's identifier by its ID.</summary>
    /// <param name="identifiers">Each argument type's identifier, such as <c>brigadier:bool</c>, by the ID the server gave it.</param>
    public ArgumentTypeIds(IReadOnlyDictionary<int, string> identifiers)
    {
        _identifiers = new Dictionary<int, string>(identifiers);

        foreach (var (id, identifier) in identifiers)
            _ids.TryAdd(identifier, id);
    }

    /// <summary>Gets the identifier of the argument type the server gave an ID.</summary>
    /// <param name="id">The ID.</param>
    /// <param name="identifier">The argument type's identifier when the server gave the ID.</param>
    /// <returns><see langword="true"/> when the server gave the ID.</returns>
    public bool TryGetIdentifier(int id, [MaybeNullWhen(false)] out string identifier)
    {
        return _identifiers.TryGetValue(id, out identifier);
    }

    /// <summary>Gets the ID the server gave an argument type.</summary>
    /// <param name="identifier">The argument type's identifier.</param>
    /// <param name="id">The ID when the server gave the argument type one.</param>
    /// <returns><see langword="true"/> when the server gave the argument type an ID.</returns>
    public bool TryGetId(string identifier, out int id)
    {
        return _ids.TryGetValue(identifier, out id);
    }
}
