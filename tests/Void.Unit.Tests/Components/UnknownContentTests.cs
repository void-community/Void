using System.Text.Json.Nodes;
using Void.Minecraft.Components.Text.Properties.Content;
using Void.Minecraft.Components.Text.Serializers;
using Xunit;

namespace Void.Unit.Tests.Components;

public class UnknownContentTests
{
    [Theory]
    [InlineData("""{"sprite":"minecraft:block/stone","color":"red","extra":[{"text":"a"}]}""", "a")]
    [InlineData("""{"object":"atlas","atlas":"minecraft:items","sprite":"minecraft:item/apple"}""", "")]
    [InlineData("""{"player":{"name":"Steve"},"hat":false}""", "")]
    public void KeepsContentsOfNewerGames(string json, string text)
    {
        var component = ComponentJsonSerializer.Deserialize(json);

        Assert.IsType<UnknownContent>(component.Content);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), ComponentJsonSerializer.Serialize(component)));
        Assert.Equal(text, component.AsText);
    }

    [Fact]
    public void FormattingAndEventsAreNoContent()
    {
        var component = ComponentJsonSerializer.Deserialize("""{"sprite":"minecraft:block/stone","color":"red","font":"minecraft:uniform","bold":true,"italic":true,"underlined":true,"strikethrough":true,"obfuscated":true,"shadow_color":1,"insertion":"a","click_event":{"action":"run_command","command":"/a"},"hover_event":{"action":"show_text","value":"a"},"extra":["a"]}""");

        Assert.Equal(["sprite"], Assert.IsType<UnknownContent>(component.Content).Data.Fields.Keys);
    }

    [Theory]
    [InlineData("""{"color":"red","extra":["a"]}""")]
    [InlineData("""{"text":"","extra":["a"]}""")]
    public void EmptyTextIsNoUnknownContent(string json)
    {
        Assert.Equal(new TextContent(string.Empty), ComponentJsonSerializer.Deserialize(json).Content);
    }
}
