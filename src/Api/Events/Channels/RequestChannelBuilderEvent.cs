using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Players;

namespace Void.Proxy.Api.Events.Channels;

/// <summary>
/// Requests the channel builder of a player that already has its channel, such as for the channel of a server it joins.
/// </summary>
/// <param name="Player">The player whose channels the builder builds.</param>
public record RequestChannelBuilderEvent(IPlayer Player) : IScopedEventWithResult<ChannelBuilder>
{
    /// <summary>
    /// Gets or sets the channel builder that a listener answers with.
    /// </summary>
    /// <value>The builder, or <see langword="null" /> when no listener builds channels for the player.</value>
    public ChannelBuilder? Result { get; set; }
}
