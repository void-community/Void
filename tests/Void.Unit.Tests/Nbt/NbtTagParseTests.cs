using System;
using System.IO;
using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.Tags;
using Xunit;

namespace Void.Unit.Tests.Nbt;

public class NbtTagParseTests
{
    // An int tag without a name, whose value is 42
    private static readonly byte[] Tag = [0x03, 0x00, 0x00, 0x00, 0x2A];

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 0)]
    [InlineData(0, 2)]
    [InlineData(3, 2)]
    public void ReadsATagInTheMiddleOfAnArray(int before, int after)
    {
        byte[] data = [.. new byte[before], .. Tag, .. new byte[after]];

        var length = NbtTag.Parse(data.AsMemory(before), out var result, readName: false);

        Assert.Equal(Tag.Length, length);
        Assert.Equal(42, Assert.IsType<NbtInt>(result).Value);
    }

    [Fact]
    public void DoesNotReadPastTheEndOfASlice()
    {
        Assert.Throws<EndOfStreamException>(() => NbtTag.Parse(Tag.AsMemory(0, 3), out _, readName: false));
    }

    [Fact]
    public void ReadsTheLastTagOfAName()
    {
        Assert.Equal("{a:2,b:3}", NbtTag.Parse("{a:1,b:3,a:2}").ToString());
    }

    [Theory]
    [InlineData((byte)'a')]
    [InlineData(null)] // An empty name
    public void ReadsTheLastBinaryTagOfAName(byte? name)
    {
        byte[] prefix = name is { } letter ? [1, 0, 1, letter] : [1, 0, 0];
        byte[] data = [10, 0, 0, .. prefix, 1, .. prefix, 2, 0];

        NbtTag.Parse(data, out var tag);
        Assert.Equal([10, 0, 0, .. prefix, 2, 0], tag.AsStream().ToArray());
    }
}
