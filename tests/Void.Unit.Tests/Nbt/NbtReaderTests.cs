using System;
using System.Data;
using System.IO;
using System.Linq;
using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.SharpNBT;
using Void.Minecraft.Nbt.SharpNBT.Tags;
using Void.Minecraft.Nbt.Tags;
using Xunit;

namespace Void.Unit.Tests.Nbt;

public class NbtReaderTests
{
    // Each holds the next one: a list of one list, and a compound with one compound without a name.
    private static readonly byte[] List = [9, 0, 0, 0, 1];
    private static readonly byte[] Compound = [10, 0, 0];

    // The innermost: an empty list, and an empty compound.
    private static readonly byte[] EmptyList = [0, 0, 0, 0, 0];
    private static readonly byte[] EmptyCompound = [0];

    [Fact]
    public void ReadsTagsNestedAsDeepAsTheGameReads()
    {
        AssertRead(Nest(tag: 9, List, EmptyList, depth: 513));
        AssertRead(Nest(tag: 10, Compound, EmptyCompound, depth: 513));

        // An array of numbers (bytes, ints or longs) holds no tags, so it isn't a level of its own.
        foreach (var array in new byte[] { 7, 11, 12 })
            AssertRead([9, .. Enumerable.Repeat(List, 512).SelectMany(list => list), array, 0, 0, 0, 1, 0, 0, 0, 0]);

        // Tags next to each other don't add up.
        AssertRead([9, 9, 0, 0, 4, 0, .. Enumerable.Repeat(EmptyList, 1024).SelectMany(list => list)]);
        AssertRead([9, 10, 0, 0, 4, 0, .. Enumerable.Repeat(EmptyCompound, 1024).SelectMany(compound => compound)]);

        static void AssertRead(byte[] data)
        {
            Assert.Equal(data.Length, NbtTag.Parse(data, out _, readName: false));
        }
    }

    // Files are read by TagReader itself, which reads nested tags in a method of its own
    [Fact]
    public void ReadsTagsOfFilesNestedAsDeepAsTheGameReads()
    {
        AssertRead(Nest(tag: 9, List, EmptyList, depth: 513));
        AssertRead([9, 9, 0, 0, 4, 0, .. Enumerable.Repeat(EmptyList, 1024).SelectMany(list => list)]);
        Assert.Throws<FormatException>(() => AssertRead(Nest(tag: 9, List, EmptyList, depth: 514)));

        static void AssertRead(byte[] data)
        {
            using var stream = new MemoryStream(data);
            using var reader = new TagReader(stream, FormatOptions.Java);

            Assert.IsType<ListTag>(reader.ReadTag(named: false));
            Assert.Equal(data.Length, stream.Position);
        }
    }

    [Theory]
    [InlineData(514)]
    [InlineData(100_000)]
    public void RejectsTagsNestedDeeperThanTheGameReads(int depth)
    {
        var lists = Nest(tag: 9, List, EmptyList, depth);

        Assert.Throws<FormatException>(() => NbtTag.Parse(lists, out _, readName: false));
        Assert.Throws<FormatException>(() => NbtTag.Parse(Nest(tag: 10, Compound, EmptyCompound, depth), out _, readName: false));

        using var stream = new MemoryStream([.. lists, .. Nest(tag: 9, List, EmptyList, depth: 513)]);
        using var reader = new NbtReader(stream, FormatOptions.Java);
        AssertRefusesOnlyTheFirst(() => reader.ReadTag(named: false));

        // The base class reads nested tags in a method of its own
        AssertRefusesOnlyTheFirst(() => ((TagReader)reader).ReadTag(named: false));

        void AssertRefusesOnlyTheFirst(Func<Tag> read)
        {
            stream.Position = 0;
            Assert.Throws<FormatException>(read);

            stream.Position = lists.Length;
            Assert.IsType<ListTag>(read());
        }
    }

    [Fact]
    public void ParsesTextNestedAsDeepAsBinaryTags()
    {
        Assert.IsType<NbtCompound>(NbtTag.Parse(NestText("[", "]", depth: 513)));
        Assert.IsType<NbtCompound>(NbtTag.Parse(NestText("{a:", "}", depth: 513)));

        // Tags next to each other don't add up.
        Assert.IsType<NbtCompound>(NbtTag.Parse($"{{a:[{string.Join(',', Enumerable.Repeat("{}", 1024))}]}}"));
    }

    // Old servers send such text in chat messages, in the item or entity that hovering shows.
    [Theory]
    [InlineData(514)]
    [InlineData(100_000)]
    public void RejectsTextNestedDeeperThanBinaryTags(int depth)
    {
        Assert.Throws<SyntaxErrorException>(() => NbtTag.Parse(NestText("[", "]", depth)));
        Assert.Throws<SyntaxErrorException>(() => NbtTag.Parse(NestText("{a:", "}", depth)));
    }

    private static byte[] Nest(byte tag, byte[] outer, byte[] innermost, int depth)
    {
        // Each compound has an end tag after the one it holds. Lists have none.
        var endTags = new byte[tag is 10 ? depth - 1 : 0];

        return [tag, .. Enumerable.Repeat(outer, depth - 1).SelectMany(bytes => bytes), .. innermost, .. endTags];
    }

    /// <summary>A compound whose only tag holds the others, each inside the one before.</summary>
    private static string NestText(string start, string end, int depth)
    {
        return $"{{a:{string.Concat(Enumerable.Repeat(start, depth - 1))}{(start is "[" ? "" : "1")}{string.Concat(Enumerable.Repeat(end, depth - 1))}}}";
    }
}
