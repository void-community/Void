using Void.Minecraft.Nbt.Tags;

namespace Void.Minecraft.Components.Text.Events.Actions;

/// <summary>Represents a click or hover event with an action or fields that no other type describes. It is written as it was read.</summary>
/// <param name="Data">All fields of the event, including its <c>action</c>.</param>
/// <remarks>Games since Minecraft 1.20.3 refuse a text with an event they don't know, so don't send one to a player on another version.</remarks>
public record UnknownEvent(NbtCompound Data) : IClickEventAction, IHoverEventAction
{
    /// <summary>Gets the action identifier of the event, or an empty string when it has none.</summary>
    public string ActionName => Data["action"] is NbtString action ? action.Value : string.Empty;
}
