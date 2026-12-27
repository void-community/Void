using Void.Minecraft.Nbt.SharpNBT.Tags;
using Xunit;

namespace Void.Unit.Tests.Nbt;

public class SharpNbtTagTests
{
    [Theory]
    [InlineData(300, 300)]
    [InlineData(-5, -5)]
    [InlineData(ushort.MaxValue, -1)]
    public void ShortTagKeepsTheValueOfAnInteger(int value, short expected)
    {
        Assert.Equal(expected, new ShortTag("value", value).Value);
    }

    [Fact]
    public void ByteArrayTagWithACapacityIsAByteArray()
    {
        Assert.Equal(TagType.ByteArray, new ByteArrayTag("value", 4).Type);
    }
}
