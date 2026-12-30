using Void.Minecraft.Components.Text;
using Void.Minecraft.Components.Text.Properties;
using Void.Minecraft.Components.Text.Properties.Content;
using Void.Minecraft.Events;
using Void.Minecraft.Network;
using Void.Minecraft.Players.Extensions;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Servers;
using Void.Proxy.Plugins.Common.Events;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;

namespace Void.Proxy.Plugins.Essentials.Redirection;

/// <summary>
/// Cancels a kick from the server a player plays on when there is another server, so the proxy moves the player there as when a server stops,
/// and tells the player there why it was kicked. Without another server, or when no other server takes the player, the player is kicked with
/// the server's reason.
/// </summary>
public class FailoverService(IServerService servers) : IEventListener
{
    private (IServer Server, Component Reason)? _kick;

    [Subscribe]
    public void OnMessageReceived(MessageReceivedEvent @event)
    {
        // A link stops when its server closes the connection. It still reads what the server sent last, such as this kick.
        if (@event.Message is not DisconnectPacket disconnect || @event.Result || @event.Link is null || @event.Player.Phase is not Phase.Play)
            return;

        if (!servers.All.Any(server => server != @event.Link.Server))
            return;

        @event.Cancel();
        _kick = (@event.Link.Server, disconnect.Reason);
    }

    /// <summary>
    /// Hands the kick over to the player that the game comes back as. A server that logs players in itself gets the player by a transfer,
    /// where the game connects anew, and this player leaves before it has joined that server.
    /// </summary>
    [Subscribe]
    public void OnPlayerTransferring(PlayerTransferringEvent @event)
    {
        if (_kick is not { } kick)
            return;

        _kick = null;
        @event.State.Add(kick);
    }

    [Subscribe]
    public void OnPlayerTransferred(PlayerTransferredEvent @event)
    {
        foreach (var kick in @event.State.OfType<(IServer, Component)>())
            _kick = kick;
    }

    [Subscribe]
    public async ValueTask OnPlayerJoinedServer(PlayerJoinedServerEvent @event, CancellationToken cancellationToken)
    {
        if (_kick is not var (server, reason))
            return;

        _kick = null;
        await @event.Player.SendChatMessageAsync(new Component(new TextContent($"You were kicked from {server.Name}: "), new Children([reason]), Formatting.Default with { Color = "red" }, Interactivity.Default), cancellationToken);
    }

    [Subscribe]
    public ValueTask OnPlayerKick(PlayerKickEvent @event, CancellationToken cancellationToken)
    {
        if (_kick is not var (_, reason))
            return ValueTask.CompletedTask;

        _kick = null;
        @event.Text = reason.SerializeLegacy();

        // The proxy's own kicks only have a plain text, which can't hold the reason as the server sent it.
        // Nothing here waits for the second kick: it lasts until the player left, and a plugin whose code still waits can't unload.
        if (@event is not MinecraftPlayerKickEvent minecraftPlayerKick)
            return @event.Player.KickAsync(reason, cancellationToken);

        minecraftPlayerKick.Reason = reason;
        return ValueTask.CompletedTask;
    }
}
