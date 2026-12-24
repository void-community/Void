using Void.Minecraft.Components.Text;
using Xunit;

namespace Void.Unit.Tests.Components;

public class PlainTextTests
{
    // Servers wrap texts and numbers this way when they are next to formatted texts
    [Theory]
    [InlineData("""{text:"Kicked: ",extra:[{"":"spam"},{text:"!",color:"red"}]}""", "Kicked: spam!")]
    [InlineData("""{text:"",extra:[{"":5},{text:" of "},{"":1.5D}]}""", "5 of 1.5")]
    public void ShowsWrappedValues(string component, string text)
    {
        Assert.Equal(text, Component.DeserializeSnbt(component).AsText);
    }
}
