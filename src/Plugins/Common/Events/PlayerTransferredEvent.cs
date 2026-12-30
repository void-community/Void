using Void.Proxy.Api.Events;
using Void.Proxy.Api.Players;

namespace Void.Proxy.Plugins.Common.Events;

/// <summary>
/// A game that was transferred has connected again, as this player. <paramref name="State"/> holds what listeners added to the
/// <see cref="PlayerTransferringEvent"/> of the player it was before.
/// </summary>
public record PlayerTransferredEvent(IPlayer Player, IReadOnlyList<object> State) : IScopedEvent;
