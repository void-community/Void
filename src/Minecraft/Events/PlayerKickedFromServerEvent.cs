using Void.Minecraft.Components.Text;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Servers;

namespace Void.Minecraft.Events;

/// <summary>
/// Signals that a server disconnected a player and told it why, while the player was logging in to the server, joining it or playing on it.
/// </summary>
/// <remarks>
/// A kick by the proxy raises <see cref="PlayerKickEvent"/> instead. A server that closes the connection without a reason raises
/// neither.
/// </remarks>
/// <param name="Player">The player that the server disconnected.</param>
/// <param name="Server">The server that disconnected the player.</param>
/// <param name="Link">The link between the player and the server.</param>
/// <param name="Reason">The reason that the server gave.</param>
public record PlayerKickedFromServerEvent(IPlayer Player, IServer Server, ILink Link, Component Reason) : IScopedEvent;
