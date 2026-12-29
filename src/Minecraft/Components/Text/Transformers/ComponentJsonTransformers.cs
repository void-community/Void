using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nito.Disposables.Internals;
using Void.Minecraft.Components.Text.Colors;
using Void.Minecraft.Nbt.Serializers.Json;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Registries.Transformations.Mappings;
using Void.Minecraft.Network.Registries.Transformations.Properties;

namespace Void.Minecraft.Components.Text.Transformers;

/// <summary>Applies version-specific schema migrations to JSON text components.</summary>
public static class ComponentJsonTransformers
{
    /// <summary>
    /// Transforms the next <see cref="StringProperty"/> payload in <paramref name="wrapper"/> between two protocol versions.
    /// </summary>
    /// <remarks>
    /// The method reads the current value from <paramref name="wrapper"/>, applies the JSON component migration rules for
    /// <paramref name="from"/> and <paramref name="to"/>, and writes the transformed value back to the same wrapper.
    /// If the payload is not valid component JSON, it is written back unchanged.
    /// </remarks>
    /// <param name="wrapper">The packet wrapper containing the component property to transform.</param>
    /// <param name="from">The source protocol version.</param>
    /// <param name="to">The destination protocol version.</param>
    public static void Apply(IMinecraftBinaryPacketWrapper wrapper, ProtocolVersion from, ProtocolVersion to)
    {
        wrapper.Write(Apply(wrapper.Read<StringProperty>(), from, to));
    }

    /// <summary>Transforms the JSON string contained in a packet string property.</summary>
    /// <param name="property">The property to transform.</param>
    /// <param name="from">The source protocol version.</param>
    /// <param name="to">The destination protocol version.</param>
    /// <returns>A property containing the transformed JSON, or the original string when it cannot be parsed.</returns>
    public static StringProperty Apply(StringProperty property, ProtocolVersion from, ProtocolVersion to)
    {
        return StringProperty.FromPrimitive(Apply(property.AsPrimitive, from, to));
    }

    /// <summary>Transforms a JSON component string between protocol versions.</summary>
    /// <param name="value">The JSON component string.</param>
    /// <param name="from">The source protocol version.</param>
    /// <param name="to">The destination protocol version.</param>
    /// <returns>The transformed compact JSON, or <paramref name="value"/> unchanged when parsing fails.</returns>
    public static string Apply(string value, ProtocolVersion from, ProtocolVersion to)
    {
        if (!TryParse(value, out var node))
            return value;

        return Apply(node, from, to).ToString();
    }

    /// <summary>Applies every component-schema transition crossed by a protocol-version change.</summary>
    /// <param name="node">The component node. Object graphs may be mutated in place.</param>
    /// <param name="from">The source protocol version.</param>
    /// <param name="to">The destination protocol version.</param>
    /// <returns>The migrated node, or the original node when it is not a JSON object.</returns>
    public static JsonNode Apply(JsonNode node, ProtocolVersion from, ProtocolVersion to)
    {
        if (node.GetValueKind() is not JsonValueKind.Object)
            return node;

        var type = from > to ? TransformationType.Downgrade : TransformationType.Upgrade;

        return type switch
        {
            TransformationType.Downgrade => Downgrade(node, from, to),
            TransformationType.Upgrade => Upgrade(node, from, to),
            _ => node
        };
    }

    private static JsonNode Downgrade(JsonNode node, ProtocolVersion from, ProtocolVersion to)
    {
        if (from > ProtocolVersion.MINECRAFT_1_15_2 && to <= ProtocolVersion.MINECRAFT_1_15_2)
            node = Downgrade_v1_16_to_v1_15_2(node);

        return node;
    }

    private static JsonNode Upgrade(JsonNode node, ProtocolVersion from, ProtocolVersion to)
    {
        if (from <= ProtocolVersion.MINECRAFT_1_15_2 && to > ProtocolVersion.MINECRAFT_1_15_2)
            node = Upgrade_v1_15_2_to_v1_16(node);

        return node;
    }

    #region Downgrade
    /// <summary>Reads, downgrades, and rewrites one JSON component property from 1.21.5 to 1.21.4 format.</summary>
    /// <param name="wrapper">The packet wrapper whose cursor is advanced by one property.</param>
    public static void Passthrough_v1_21_5_to_v1_21_4(IMinecraftBinaryPacketWrapper wrapper)
    {
        var tag = ComponentNbtTransformers.Downgrade_v1_21_5_to_v1_21_4(NbtJsonSerializer.Deserialize(wrapper.Read<StringProperty>().AsPrimitive));

        wrapper.Write(StringProperty.FromJsonNode(NbtJsonSerializer.Serialize(tag)));
    }

    /// <summary>Reads, downgrades, and rewrites one JSON component property from 1.16 to 1.15.2 format.</summary>
    /// <param name="wrapper">The packet wrapper whose cursor is advanced by one property.</param>
    public static void Passthrough_v1_16_to_v1_15_2(IMinecraftBinaryPacketWrapper wrapper)
    {
        var property = wrapper.Read<StringProperty>();

        if (TryParse(property.AsPrimitive, out var node))
        {
            node = Downgrade_v1_16_to_v1_15_2(node);
            property = StringProperty.FromPrimitive(node.ToJsonString());
        }

        wrapper.Write(property);
    }
    #endregion

