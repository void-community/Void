using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.Tags;
using Xunit;

namespace Void.Unit.Tests.Nbt;

public class NbtTagNameTests
{
    [Fact]
    public void WritingATagWithoutItsNameKeepsTheName()
    {
        NbtTag tag = new NbtByte(5) { Name = "a" };

        Assert.Equal([1, 5], tag.AsStream(writeName: false).ToArray());
        Assert.Equal("a", tag.Name);
        Assert.Equal([1, 0, 1, (byte)'a', 5], tag.AsStream().ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EndTagIsOneByteWithAndWithoutAName(bool hasName)
    {
        // Servers send it for an item without data.
        NbtTag.Parse(new byte[] { 0 }, out var tag, readName: hasName);

        Assert.Equal([0], tag.AsStream(writeName: hasName).ToArray());
        Assert.Equal([0], tag.AsStream(writeName: !hasName).ToArray());
    }
}
