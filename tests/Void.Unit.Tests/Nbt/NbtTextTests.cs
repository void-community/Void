using System.Data;
using System.Linq;
using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.Tags;
using Xunit;

namespace Void.Unit.Tests.Nbt;

public class NbtTextTests
{
    [Theory]
    [InlineData("[]", 0)]
    [InlineData("[1]", 1)]
    [InlineData(" [ 1 , 2 ] ", 2)]
    [InlineData("[{a:1},{a:2},{a:3}]", 3)]
    [InlineData("[[1,2],[3]]", 2)]
    public void ParsesAListThatIsNotInsideAnotherTag(string text, int count)
    {
        var list = Assert.IsType<NbtList>(NbtTag.Parse(text));
        var nestedList = Assert.IsType<NbtList>(Assert.IsType<NbtCompound>(NbtTag.Parse($"{{a:{text}}}"))["a"]);

        Assert.Equal(count, list.Data.Count());
        Assert.Equal(nestedList.ToString(), $"a:{list}");
    }

    [Theory]
    [InlineData("[")]
    [InlineData("[1")]
    [InlineData("[1 2]")]
    [InlineData("[I;1,2]")]
    public void RejectsTextThatIsNotAList(string text)
    {
        Assert.Throws<SyntaxErrorException>(() => NbtTag.Parse(text));
    }
}
