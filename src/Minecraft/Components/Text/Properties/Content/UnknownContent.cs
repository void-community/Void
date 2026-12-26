using Void.Minecraft.Nbt.Tags;

namespace Void.Minecraft.Components.Text.Properties.Content;

/// <summary>Represents a content that no other type describes, such as a sprite. It is written as it was read.</summary>
/// <param name="Data">The fields of the component, without its children, formatting and interactivity.</param>
public record UnknownContent(NbtCompound Data) : IContent
{
    /// <summary>Gets the <c>unknown</c> content discriminator.</summary>
    public string Type => "unknown";
}
