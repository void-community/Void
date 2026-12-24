using System.IO;
using Void.Minecraft.Nbt.SharpNBT;
using Void.Minecraft.Nbt.SharpNBT.Tags;
using Xunit;

namespace Void.Unit.Tests.Nbt;

public class TagReaderTests
{
    [Fact]
    public void ReadsAByteTag()
    {
        using var reader = new TagReader(new MemoryStream([1, 0, 1, (byte)'a', 255]), FormatOptions.Java);
        var tag = Assert.IsType<ByteTag>(reader.ReadTag());

        Assert.Equal("a", tag.Name);
        Assert.Equal(255, tag.Value);
    }

    [Fact]
    public void RefusesAByteTagWithoutItsValue()
    {
        using var reader = new TagReader(new MemoryStream([1, 0, 1, (byte)'a']), FormatOptions.Java);

        Assert.Throws<EndOfStreamException>(() => reader.ReadTag());
    }
}
