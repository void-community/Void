using System.Buffers;
using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Commands.Brigadier.Registry;
using Void.Minecraft.Nbt.Tags;
using Void.Minecraft.Network;

namespace Void.Proxy.Plugins.ModsSupport.Fabric;

/// <summary>
/// Reads the IDs a Fabric or Quilt server gives command argument types from the messages it syncs its registries to a player in, which can
/// span several messages. Servers sync a registry only when mods add to it.
/// </summary>
/// <param name="protocolVersion">The protocol version of the server.</param>
public class FabricRegistrySync(ProtocolVersion protocolVersion)
{
    private const string RegistryName = "minecraft:command_argument_type";

    // Fabric API syncs registries in parts that an empty message ends, up to Minecraft 1.21.10.
    private const string DirectRegistrySyncChannel = "fabric:registry/sync/direct";

    // Fabric API syncs registries in one message since Minecraft 1.21.11. Up to 1.19.4 it does so as NBT, unless the player told the server
    // while logging in that it reads the parts.
    private const string RegistrySyncChannel = "fabric:registry/sync";

    // Fabric API sends the parts of a packet that is too large for one message.
    private const string SplitChannel = "fabric:split";

    // Quilt names a registry, sends its IDs in parts, and then has the player apply it.
    private const string QuiltRegistryStartChannel = "qsl:registry_sync/registry_start";
    private const string QuiltRegistryDataChannel = "qsl:registry_sync/registry_data";
    private const string QuiltRegistryApplyChannel = "qsl:registry_sync/registry_apply";

    // Quilt up to Minecraft 1.19.2 ends a registry with this for players with an older Quilt.
    private const string QuiltRegistryRestoreChannel = "qsl:registry_sync/registry_restore";

    private const string DefaultNamespace = "minecraft";

    private ArrayBufferWriter<byte>? _directParts;
    private ArrayBufferWriter<byte>? _splitParts;
    private int _splitLength;
    private Dictionary<int, string>? _quiltIdentifiers;

    /// <summary>Reads a plugin message the server sends.</summary>
    /// <param name="channel">The message's channel.</param>
    /// <param name="data">The message's data.</param>
    /// <returns>The IDs once the message completes the registry of command argument types, otherwise <see langword="null"/>.</returns>
    public ArgumentTypeIds? Read(string channel, ReadOnlySpan<byte> data)
    {
        switch (channel)
        {
            case DirectRegistrySyncChannel when data.IsEmpty:
                var directParts = _directParts;
                _directParts = null;

                return directParts is null ? null : ReadRegistries(directParts.WrittenSpan, hasAttributes: protocolVersion >= ProtocolVersion.MINECRAFT_1_21_4);

            case DirectRegistrySyncChannel:
                (_directParts ??= new ArrayBufferWriter<byte>()).Write(data);
                return null;

            case RegistrySyncChannel when protocolVersion >= ProtocolVersion.MINECRAFT_1_21_11:
                return ReadRegistries(data, hasAttributes: true);

            case RegistrySyncChannel when protocolVersion < ProtocolVersion.MINECRAFT_1_20:
                return ReadNbtRegistries(data);

            case SplitChannel:
                return ReadSplitPart(data);

            case QuiltRegistryStartChannel:
                var start = new MinecraftBuffer(data);
                _quiltIdentifiers = start.ReadString() is RegistryName ? [] : null;
                return null;

            case QuiltRegistryDataChannel when _quiltIdentifiers is { } readIdentifiers:
                // Without a part that can't be read, the registry is incomplete, so none of its IDs are used.
                _quiltIdentifiers = null;
                ReadQuiltRegistryData(data, readIdentifiers);
                _quiltIdentifiers = readIdentifiers;
                return null;

            case QuiltRegistryApplyChannel or QuiltRegistryRestoreChannel when _quiltIdentifiers is { } quiltIdentifiers:
                _quiltIdentifiers = null;
                return new ArgumentTypeIds(quiltIdentifiers);

            default:
                return null;
        }
    }

    /// <summary>
    /// Reads a part of a split packet. The first part starts with the packet's length, and once all parts arrive, they hold the whole packet,
    /// from its ID on.
    /// </summary>
    private ArgumentTypeIds? ReadSplitPart(ReadOnlySpan<byte> data)
    {
        if (_splitParts is null)
        {
            var buffer = new MinecraftBuffer(data);
            _splitLength = buffer.ReadVarInt();
            _splitParts = new ArrayBufferWriter<byte>();
            data = data[(int)buffer.Position..];
        }

        _splitParts.Write(data);

        if (_splitParts.WrittenCount < _splitLength)
            return null;

        var splitParts = _splitParts;
        _splitParts = null;

        var packet = new MinecraftBuffer(splitParts.WrittenSpan);

        // The packet's ID comes before its channel.
        packet.ReadVarInt();
        var channel = packet.ReadString();

        return channel is RegistrySyncChannel ? Read(channel, packet.ReadToEnd()) : null;
    }

