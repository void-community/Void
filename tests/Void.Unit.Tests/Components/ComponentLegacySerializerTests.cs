using Void.Minecraft.Components.Text;
using Xunit;

namespace Void.Unit.Tests.Components;

public class ComponentLegacySerializerTests
{
    [Theory]
    [InlineData("&x&Fhello world", "&x&Fhello world")]
    [InlineData("&x&1&2&3&4&5hello", "&x&5hello")]
    [InlineData("&x&1&2&3&4&5&zhello", "&x&5&zhello")]
    [InlineData("&x&1&2&3&4&5!", "&x&5!")]
    [InlineData("&x&1", "&x")]
    public void IncompleteHexColorsDoNotStartAColor(string source, string expected)
    {
        // Valid codes after the x still apply, so the last one colors the rest
        Assert.Equal(expected, Component.DeserializeLegacy(source).SerializeLegacy());
    }

    [Fact]
    public void CompleteColorsAreRead()
    {
        var component = Component.DeserializeLegacy("&x&1&2&A&b&5&6hello&x&1&2&3&4&5&6");

        Assert.Equal("hello", component.AsText);
        Assert.Equal("#12ab56", component.Formatting.Color?.Name, ignoreCase: true);
    }
}
