using System;
using System.Text.Json.Nodes;
using Void.Minecraft.Components.Text.Colors;
using Void.Minecraft.Components.Text.Serializers;
using Void.Minecraft.Components.Text.Transformers;
using Void.Minecraft.Nbt.Tags;
using Void.Minecraft.Network;
using Xunit;

namespace Void.Unit.Tests.Components;

public class TextColorTests
{
    [Theory]
    [InlineData("reset")]
    [InlineData("#ggg")]
    [InlineData("#gggggg")]
    [InlineData("")]
    public void ComponentIgnoresAnUnknownColor(string color)
    {
        var component = ComponentJsonSerializer.Deserialize(new JsonObject { ["text"] = "a", ["color"] = color, ["bold"] = true });

        Assert.Equal("a", component.AsText);
        Assert.Null(component.Formatting.Color);
        Assert.True(component.Formatting.IsBold);
        Assert.Throws<ArgumentException>(() => TextColor.FromString(color));
    }

    [Fact]
    public void ColorsThatAreNoTextStayAsTheyAre()
    {
        var json = ComponentJsonTransformers.Apply(new JsonObject { ["text"] = "a", ["color"] = 1 }, ProtocolVersion.MINECRAFT_1_15_2, ProtocolVersion.MINECRAFT_1_16);
        json = ComponentJsonTransformers.Apply(json, ProtocolVersion.MINECRAFT_1_16, ProtocolVersion.MINECRAFT_1_15_2);

        Assert.Equal(1, json["color"]?.GetValue<int>());
    }

    [Theory]
    [InlineData("reset", "white", "white")]
    [InlineData("red", "red", "red")]
    [InlineData("RED", "RED", "red")]
    [InlineData("#FF5554", "#FF5554", "red")]
    [InlineData("unknown", "unknown", "unknown")]
    public void ColorsAreConvertedBetweenOldAndNewGames(string color, string upgraded, string downgraded)
    {
        var json = ComponentJsonTransformers.Apply(new JsonObject { ["text"] = "", ["extra"] = new JsonArray(new JsonObject { ["text"] = "a", ["color"] = color }) }, ProtocolVersion.MINECRAFT_1_15_2, ProtocolVersion.MINECRAFT_1_16);
        Assert.Equal(upgraded, json["extra"]?[0]?["color"]?.GetValue<string>());

        json = ComponentJsonTransformers.Apply(json, ProtocolVersion.MINECRAFT_1_16, ProtocolVersion.MINECRAFT_1_15_2);
        Assert.Equal(downgraded, json["extra"]?[0]?["color"]?.GetValue<string>());

        var tag = Assert.IsType<NbtCompound>(ComponentNbtTransformers.Apply(new NbtCompound { ["text"] = new NbtString("a"), ["color"] = new NbtString(color) }, ProtocolVersion.MINECRAFT_1_15_2, ProtocolVersion.MINECRAFT_1_16));
        Assert.Equal(upgraded, Assert.IsType<NbtString>(tag["color"]).Value);

        tag = Assert.IsType<NbtCompound>(ComponentNbtTransformers.Apply(tag, ProtocolVersion.MINECRAFT_1_16, ProtocolVersion.MINECRAFT_1_15_2));
        Assert.Equal(downgraded, Assert.IsType<NbtString>(tag["color"]).Value);
    }
}
