using Void.Minecraft.Components.Text;
using Xunit;

namespace Void.Unit.Tests.Components;

public class NbtContentTests
{
    [Theory]
    [InlineData("""{nbt:"Items[0].id",block:"~ ~-1 ~"}""")]
    [InlineData("""{nbt:"CustomName",interpret:1B,separator:{text:", "},entity:"@p"}""")]
    [InlineData("""{nbt:"a.b",source:"storage",interpret:0B,storage:"example:a"}""")]
    public void KeepsWhereATextIsReadFrom(string text)
    {
        Assert.Equal(text, Component.DeserializeSnbt(text).SerializeNbt().ToString());
    }
}
