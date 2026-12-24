using System.Text.Json;

namespace Void.Minecraft.Nbt.SharpNBT.Tags;

/// <summary>
/// A tag that contains a single IEEE-754 double-precision floating point number.
/// </summary>
public class DoubleTag : NumericTag<double>
{
    /// <summary>
    /// Creates a new instance of the <see cref="DoubleTag"/> class with the specified <paramref name="value"/>.
    /// </summary>
    /// <param name="name">The name of the tag, or <see langword="null"/> if tag has no name.</param>
    /// <param name="value">The value to assign to this tag.</param>
    public DoubleTag(string? name, double value) : base(TagType.Double, name, value)
    {
    }

    /// <inheritdoc />
    protected internal override void WriteJson(Utf8JsonWriter writer, bool named = true)
    {
        if (named && Name != null)
        {
            writer.WriteNumber(Name, Value);
        }
        else
        {
            writer.WriteNumberValue(Value);
        }
    }

    /// <inheritdoc cref="object.ToString"/>
    public override string ToString() => $"TAG_Double({PrettyName}): {Value:0.0}";

    /// <summary>
    /// Implicit conversion of this tag to a <see cref="double"/>.
    /// </summary>
    /// <param name="tag">The tag to convert.</param>
    /// <returns>The tag represented as a <see cref="double"/>.</returns>
    public static implicit operator double(DoubleTag tag) => tag.Value;

    /// <inheritdoc />
    public override string Stringify(bool named = true) => Stringify(named, Value, "D");
}
