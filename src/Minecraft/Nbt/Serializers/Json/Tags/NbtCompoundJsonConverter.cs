using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using Void.Minecraft.Nbt.Tags;

namespace Void.Minecraft.Nbt.Serializers.Json.Tags;

/// <summary>Converts between NBT compounds and JSON objects.</summary>
/// <remarks>A byte of 0 or 1 with the name of a text component's flag, such as <c>bold</c>, is written as a boolean, because the game doesn't accept a number there.</remarks>
public class NbtCompoundJsonConverter : JsonConverter<NbtCompound>
{
    /// <inheritdoc/>
    public override NbtCompound Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var compound = new NbtCompound();

        while (reader.Read())
        {
            if (reader.TokenType is JsonTokenType.EndObject)
                break;

            if (reader.TokenType is not JsonTokenType.PropertyName)
                throw new JsonException($"Expected {nameof(JsonTokenType.PropertyName)} token.");

            var propertyName = reader.GetString() ?? throw new JsonException("Expected property name, but got null.");

            if (!reader.Read())
                throw new JsonException("Unexpected end when reading property value.");

            var tag = JsonSerializer.Deserialize<NbtTag>(ref reader, options) ?? throw new JsonException("Expected tag, but got null.");
            compound[propertyName] = tag;
        }

        return compound;
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, NbtCompound tag, JsonSerializerOptions options)
    {
        writer.WriteStartObject();

        foreach (var (propertyName, propertyTag) in tag.Fields)
        {
            writer.WritePropertyName(propertyName);

            if (propertyTag is NbtByte { IsBool: true } flag && propertyName is "bold" or "italic" or "underlined" or "strikethrough" or "obfuscated" or "interpret" or "hat")
                writer.WriteBooleanValue(flag.IsTrue);
            else
                JsonSerializer.Serialize(writer, propertyTag, options);
        }

        writer.WriteEndObject();
    }
}
