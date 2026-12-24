using System.IO;
using System.Text.Json.Nodes;
using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Components.Text.Properties;
using Void.Minecraft.Components.Text.Properties.Content;
using Void.Minecraft.Components.Text.Serializers;
using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.Serializers.String;

namespace Void.Minecraft.Components.Text;

/// <summary>Represents a structured Minecraft text component.</summary>
/// <param name="Content">The value-producing content of the component.</param>
/// <param name="Children">The child components appended after this component.</param>
/// <param name="Formatting">The component's visual formatting.</param>
/// <param name="Interactivity">The component's insertion and interaction events.</param>
public record Component(IContent Content, Children Children, Formatting Formatting, Interactivity Interactivity)
{
    /// <summary>
    /// Represents a default component initialized with empty text content, default children, formatting, and
    /// interactivity.
    /// </summary>
    public static Component Default { get; } = new(new TextContent(string.Empty), Children.Default, Formatting.Default, Interactivity.Default);

    /// <summary>Deserializes a legacy-formatted string using the default <c>&amp;</c> prefix.</summary>
    /// <param name="text">The legacy-formatted text.</param>
    /// <returns>The deserialized component tree.</returns>
    public static implicit operator Component(string text) => DeserializeLegacy(text);

    /// <summary>
    /// Returns a string representation of the component.
    /// </summary>
    public string AsText => SerializeLegacy('\0');

    /// <summary>
    /// Reads an NBT tag from the buffer and deserializes it as a Minecraft text component.
    /// </summary>
    /// <typeparam name="TBuffer">The buffer type. Must be a value type implementing <see cref="IMinecraftBuffer{TBuffer}"/>.</typeparam>
    /// <param name="buffer">A reference to the buffer from which the NBT-encoded component is read.</param>
    /// <param name="readName">
    /// When <see langword="true"/>, reads the tag's name prefix from the binary stream before deserializing
    /// the component. When <see langword="false"/>, the name field is skipped, which is appropriate for tags
    /// embedded inside a List. Defaults to <see langword="true"/>.
    /// </param>
    /// <returns>The <see cref="Component"/> deserialized from the NBT data read out of the buffer.</returns>
    /// <exception cref="EndOfStreamException">The data ends before the tag does.</exception>
    public static Component ReadFrom<TBuffer>(ref TBuffer buffer, bool readName = true) where TBuffer : struct, IMinecraftBuffer<TBuffer>, allows ref struct
    {
        return DeserializeNbt(buffer.ReadTag(readName));
    }

    /// <summary>
    /// Reads data from a buffer and deserializes it into a Component.
    /// </summary>
    /// <param name="buffer">The buffer containing the data to be read and deserialized into a Component.</param>
    /// <param name="readName"><see langword="true" /> to read the root NBT tag name; otherwise, <see langword="false" />.</param>
    /// <returns>Returns a Component object created from the data in the buffer.</returns>
    /// <exception cref="EndOfStreamException">The data ends before the tag does.</exception>
    public static Component ReadFrom(ref MinecraftBuffer buffer, bool readName = true)
    {
        return DeserializeNbt(buffer.ReadTag(readName));
    }

    /// <summary>
    /// Writes serialized data to a buffer.
    /// </summary>
    /// <param name="buffer">The buffer is used to store serialized data.</param>
    /// <param name="writeName">A boolean parameter that indicates whether to include the name when writing the tag to the buffer. Default is true.</param>
    public void WriteTo(ref MinecraftBuffer buffer, bool writeName = true)
    {
        buffer.WriteTag(SerializeNbt(), writeName);
    }

    /// <summary>
    /// Writes serialized data to a buffer.
    /// </summary>
    /// <typeparam name="TBuffer">This type parameter represents a structure that implements a specific buffer interface for writing data.</typeparam>
    /// <param name="buffer">This parameter is the destination where the serialized data will be written.</param>
    /// <param name="writeName">A boolean parameter that indicates whether to include the name when writing the tag to the buffer. Default is true.</param>
    public void WriteTo<TBuffer>(ref TBuffer buffer, bool writeName = true) where TBuffer : struct, IMinecraftBuffer<TBuffer>, allows ref struct
    {
        buffer.WriteTag(SerializeNbt(), writeName);
    }

    /// <summary>
    /// Deserializes a string into a Component object using legacy serialization.
    /// </summary>
    /// <param name="source">The string representation of the Component to be deserialized.</param>
    /// <param name="prefix">The character used to identify properties in the string representation.</param>
    /// <returns>Returns a deserialized Component object.</returns>
    public static Component DeserializeLegacy(string source, char prefix = '&')
    {
        return ComponentLegacySerializer.Deserialize(source, prefix);
    }

    /// <summary>
    /// Deserializes a JSON node into a Component object.
    /// </summary>
    /// <param name="source">The JSON node containing the data to be deserialized into a Component.</param>
    /// <returns>Returns a Component object created from the provided JSON data.</returns>
    public static Component DeserializeJson(JsonNode source)
    {
        return ComponentJsonSerializer.Deserialize(source);
    }

    /// <summary>
    /// Deserializes an NBT tag into a Component object.
    /// </summary>
    /// <param name="tag">The NBT tag that contains the data to be deserialized into a Component.</param>
    /// <returns>Returns a Component object created from the provided NBT tag.</returns>
    public static Component DeserializeNbt(NbtTag tag)
    {
        return ComponentNbtSerializer.Deserialize(tag);
    }

    /// <summary>
    /// Deserializes a string representation of SNBT into a Component object.
    /// </summary>
    /// <param name="source">The string representation of SNBT that needs to be converted into a Component.</param>
    /// <returns>Returns a Component object created from the deserialized SNBT data.</returns>
    public static Component DeserializeSnbt(string source)
    {
        return DeserializeNbt(NbtStringSerializer.Deserialize(source));
    }

    /// <summary>
    /// Serializes the current object to Legacy format.
    /// </summary>
    /// <param name="prefix">Specifies the prefix of the formatting codes to be used during serialization.</param>
    /// <returns>Returns a Legacy string representing the serialized object.</returns>
    public string SerializeLegacy(char prefix = '&')
    {
        return ComponentLegacySerializer.Serialize(this, prefix);
    }

    /// <summary>
    /// Serializes the current component to JSON format.
    /// </summary>
    /// <returns>Returns a JsonNode representing the serialized component.</returns>
    public JsonNode SerializeJson()
    {
        return ComponentJsonSerializer.Serialize(this);
    }

    /// <summary>
    /// Serializes the current component into NBT format.
    /// </summary>
    /// <returns>Returns the serialized NBT tag representation of the component.</returns>
    public NbtTag SerializeNbt()
    {
        return ComponentNbtSerializer.Serialize(this);
    }

    /// <summary>
    /// Serializes the current component into SNBT format.
    /// </summary>
    /// <returns>Returns the serialized data in SNBT format.</returns>
    public string SerializeSnbt()
    {
        return NbtStringSerializer.Serialize(SerializeNbt());
    }

    /// <summary>
    /// Converts the object to its string representation by serializing it to SNBT format.
    /// version.
    /// </summary>
    /// <returns>Returns the string representation of the serialized NBT data.</returns>
    public override string ToString() => SerializeSnbt();
}
