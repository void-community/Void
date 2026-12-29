using System.Linq;
using Void.Minecraft.Nbt.SharpNBT;
using Void.Minecraft.Nbt.SharpNBT.Tags;
using Xunit;

namespace Void.Unit.Tests.Nbt;

public class TagCloneTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("name")]
    public void CopyHasTheSameNameAndContent(string? name)
    {
        foreach (var tag in CreateTags(name))
        {
            var copy = Assert.IsAssignableFrom<Tag>(tag.Clone());

            Assert.NotSame(tag, copy);
            Assert.Equal(tag.GetType(), copy.GetType());
            Assert.Equal(name, copy.Name);
            Assert.Equal(tag.Stringify(), copy.Stringify());
        }
    }

    [Fact]
    public void CopyOfATagInAListHasNoName()
    {
        foreach (var (tag, expected) in CreateTags("name").Zip(CreateTags(name: null)))
        {
            var list = new ListTag("list", tag.Type) { tag };
            var copy = Assert.IsAssignableFrom<Tag>(list.Single().Clone());

            Assert.Equal(expected.GetType(), copy.GetType());
            Assert.Null(copy.Name);
            Assert.Equal(expected.Stringify(), copy.Stringify());
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("name")]
    public void CopyOfATagInACompoundKeepsItsName(string name)
    {
        foreach (var tag in CreateTags(name))
        {
            var compound = new CompoundTag("compound") { tag };
            var copy = Assert.IsAssignableFrom<Tag>(compound[name].Clone());

            Assert.Equal(tag.GetType(), copy.GetType());
            Assert.Equal(name, copy.Name);
            Assert.Equal(tag.Stringify(), copy.Stringify());
            Assert.Equal(compound.Stringify(), ((Tag)compound.Clone()).Stringify());
        }
    }

    private static Tag[] CreateTags(string? name) =>
    [
        new ByteTag(name, 1),
        new ShortTag(name, 2),
        new IntTag(name, 3),
        new LongTag(name, 4),
        new FloatTag(name, 5),
        new DoubleTag(name, 6),
        new StringTag(name, "text"),
        new ByteArrayTag(name, [7, 8]),
        new IntArrayTag(name, [9, 10]),
        new LongArrayTag(name, [11, 12]),
        new ListTag(name, TagType.Int) { new IntTag(null, 13) },
        new CompoundTag(name) { new IntTag("child", 14), new ListTag("list", TagType.String) { new StringTag(null, "text") } }
    ];
}
