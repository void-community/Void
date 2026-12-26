using System;
using System.Text;
using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.SharpNBT.Tags;
using Void.Minecraft.Nbt.Tags;
using Xunit;

namespace Void.Unit.Tests.Nbt;

public class NbtStringEncodingTests
{
    [Theory]
    [InlineData("a", "61")]
    [InlineData("\u00e9\u0416\u20ac\ud55c", "C3A9D096E282ACED959C")]
    [InlineData("a\U0001F600\u0416", "61EDA0BDEDB880D096")]
    [InlineData("\0", "C080")]
    public void TextIsEncodedAsInJava(string text, string bytes)
    {
        var data = new NbtString(text).AsStream(writeName: false).ToArray();
        var expected = Convert.FromHexString(bytes);

        Assert.Equal([(byte)NbtTagType.String, 0, (byte)expected.Length, .. expected], data);

        NbtTag.Parse(data, out var tag, readName: false);
        Assert.Equal(text, Assert.IsType<NbtString>(tag).Value);
    }

    // A plugin that cuts a text can leave either half
    [Theory]
    [InlineData('\uD83D', "EDA0BD")]
    [InlineData('\uDE00', "EDB880")]
    public void HalfAnEmojiIsKept(char half, string bytes) => TextIsEncodedAsInJava(half.ToString(), bytes);

    [Fact]
    public void ReadsPlainUtf8()
    {
        // Older versions of the proxy wrote emoji this way.
        byte[] text = Encoding.UTF8.GetBytes("\ud55c\U0001F600");

        NbtTag.Parse((byte[])[(byte)NbtTagType.String, 0, (byte)text.Length, .. text], out var tag, readName: false);
        Assert.Equal("\ud55c\U0001F600", Assert.IsType<NbtString>(tag).Value);
    }

    // The length of a text has two bytes, except in the network format of Bedrock
    [Theory]
    [InlineData('a', 65535, 65535)]
    [InlineData('a', 65536, 0)]
    [InlineData('\u00e9', 32768, 0)]
    [InlineData('\0', 32768, 0)]
    [InlineData('a', 65536, 0, NbtFormatOptions.BedrockFile)]
    [InlineData('a', 65536, 65536, NbtFormatOptions.BedrockNetwork)]
    public void TextThatIsTooLongIsLeftEmpty(char letter, int length, int writtenLength, NbtFormatOptions formatOptions = NbtFormatOptions.Java)
    {
        var compound = new NbtCompound { ["text"] = new NbtString(new string(letter, length)), ["next"] = new NbtString("b") };

        NbtTag.Parse(compound.AsStream(formatOptions, writeName: false).ToArray(), out var tag, readName: false, formatOptions);
        var written = Assert.IsType<NbtCompound>(tag);

        Assert.Equal(new string(letter, writtenLength), Assert.IsType<NbtString>(written["text"]).Value);
        Assert.Equal("b", Assert.IsType<NbtString>(written["next"]).Value);
    }

    [Fact]
    public void CopyKeepsATextThatIsTooLongToWrite()
    {
        var text = new string('a', 65536);
        var compound = new CompoundTag("copied") { new StringTag("text", text), new IntTag("number", -5), new LongArrayTag("numbers", [long.MinValue, 300]) };

        var copy = Assert.IsType<CompoundTag>(compound.Clone());

        Assert.Equal(text, Assert.IsType<StringTag>(copy["text"]).Value);
        Assert.Equal(compound.Stringify(), copy.Stringify());
    }

    [Fact]
    public void BedrockUsesPlainUtf8()
    {
        var data = new NbtString("\U0001F600").AsStream(NbtFormatOptions.LittleEndian, writeName: false).ToArray();

        Assert.Equal(Encoding.UTF8.GetBytes("\U0001F600"), data[^4..]);

        // A null character in Java's encoding, which plain UTF-8 doesn't allow
        NbtTag.Parse((byte[])[(byte)NbtTagType.String, 2, 0, 0xC0, 0x80], out var tag, readName: false, NbtFormatOptions.LittleEndian);
        Assert.Equal("\uFFFD\uFFFD", Assert.IsType<NbtString>(tag).Value);
    }
}
