using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.Serializers.Json;
using Void.Minecraft.Nbt.Tags;
using Xunit;

namespace Void.Unit.Tests.Json;

public class NbtTagNumberAdapterTests
{
    [Theory]
    [InlineData("127", NbtTagType.Byte)]
    [InlineData("128", NbtTagType.Short)]
    [InlineData("255", NbtTagType.Short)]
    [InlineData("-1", NbtTagType.Byte)]
    [InlineData("-128", NbtTagType.Byte)]
    [InlineData("-129", NbtTagType.Short)]
    public void ReadsANumberAsTheSmallestTypeThatHoldsIt(string json, NbtTagType type)
    {
        var tag = NbtJsonSerializer.Deserialize(json);

        Assert.Equal(type, tag.Type);
        Assert.Equal(json, NbtJsonSerializer.Serialize(tag).ToJsonString());
    }

    [Fact]
    public void WritesTheBytesOfAnArrayAsTheNumbersTheyStandFor()
    {
        Assert.Equal("[-1,1,-128]", NbtJsonSerializer.Serialize(new NbtByteArray([0xFF, 0x01, 0x80])).ToJsonString());
    }
}
