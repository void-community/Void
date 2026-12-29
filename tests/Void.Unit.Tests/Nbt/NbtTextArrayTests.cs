using System.Data;
using System.Globalization;
using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.Tags;
using Xunit;

namespace Void.Unit.Tests.Nbt;

public class NbtTextArrayTests
{
    [Fact]
    public void ReadsArraysWithNegativeNumbers()
    {
        // The ID of a player head's owner, and bytes as the game writes them.
        var compound = Assert.IsType<NbtCompound>(NbtTag.Parse("{Id:[I;-1509286,1230,-77,+4],b:[B;-1B,2b,-128],l:[L; -9223372036854775808L , 1L ]}"));

        Assert.Equal([-1509286, 1230, -77, 4], Assert.IsType<NbtIntArray>(compound["Id"]).Data);
        Assert.Equal([255, 2, 128], Assert.IsType<NbtByteArray>(compound["b"]).Data);
        Assert.Equal([long.MinValue, 1], Assert.IsType<NbtLongArray>(compound["l"]).Data);

        // The proxy can read what it writes.
        Assert.Equal(compound.ToString(), NbtTag.Parse(compound.ToString()).ToString());
    }

    [Fact]
    public void WritesBytesAsTheGameDoes()
    {
        // The game only reads bytes from -128 to 127.
        Assert.Equal("{a:-1B,b:[B;-128b,127b]}", new NbtCompound { ["a"] = new NbtByte(255), ["b"] = new NbtByteArray([128, 127]) }.ToString());
    }

    [Fact]
    public void WritesNumbersInEverySystemLanguage()
    {
        const string text = "{a:-1B,b:-2S,c:-3,d:-4L,e:-1.5F,f:-2.5D,g:[B;-1b],h:[I;-2],i:[L;-3l],j:[-1B],k:[-2S],l:[-3],m:[-4L],n:[-1.5F],o:[-2.5D]}";
        var compound = NbtTag.Parse(text);
        var culture = CultureInfo.CurrentCulture;

        try
        {
            // Swedish has another minus sign and a decimal comma.
            CultureInfo.CurrentCulture = new CultureInfo("sv-SE") { NumberFormat = { NegativeSign = "\u2212", NumberDecimalSeparator = "," } };
            Assert.Equal(text, compound.ToString());
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void ReadsBytesThatAreTooLargeAsText()
    {
        Assert.Equal("{a:\"128b\",b:\"-129B\"}", NbtTag.Parse("{a:128b,b:-129B}").ToString());
    }

    [Fact]
    public void ReadsAListOfNegativeBytes()
    {
        Assert.Equal("{a:[-1B]}", NbtTag.Parse("{a:[-1B]}").ToString());
    }

    [Theory]
    [InlineData("{a:[I;")]
    [InlineData("{a:[I;x]}")]
    [InlineData("{a:[I;1-2]}")]
    [InlineData("{a:[I;1 2]}")]
    [InlineData("{a:[I;1b-2]}")]
    [InlineData("{a:[I;2147483648]}")]
    [InlineData("{a:[I;-2147483649]}")]
    [InlineData("{a:[B;128]}")]
    [InlineData("{a:[B;-129]}")]
    [InlineData("{a:[1,b]}")]
    public void RejectsInvalidText(string text)
    {
        Assert.Throws<SyntaxErrorException>(() => NbtTag.Parse(text));
    }
}
