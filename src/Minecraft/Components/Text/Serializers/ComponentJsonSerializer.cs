using System.Linq;
using System.Text.Json.Nodes;
using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.Serializers.Json;

namespace Void.Minecraft.Components.Text.Serializers;

/// <summary>Converts Minecraft text components to and from their JSON representation.</summary>
public static class ComponentJsonSerializer
{
    /// <summary>Serializes a component through its NBT representation.</summary>
    /// <param name="component">The component to serialize.</param>
    /// <returns>The JSON node representing the component.</returns>
    public static JsonNode Serialize(Component component)
    {
        return Serialize(component.SerializeNbt());
    }

    /// <summary>Serializes the NBT representation of a component.</summary>
    /// <remarks>NBT has no booleans, so flags such as <c>bold</c> are bytes there. They are written as booleans, because most versions of the game don't read a number as a flag.</remarks>
    /// <param name="tag">The NBT representation of a component.</param>
    /// <returns>The JSON node representing the component.</returns>
    public static JsonNode Serialize(NbtTag tag)
    {
        var node = NbtJsonSerializer.Serialize(tag);
        WriteFlagsAsBooleans(node);

        return node;
    }

    /// <summary>Parses and deserializes a JSON component string.</summary>
    /// <param name="value">The JSON text.</param>
    /// <returns>The deserialized component, or <see cref="Component.Default"/> when parsing produces no root node.</returns>
    /// <exception cref="System.Text.Json.JsonException"><paramref name="value"/> is not valid JSON.</exception>
    public static Component Deserialize(string value)
    {
        var node = JsonNode.Parse(value);
        return node is null ? Component.Default : Deserialize(node);
    }

    /// <summary>Deserializes a component from a JSON node through the NBT serializer.</summary>
    /// <param name="node">The JSON representation.</param>
    /// <returns>The deserialized component.</returns>
    public static Component Deserialize(JsonNode node)
    {
        var tag = NbtJsonSerializer.Deserialize(node);
        return Component.DeserializeNbt(tag);
    }

    private static void WriteFlagsAsBooleans(JsonNode? node)
    {
        if (node is JsonArray array)
        {
            foreach (var element in array)
                WriteFlagsAsBooleans(element);
        }
        else if (node is JsonObject fields)
        {
            foreach (var (name, value) in fields.ToArray())
            {
                if (name is "bold" or "italic" or "underlined" or "strikethrough" or "obfuscated" or "interpret" or "hat" && value is JsonValue number && number.TryGetValue<byte>(out var flag) && flag is 0 or 1)
                    fields[name] = flag is 1;
                else
                    WriteFlagsAsBooleans(value);
            }
        }
    }
}
