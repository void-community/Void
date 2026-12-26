using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.Tags;
using Xunit;

namespace Void.Unit.Tests.Nbt;

public class NbtTextQuoteTests
{
    [Fact]
    public void WritesTextWithQuotesAsTheGameReadsIt()
    {
        // Up to 1.21.4, the name and the lore of an item are JSON.
        var item = new NbtCompound { ["Name"] = new NbtString("""{"text":"a\\b"}"""), ["Lore"] = new NbtList([new NbtString("""{"text":"c"}""")], NbtTagType.String), ["a \"key\""] = new NbtInt(1) };
        var text = item.ToString();

        Assert.Equal("""{Name:"{\"text\":\"a\\\\b\"}",Lore:["{\"text\":\"c\"}"],"a \"key\"":1}""", text);
        Assert.Equal(text, NbtTag.Parse(text).ToString());

        var name = Assert.IsType<NbtCompound>(NbtTag.Parse(text))["Name"];
        Assert.Equal("""{"text":"a\\b"}""", Assert.IsType<NbtString>(name).Value);
    }

    [Theory]
    [InlineData("""{a:[";x"]}""")]
    [InlineData("""{a:[';x']}""")]
    public void ReadsAListWhoseFirstTextStartsWithASemicolon(string text)
    {
        Assert.Equal("""{a:[";x"]}""", NbtTag.Parse(text).ToString());
    }

    [Fact]
    public void ReadsAnArrayOfNumbers()
    {
        Assert.IsType<NbtIntArray>(Assert.IsType<NbtCompound>(NbtTag.Parse("{a:[I;1]}"))["a"]);
    }
}
