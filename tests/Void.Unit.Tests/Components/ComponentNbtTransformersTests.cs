using System;
using System.Text.Json.Nodes;
using Void.Minecraft.Components.Text.Transformers;
using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.Serializers.Json;
using Void.Minecraft.Nbt.Tags;
using Xunit;

namespace Void.Unit.Tests.Components;

public class ComponentNbtTransformersTests
{
    [Theory]
    [InlineData("""{"hoverEvent":{"action":"show_text","contents":"a"}}""", """{"hover_event":{"action":"show_text","value":"a"}}""")]
    [InlineData("""{"hoverEvent":{"action":"show_item","contents":"minecraft:stone"}}""", """{"hover_event":{"action":"show_item","id":"minecraft:stone"}}""", """{"hoverEvent":{"action":"show_item","contents":{"id":"minecraft:stone"}}}""")]
    [InlineData("""{"hoverEvent":{"action":"show_item","contents":{"id":"minecraft:stone","count":3}}}""", """{"hover_event":{"action":"show_item","id":"minecraft:stone","count":3}}""")]
    [InlineData("""{"hoverEvent":{"action":"show_entity","contents":{"id":"x","type":"minecraft:pig","name":"Pig"}}}""", """{"hover_event":{"action":"show_entity","uuid":"x","id":"minecraft:pig","name":"Pig"}}""")]
    [InlineData("""{"clickEvent":{"action":"run_command","value":"/help"}}""", """{"click_event":{"action":"run_command","command":"/help"}}""")]
    [InlineData("""{"clickEvent":{"action":"change_page","value":"2"}}""", """{"click_event":{"action":"change_page","page":2}}""")]
    public void ConvertsEventsBetween1_21_4And1_21_5(string older, string newer, string? olderAgain = null)
    {
        AssertConverted(newer, older, ComponentNbtTransformers.Upgrade_v1_21_4_to_v1_21_5);
        AssertConverted(olderAgain ?? older, newer, ComponentNbtTransformers.Downgrade_v1_21_5_to_v1_21_4);
    }

    [Fact]
    public void UpgradesTextsInsideOtherTexts()
    {
        const string Older = """{"hoverEvent":{"action":"show_text","value":{"text":"a","color":"reset"}}}""";
        const string Newer = """{"hoverEvent":{"action":"show_text","contents":{"text":"a","color":"white"}}}""";

        AssertConverted($$"""{"extra":[{{Newer}}],"with":[{{Newer}}]}""", $$"""{"extra":[{{Older}}],"with":[{{Older}}]}""", ComponentNbtTransformers.Upgrade_v1_15_2_to_v1_16);
    }

    [Fact]
    public void DowngradesTheTextOfAHoverEvent()
    {
        AssertConverted("""{"hoverEvent":{"action":"show_text","value":{"text":"a","color":"red"}}}""", """{"hoverEvent":{"action":"show_text","contents":{"text":"a","color":"#FF5554"}}}""", ComponentNbtTransformers.Downgrade_v1_16_to_v1_15_2);
    }

    [Fact]
    public void KeepsItemsAsTextFor1_16()
    {
        const string Item = """{"hoverEvent":{"action":"show_item","value":"{id:\"minecraft:stone\"}"}}""";

        AssertConverted(Item, Item, ComponentNbtTransformers.Upgrade_v1_15_2_to_v1_16);
        AssertConverted(Item, """{"hoverEvent":{"action":"show_item","contents":{"id":"minecraft:stone"},"value":"{id:\"minecraft:stone\"}"}}""", ComponentNbtTransformers.Upgrade_v1_15_2_to_v1_16);
    }

    [Fact]
    public void UpgradesTextsInLists()
    {
        var list = new NbtList([new NbtString("a")], NbtTagType.String);
        var upgraded = Assert.IsType<NbtCompound>(ComponentNbtTransformers.Upgrade_v1_15_2_to_v1_16(new NbtCompound { ["with"] = list, ["extra"] = list with { } }));

        Assert.All([upgraded["with"], upgraded["extra"]], converted => Assert.Equal(NbtTagType.Compound, Assert.IsType<NbtList>(converted).DataType));
    }

    [Fact]
    public void LeavesOutItemsThatOlderGamesReadAsText()
    {
        AssertConverted("""{"text":"T"}""", """{"text":"T","hoverEvent":{"action":"show_item","contents":{"id":"minecraft:stone"}}}""", ComponentNbtTransformers.Downgrade_v1_16_to_v1_15_2);
    }

    [Fact]
    public void WritesEntityIdsAsTextFor1_20_2()
    {
        var contents = new NbtCompound { ["id"] = new NbtIntArray([0x5F8EB73B, 0x25BE4C5A, unchecked((int)0xA50FD27D), 0x65E30CA0]) };
        var component = new NbtCompound { ["hoverEvent"] = new NbtCompound { ["action"] = new NbtString("show_entity"), ["contents"] = contents } };

        ComponentNbtTransformers.Downgrade_v1_20_3_to_v1_20_2(component);

        Assert.Equal("5f8eb73b-25be-4c5a-a50f-d27d65e30ca0", Assert.IsType<NbtString>(contents["id"]).Value);

        // An array of another length is no ID
        contents["id"] = new NbtIntArray([1, 2, 3]);
        ComponentNbtTransformers.Downgrade_v1_20_3_to_v1_20_2(component);

        Assert.IsType<NbtIntArray>(contents["id"]);

        // Only entities have an ID in this place
        contents["id"] = new NbtIntArray([1, 2, 3, 4]);
        Assert.IsType<NbtCompound>(component["hoverEvent"])["action"] = new NbtString("show_item");
        ComponentNbtTransformers.Downgrade_v1_20_3_to_v1_20_2(component);

        Assert.IsType<NbtIntArray>(contents["id"]);
    }

    private static void AssertConverted(string expected, string json, Func<NbtTag, NbtTag> transform)
    {
        var converted = NbtJsonSerializer.Serialize(transform(NbtJsonSerializer.Deserialize(Assert.IsType<JsonObject>(JsonNode.Parse(json)))));

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), converted), converted.ToJsonString());
    }
}
