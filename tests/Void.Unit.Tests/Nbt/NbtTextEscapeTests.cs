using System.Data;
using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.Tags;
using Xunit;

namespace Void.Unit.Tests.Nbt;

public class NbtTextEscapeTests
{
    [Theory]
    [InlineData(@"{a:""x\ny""}", "x\ny")]
    [InlineData(@"{a:""\r\t\b\f\s""}", "\r\t\b\f ")]
    [InlineData(@"{a:'\x41\u00e9\U0001f600z'}", "A\u00e9\U0001f600z")]
    [InlineData(@"{a:'\ud83d\ude00'}", "\U0001f600")]
    [InlineData(@"{a:'\U0010ffff'}", "\U0010ffff")]
    [InlineData(@"{a:""\""\'\\n""}", "\"'\\n")]
    public void ReadsEscapedCharacters(string text, string expected)
    {
        var compound = Assert.IsType<NbtCompound>(NbtTag.Parse(text));

        Assert.Equal(expected, Assert.IsType<NbtString>(compound["a"]).Value);
        Assert.Equal(compound.ToString(), NbtTag.Parse(compound.ToString()).ToString());
    }

    [Theory]
    [InlineData(@"{a:""\x4""}")]
    [InlineData(@"{a:""\u00g0""}")]
    [InlineData(@"{a:""\u 041""}")]
    [InlineData(@"{a:""\U00110000""}")]
    [InlineData(@"{a:""\UFFFFFFFF""}")]
    [InlineData(@"{a:""\u00")]
    public void RejectsInvalidCodes(string text)
    {
        Assert.Throws<SyntaxErrorException>(() => NbtTag.Parse(text));
    }

    [Fact]
    public void ReadsTheEmptyNameItWrites()
    {
        var text = new NbtCompound { [""] = new NbtInt(1), ["a"] = new NbtInt(2) }.ToString();

        Assert.Equal("""{"":1,a:2}""", text);
        Assert.Equal(text, NbtTag.Parse(text).ToString());
    }
}
