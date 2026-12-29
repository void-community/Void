using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace Void.Minecraft.Nbt.SharpNBT.Tags;

/// <summary>
/// Base class for NBT tags that contain a fixed-size array of numeric types.
/// </summary>
/// <typeparam name="T">A value type that implements <see cref="INumber{TSelf}"/>.</typeparam>
public abstract class ArrayTag<T> : Tag, IReadOnlyList<T> where T : unmanaged, INumber<T>
{
    /// <summary>
    /// Gets a <see cref="Span{T}"/> over the tag data.
    /// </summary>
    public Span<T> Span => new(array);

    /// <summary>
    /// Gets a <see cref="Memory{T}"/> over the tag data.
    /// </summary>
    public Memory<T> Memory => new(array);

    /// <summary>Initializes an array tag with its tag kind, optional name, and backing array.</summary>
    /// <param name="type">The concrete NBT array tag type.</param>
    /// <param name="name">The optional tag name.</param>
    /// <param name="value">The value of the tag.</param>
    protected ArrayTag(TagType type, string? name, T[] value) : base(type, name)
    {
        array = value;
    }

    /// <inheritdoc />
    public IEnumerator<T> GetEnumerator()
    {
        // ReSharper disable ForCanBeConvertedToForeach
        for (var i = 0; i < array.Length; i++)
            yield return array[i];
        // ReSharper restore ForCanBeConvertedToForeach
    }

    /// <inheritdoc />
    IEnumerator IEnumerable.GetEnumerator() => array.GetEnumerator();

    /// <summary>Copies the entire backing array into a destination array.</summary>
    /// <param name="array">The destination array.</param>
    /// <param name="arrayIndex">The zero-based destination index at which copying begins.</param>
    // ReSharper disable once ParameterHidesMember
    public void CopyTo(T[] array, int arrayIndex) => this.array.CopyTo(array, arrayIndex);

    /// <inheritdoc />
    public int Count => array.Length;

    /// <inheritdoc cref="IList{T}.IndexOf"/>
    public int IndexOf(T item)
    {
        for (var i = 0; i < array.Length; i++)
        {
            if (array[i] == item)
                return i;
        }

        return -1;
    }

    /// <inheritdoc cref="Span{T}.Slice(int,int)"/>
    /// <remarks>This method being defined provides Range indexers for the class.</remarks>
    public Span<T> Slice(int start, int length) => new(array, start, length);

    /// <inheritdoc cref="IList{T}.this"/>
    public T this[int index]
    {
        get => array[index];
        set => array[index] = value;
    }

    /// <summary>
    /// Returns a reference to the underlying memory of this object that is be pinned using the <see langword="fixed"/>
    /// statement.
    /// </summary>
    /// <returns>A reference to the first value in the underlying array.</returns>
    public ref T GetPinnableReference() => ref array[0];

    private protected string Stringify<TValue>(bool named, char prefix, ReadOnlySpan<TValue> values, char? suffix) where TValue : IFormattable
    {
        var sb = new StringBuilder(32 + values.Length * 4);
        if (named)
            sb.Append($"{StringifyName}:");
        sb.Append($"[{prefix};");

        for (var i = 0; i < values.Length; i++)
        {
            if (i > 0)
                sb.Append(',');
            sb.Append(CultureInfo.InvariantCulture, $"{values[i]}");
            if (suffix != null)
                sb.Append(suffix.Value);
        }
        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>
    /// Implicit conversion of an <see cref="ArrayTag{T}"/> to an array of <typeparamref name="T"/>.
    /// </summary>
    /// <param name="tag">The <see cref="ArrayTag{T}"/> to be converted.</param>
    /// <returns>The value of <paramref name="tag"/> as an array of <typeparamref name="T"/>.</returns>
    public static implicit operator T[](ArrayTag<T> tag) => tag.array;

    /// <summary>
    /// Implicit conversion of an <see cref="ArrayTag{T}"/> to a <see cref="Span{T}"/>.
    /// </summary>
    /// <param name="tag">The <see cref="ArrayTag{T}"/> to be converted.</param>
    /// <returns>The value of <paramref name="tag"/> as a <see cref="Span{T}"/>.</returns>
    public static implicit operator Span<T>(ArrayTag<T> tag) => new(tag.array);

    /// <summary>
    /// Implicit conversion of an <see cref="ArrayTag{T}"/> to a <see cref="Memory{T}"/>.
    /// </summary>
    /// <param name="tag">The <see cref="ArrayTag{T}"/> to be converted.</param>
    /// <returns>The value of <paramref name="tag"/> as a <see cref="Memory{T}"/>.</returns>
    public static implicit operator Memory<T>(ArrayTag<T> tag) => new(tag.array);

    private readonly T[] array;
}
