using Void.Minecraft.Components.Text;
using Void.Minecraft.Events;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Players;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Events;

public class MinecraftPlayerKickEventTests
{
    private readonly MinecraftPlayerKickEvent _kick = new(StandIn.Create<IPlayer>((_, _) => null), Component.DeserializeLegacy("&cBanned"));

    [Fact]
    public void ListenerThatReplacesTheTextReplacesTheReason()
    {
        // A listener of PlayerKickEvent doesn't know that the kick has a text component
        PlayerKickEvent kick = _kick;
        kick.Text = "&aSee you";

        Assert.Equal("&aSee you", _kick.Reason?.SerializeLegacy());
        Assert.Equal("&aSee you", kick.Text);
    }

    [Fact]
    public void ListenerThatReplacesTheReasonReplacesTheText()
    {
        _kick.Reason = Component.DeserializeLegacy("&aSee you");

        Assert.Equal("&aSee you", _kick.Text);
    }

    [Fact]
    public void ListenerThatRemovesTheTextRemovesTheReason()
    {
        _kick.Text = null;

        Assert.Null(_kick.Reason);
        Assert.Null(_kick.Text);
    }
}
