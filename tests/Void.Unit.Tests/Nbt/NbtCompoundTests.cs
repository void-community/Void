using System;
using Void.Minecraft.Nbt.Tags;
using Xunit;

namespace Void.Unit.Tests.Nbt;

public class NbtCompoundTests
{
    [Fact]
    public void TakesAnEqualValueForTheSameKey()
    {
        var tag = new NbtString("red");
        var compound = new NbtCompound { ["color"] = tag };

        compound["color"] = tag;
        compound["color"] = new NbtString("red");

        Assert.NotSame(tag, compound["color"]);
        Assert.Equal("{color:\"red\"}", compound.ToString());
    }

    [Fact]
    public void RefusesATagThatHasAnotherKey()
    {
        var tag = new NbtString("red");
        var compound = new NbtCompound { ["color"] = tag };

        Assert.Throws<InvalidOperationException>(() => compound["other"] = tag);

        // An equal tag that isn't the same one can have another key
        compound["other"] = new NbtString("red") { Name = "color" };
        Assert.Equal("{color:\"red\",other:\"red\"}", compound.ToString());
    }
}
