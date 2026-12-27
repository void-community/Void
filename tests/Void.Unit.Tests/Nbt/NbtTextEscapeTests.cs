using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.Tags;
using Xunit;

namespace Void.Unit.Tests.Nbt;

public class NbtTextEscapeTests
{
    [Fact]
    public void ReadsTheEmptyNameItWrites()
    {
        var text = new NbtCompound { [""] = new NbtInt(1), ["a"] = new NbtInt(2) }.ToString();

        Assert.Equal("""{"":1,a:2}""", text);
        Assert.Equal(text, NbtTag.Parse(text).ToString());
    }
}
