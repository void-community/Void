using System.Linq;
using System.Text.Json.Nodes;
using Void.Minecraft.Components.Text;
using Void.Minecraft.Components.Text.Properties.Content;
using Void.Minecraft.Components.Text.Serializers;
using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.Tags;
using Xunit;

namespace Void.Unit.Tests.Components;

public class TranslationArgumentsTests
{
    // "/xp add" with several players, each other type of number that a server writes, and a list in the list, which the game reads as well
    public static TheoryData<NbtTag, NbtTag[], string> Arguments => new()
    {
        { new NbtList([new NbtInt(5), new NbtInt(2)], NbtTagType.Int), [new NbtInt(5), new NbtInt(2)], "[5,2]" },
        { new NbtList([new NbtByte(true), new NbtByte(false)], NbtTagType.Byte), [new NbtByte(true), new NbtByte(false)], "[1,0]" },
        { new NbtList([new NbtShort(300), new NbtShort(-301)], NbtTagType.Short), [new NbtShort(300), new NbtShort(-301)], "[300,-301]" },
        { new NbtList([new NbtFloat(1.5f), new NbtFloat(-2.25f)], NbtTagType.Float), [new NbtFloat(1.5f), new NbtFloat(-2.25f)], "[1.5,-2.25]" },
        { new NbtList([new NbtDouble(1.5), new NbtDouble(-2.25)], NbtTagType.Double), [new NbtDouble(1.5), new NbtDouble(-2.25)], "[1.5,-2.25]" },
        { new NbtByteArray([1, 0]), [new NbtByte(true), new NbtByte(false)], "[1,0]" },
        { new NbtIntArray([5, 2]), [new NbtInt(5), new NbtInt(2)], "[5,2]" },
        { new NbtLongArray([5000000000, -2]), [new NbtLong(5000000000), new NbtLong(-2)], "[5000000000,-2]" },
        { new NbtList([List], NbtTagType.List), [List], """[["a","b"]]""" }
    };

    private static NbtList List { get; } = new([new NbtString("a"), new NbtString("b")], NbtTagType.String);

    [Theory]
    [MemberData(nameof(Arguments))]
    public void KeepsArgumentsThatAreNotTexts(NbtTag with, NbtTag[] values, string json)
    {
        var component = Component.DeserializeNbt(new NbtCompound { ["translate"] = new NbtString("commands.experience.add.levels.success.multiple"), ["with"] = with });
        var arguments = Assert.IsType<TranslatableContent>(component.Content).With ?? [];

        Assert.Equal(values, arguments.Select(argument => Assert.IsType<LiteralContent>(argument.Content).Value));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), ComponentJsonSerializer.Serialize(component)["with"]));
    }

    [Fact]
    public void ReadsTextsAsTexts()
    {
        var component = Component.DeserializeNbt(new NbtCompound { ["translate"] = new NbtString("commands.message.display.incoming"), ["with"] = List });
        var arguments = Assert.IsType<TranslatableContent>(component.Content).With ?? [];

        Assert.Equal(["a", "b"], arguments.Select(argument => Assert.IsType<TextContent>(argument.Content).Value));
    }
}
