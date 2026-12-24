using System;
using Void.Minecraft.Nbt.SharpNBT;
using Void.Minecraft.Nbt.SharpNBT.Tags;
using Xunit;

namespace Void.Unit.Tests.Nbt;

public class NbtErrorMessageTests
{
    [Fact]
    public void NamesTheErrorInTheText()
    {
        var list = new ListTag(name: null, TagType.Int);
        var exception = Assert.Throws<ArrayTypeMismatchException>(() => list.Add(new StringTag(name: null, "a")));

        Assert.Equal("Incorrect tag type added to this collection.", exception.Message);
    }

    [Fact]
    public void DescribesATag()
    {
        Assert.Equal("TAG_List(\"numbers\"): [2 entries]", new ListTag("numbers", TagType.Int, [new IntTag(name: null, 1), new IntTag(name: null, 2)]).ToString());
    }
}