    /// <summary>Reads the registries Fabric API syncs, grouped by namespace, and each one's IDs, in runs of consecutive IDs.</summary>
    /// <param name="registries">The registries, from their count on; Fabric API can send bytes after them, which aren't read.</param>
    /// <param name="hasAttributes">Whether each registry's attributes follow its name, as since Minecraft 1.21.4.</param>
    private static ArgumentTypeIds? ReadRegistries(ReadOnlySpan<byte> registries, bool hasAttributes)
    {
        var buffer = new MinecraftBuffer(registries);
        var namespaceCount = buffer.ReadVarInt();

        for (var i = 0; i < namespaceCount; i++)
        {
            var registryNamespace = ReadNamespace(ref buffer);
            var registryCount = buffer.ReadVarInt();

            for (var j = 0; j < registryCount; j++)
            {
                var isArgumentTypes = $"{registryNamespace}:{buffer.ReadString()}" is RegistryName;

                if (hasAttributes)
                    buffer.ReadUnsignedByte();

                // The registries have no length, so the ones before are read through.
                var identifiers = isArgumentTypes ? new Dictionary<int, string>() : null;
                ReadIds(ref buffer, identifiers);

                if (identifiers is not null)
                    return new ArgumentTypeIds(identifiers);
            }
        }

        return null;
    }

    /// <summary>Reads the registries Fabric API syncs as NBT, each a compound of IDs by their identifiers.</summary>
    private static ArgumentTypeIds? ReadNbtRegistries(ReadOnlySpan<byte> data)
    {
        var buffer = new MinecraftBuffer(data);

        if (buffer.ReadTag() is not NbtCompound sync || sync["registries"] is not NbtCompound registries || registries[RegistryName] is not NbtCompound argumentTypes)
            return null;

        var identifiers = new Dictionary<int, string>();

        foreach (var (identifier, tag) in argumentTypes.Fields)
        {
            if (tag is NbtInt id)
                identifiers[id.Value] = identifier;
        }

        return new ArgumentTypeIds(identifiers);
    }

    /// <param name="identifiers">The dictionary to add each identifier to by its ID, or <see langword="null"/> to skip them.</param>
    private static void ReadIds(ref MinecraftBuffer buffer, Dictionary<int, string>? identifiers)
    {
        var namespaceCount = buffer.ReadVarInt();

        // Each run starts at an offset from the end of the previous run, also of another namespace.
        var lastId = 0;

        for (var i = 0; i < namespaceCount; i++)
        {
            var idNamespace = ReadNamespace(ref buffer);
            var runCount = buffer.ReadVarInt();

            for (var j = 0; j < runCount; j++)
            {
                var id = lastId + buffer.ReadVarInt() - 1;
                var runLength = buffer.ReadVarInt();

                for (var k = 0; k < runLength; k++)
                {
                    id++;

                    if (identifiers is null)
                        buffer.Read(buffer.ReadVarInt());
                    else
                        identifiers[id] = $"{idNamespace}:{buffer.ReadString()}";
                }

                lastId = id;
            }
        }
    }

    // Fabric API leaves the default namespace out.
    private static string ReadNamespace(ref MinecraftBuffer buffer)
    {
        return buffer.ReadString() is { Length: > 0 } identifierNamespace ? identifierNamespace : DefaultNamespace;
    }

    /// <summary>Reads a part of the IDs Quilt syncs, grouped by namespace.</summary>
    private static void ReadQuiltRegistryData(ReadOnlySpan<byte> data, Dictionary<int, string> identifiers)
    {
        var buffer = new MinecraftBuffer(data);
        var namespaceCount = buffer.ReadVarInt();

        for (var i = 0; i < namespaceCount; i++)
        {
            var identifierNamespace = buffer.ReadString();
            var count = buffer.ReadVarInt();

            for (var j = 0; j < count; j++)
            {
                var path = buffer.ReadString();
                identifiers[buffer.ReadVarInt()] = $"{identifierNamespace}:{path}";

                // The entry's flags
                buffer.ReadUnsignedByte();
            }
        }
    }
}
