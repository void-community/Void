using Void.Minecraft.Components.Text;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Players;

namespace Void.Minecraft.Events;

/// <summary>
/// Represents a player kick event whose reason is supplied as a Minecraft text <see cref="Component"/>.
/// </summary>
/// <param name="Player">The player being kicked.</param>
/// <param name="Reason">The optional kick reason; <see langword="null" /> uses the implementation's default message.</param>
public record MinecraftPlayerKickEvent(IPlayer Player, Component? Reason = null) : PlayerKickEvent(Player)
{
    /// <summary>
    /// Gets or sets the kick reason that Minecraft players see, which listeners can replace before the player is disconnected.
    /// </summary>
    public Component? Reason { get; set; } = Reason;

    /// <summary>
    /// Gets or sets <see cref="Reason"/> as legacy text. Listeners that replace it replace <see cref="Reason"/> with that text, which can't hold
    /// the translations, nested texts and events of a text component.
    /// </summary>
    /// <value>The kick reason as legacy text, or <see langword="null" /> to use the implementation's default message.</value>
    public override string? Text
    {
        get => Reason?.SerializeLegacy();
        set => Reason = value is null ? null : Component.DeserializeLegacy(value);
    }
}