    #region Upgrade
    /// <summary>Reads, upgrades, and rewrites one JSON component property from 1.21.4 to 1.21.5 format.</summary>
    /// <param name="wrapper">The packet wrapper whose cursor is advanced by one property.</param>
    public static void Passthrough_v1_21_4_to_v1_21_5(IMinecraftBinaryPacketWrapper wrapper)
    {
        var tag = ComponentNbtTransformers.Upgrade_v1_21_4_to_v1_21_5(NbtJsonSerializer.Deserialize(wrapper.Read<StringProperty>().AsPrimitive));

        wrapper.Write(StringProperty.FromJsonNode(NbtJsonSerializer.Serialize(tag)));
    }

    /// <summary>Reads, upgrades, and rewrites one JSON component property from 1.15.2 to 1.16 format.</summary>
    /// <param name="wrapper">The packet wrapper whose cursor is advanced by one property.</param>
    public static void Passthrough_v1_15_2_to_v1_16(IMinecraftBinaryPacketWrapper wrapper)
    {
        var tag = ComponentNbtTransformers.Upgrade_v1_15_2_to_v1_16(NbtJsonSerializer.Deserialize(wrapper.Read<StringProperty>().AsPrimitive));

        wrapper.Write(StringProperty.FromJsonNode(NbtJsonSerializer.Serialize(tag)));
    }
    #endregion

    /// <summary>Downgrades 1.16 colors and hover-event contents to the 1.15.2 JSON schema.</summary>
    /// <param name="node">The component node to mutate recursively.</param>
    /// <returns>The migrated node; compact strings are expanded to text objects.</returns>
    public static JsonNode Downgrade_v1_16_to_v1_15_2(JsonNode node)
    {
        if (node is JsonObject rootObject)
        {
            // Downsample colors to a list of compatible colors
            if (rootObject["color"] is { } colorTag && TextColor.TryFromString(colorTag.ToString(), out var color))
                rootObject["color"] = color.Downsample().Name;

            // Replace the "contents" field with "value" field
            if (rootObject["hoverEvent"] is JsonObject hoverEvent)
            {
                if (hoverEvent["contents"] is { } contents)
                {
                    hoverEvent.Remove("contents");

                    // These games expect an item or entity as SNBT
                    if (hoverEvent["action"]?.ToString() is "show_text")
                        hoverEvent["value"] = Downgrade_v1_16_to_v1_15_2(contents);
                    else
                        rootObject.Remove("hoverEvent");
                }
            }

            // Replace recursive text components
            if (rootObject["with"] is JsonArray with)
                rootObject["with"] = new JsonArray([.. with.WhereNotNull().Select(childNode => JsonSerializer.SerializeToNode(Downgrade_v1_16_to_v1_15_2(childNode)))]);

            if (rootObject["extra"] is JsonArray extra)
                rootObject["extra"] = new JsonArray([.. extra.WhereNotNull().Select(childNode => JsonSerializer.SerializeToNode(Downgrade_v1_16_to_v1_15_2(childNode)))]);
        }

        // De-compact text component
        if (node.GetValueKind() is JsonValueKind.String)
            node = new JsonObject { ["text"] = JsonSerializer.SerializeToNode(node) };

        return node;
    }

    /// <summary>Upgrades the color <c>reset</c> to <c>white</c>, the default color in chat, and hover values and compact strings to the 1.16 JSON schema.</summary>
    /// <param name="node">The component node to mutate recursively.</param>
    /// <returns>The migrated node.</returns>
    public static JsonNode Upgrade_v1_15_2_to_v1_16(JsonNode node)
    {
        if (node is JsonObject root)
        {
            // Only games up to 1.15.2 have this color, which sets the default color again
            if (root["color"]?.ToString() is "reset")
                root["color"] = "white";

            // Replace the "value" field with "contents" field, which some servers send too and these games ignore. Newer games still read the "value" field of items and entities, which holds SNBT.
            if (root["hoverEvent"] is JsonObject hoverEvent && hoverEvent["value"] is { } value)
            {
                hoverEvent.Remove("contents");

                if (hoverEvent["action"]?.ToString() is "show_text")
                {
                    hoverEvent.Remove("value");
                    hoverEvent["contents"] = Upgrade_v1_15_2_to_v1_16(value);
                }
            }

            // Replace recursive text components
            if (root["with"] is JsonArray with)
                root["with"] = new JsonArray([.. with.WhereNotNull().Select(childNode => JsonSerializer.SerializeToNode(Upgrade_v1_15_2_to_v1_16(childNode)))]);

            if (root["extra"] is JsonArray extra)
                root["extra"] = new JsonArray([.. extra.WhereNotNull().Select(childNode => JsonSerializer.SerializeToNode(Upgrade_v1_15_2_to_v1_16(childNode)))]);
        }

        // De-compact text component
        if (node.GetValueKind() is JsonValueKind.String)
            node = new JsonObject { ["text"] = JsonSerializer.SerializeToNode(node) };

        return node;
    }

    private static bool TryParse(string value, [MaybeNullWhen(false)] out JsonNode node)
    {
        node = null;

        try
        {
            node = JsonNode.Parse(value);
        }
        catch
        {
            // Ignore, not a json
        }

        return node is not null;
    }
}
