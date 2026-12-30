using Void.Proxy.Api.Events;
using Void.Proxy.Api.Players;

namespace Void.Proxy.Plugins.Common.Events;

/// <summary>
/// A player's game is about to be transferred: it leaves the proxy and connects anew, as another player. What a listener adds to
/// <paramref name="State"/> comes back with the <see cref="PlayerTransferredEvent"/> of that player, when the game connects again in time.
/// The proxy keeps it meanwhile, and longer when the game stays away, so a listener adds only objects of types that are never unloaded.
/// </summary>
public record PlayerTransferringEvent(IPlayer Player, IList<object> State) : IScopedEvent;
