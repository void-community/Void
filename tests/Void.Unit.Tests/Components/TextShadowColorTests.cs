using Void.Minecraft.Components.Text;
using Void.Minecraft.Components.Text.Colors;
using Void.Minecraft.Components.Text.Serializers;
using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.Tags;
using Xunit;

namespace Void.Unit.Tests.Components;

public class TextShadowColorTests
{
    private static readonly TextShadowColor HalfTransparentOrange = new(Alpha: 127, Red: 255, Green: 170, Blue: 1);

    [Fact]
    public void NumberOfTheServerReachesThePlayer()
    {
        var component = Component.DeserializeNbt(new NbtCompound { ["text"] = new NbtString("a"), ["shadow_color"] = new NbtInt(0x7FFFAA01) });

        Assert.Equal(HalfTransparentOrange, component.Formatting.ShadowColor);
        Assert.Equal(0x7FFFAA01, Assert.IsType<NbtInt>(Assert.IsType<NbtCompound>(component.SerializeNbt())["shadow_color"]).Value);
    }

    [Fact]
    public void ListHoldsRedGreenBlueAndAlpha()
    {
        // An official server reads this list as 0x7FFF7F00
        var list = new NbtList([new NbtFloat(1), new NbtFloat(0.5f), new NbtFloat(0), new NbtFloat(0.5f)], NbtTagType.Float);
        var component = Component.DeserializeNbt(new NbtCompound { ["text"] = new NbtString("a"), ["shadow_color"] = list });

        Assert.Equal(new TextShadowColor(Alpha: 127, Red: 255, Green: 127, Blue: 0), component.Formatting.ShadowColor);
    }

    [Fact]
    public void ListCanHoldAnyNumbersButOnlyFour()
    {
        Assert.Equal<TextShadowColor>(0x7FFF0000, Component.DeserializeSnbt("{text:a,shadow_color:[1.0d,0.0d,0.0d,0.5d]}").Formatting.ShadowColor);
        Assert.Null(Component.DeserializeSnbt("{text:a,shadow_color:[1.0f,0.0f,0.0f]}").Formatting.ShadowColor);
        Assert.Null(Component.DeserializeSnbt("{text:a,shadow_color:[1.0f,0.0f,0.0f,0.5f,1.0f]}").Formatting.ShadowColor);
        Assert.Null(Component.DeserializeSnbt("{text:a,shadow_color:[a,b,c,d]}").Formatting.ShadowColor);
    }

    // JSON numbers are read as the smallest type that holds them
    [Theory]
    [InlineData("0", 0)]
    [InlineData("-1", -1)]
    [InlineData("2147418112", 0x7FFF0000)]
    [InlineData("4294901760", unchecked((int)0xFFFF0000))]
    [InlineData("[0,0,0,0]", 0)]
    [InlineData("[1,0,0,1]", unchecked((int)0xFFFF0000))]
    [InlineData("[1,0,0,0.5]", 0x7FFF0000)]
    public void ReadsColorsInJson(string color, int expected)
    {
        Assert.Equal<TextShadowColor>(expected, ComponentJsonSerializer.Deserialize($$"""{"text":"a","shadow_color":{{color}}}""").Formatting.ShadowColor);
    }

    [Fact]
    public void ComponentsOfAColorAreFromZeroToOne()
    {
        float[] components = HalfTransparentOrange;

        Assert.Equal([127 / 255f, 1f, 170 / 255f, 1 / 255f], components);
    }
}
