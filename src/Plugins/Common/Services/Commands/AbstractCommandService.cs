using Microsoft.Extensions.Logging;
using Void.Minecraft.Commands.Brigadier.Tree.Nodes;
using Void.Minecraft.Components.Text;
using Void.Minecraft.Components.Text.Properties.Content;
using Void.Minecraft.Events.Chat;
using Void.Minecraft.Network;
using Void.Minecraft.Players.Extensions;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Commands;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Players;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;

namespace Void.Proxy.Plugins.Common.Services.Commands;

public abstract class AbstractCommandService(ILogger logger, IEventService events, ICommandService commands) : IPluginCommonService
{
    [Subscribe]
    public async ValueTask OnCommandsMessageReceived(MessageReceivedEvent @event, CancellationToken cancellationToken)
    {
        if (!@event.Player.IsMinecraft)
            return;

        if (!IsSupportedVersion(@event.Player.ProtocolVersion))
            return;

        switch (@event.Message)
        {
            case CommandsPacket packet:
                if (packet.RootNode is null)
                {
                    // The tree can't be read, so the proxy's commands are added beside the server's without plugins seeing it.
                    var proxyCommands = new RootCommandNode();
                    await commands.CopyToAsync(proxyCommands, @event.Player, cancellationToken);

                    if (CommandsPacket.Splice(packet.FallbackNode.Span, proxyCommands, @event.Player.ProtocolVersion) is { } splicedTree)
                    {
                        packet.FallbackNode = splicedTree;
                        logger.LogWarning(packet.FallbackReason, "Player {Player} will see the proxy's commands beside the server's, but plugins can't change them because the command tree can't be read", @event.Player);
                    }
                    else
                    {
                        logger.LogWarning(packet.FallbackReason, "Player {Player} will not see the proxy's commands because the command tree can't be read", @event.Player);
                    }
                }
                else
                {
                    foreach (var (node, reason) in CommandsPacket.RemoveUnserializableArguments(packet.RootNode, @event.Player.ProtocolVersion))
                        logger.LogWarning(reason, "Player {Player} will not see command argument {Argument} because it can't be encoded for their protocol version", @event.Player, node.Name);

                    var availableCommandsEvent = new AvailableCommandsEvent(@event.Link, @event.Player, packet.RootNode);

                    // Finding them walks the whole tree, which only this debug line needs
                    if (logger.IsEnabled(LogLevel.Debug) && availableCommandsEvent.CommandsWithUnknownArguments is { Count: > 0 } commandsWithUnknownArguments)
                        logger.LogDebug("Player {Player} commands {Commands} have arguments of types the proxy doesn't know, which reach the player as the server sent them", @event.Player, string.Join(", ", commandsWithUnknownArguments.Select(command => command.Name)));

                    await events.ThrowAsync(availableCommandsEvent, cancellationToken);
                }

                break;
            
            // Not when another plugin canceled the request, or already answered it
            case CommandSuggestionsRequestPacket packet when !@event.Result:
                // The proxy's commands don't work in chat messages and command blocks. Only 1.9 to 1.12.2 say when a command with a slash is in a command block.
                if (packet.AssumeCommand is true || !packet.Command.StartsWith('/'))
                    return;

                var suggestions = await commands.SuggestAsync(packet.Command[1..], @event.Player, cancellationToken);
                var materialized = suggestions.ToArray();
                
                var startPosition = materialized.Select(suggestion => suggestion.Start).DefaultIfEmpty(-1).Min();
                var length = packet.Command.Length - startPosition - 1;

                // Before 1.13, an offer replaces the whole word, which includes the slash of the command
                var prefix = startPosition is 0 && @event.Player.ProtocolVersion < ProtocolVersion.MINECRAFT_1_13 ? "/" : string.Empty;
                var offers = materialized.ToDictionary(suggestion => prefix + suggestion.Text, suggestion => string.IsNullOrWhiteSpace(suggestion.Tooltip) ? null : Component.Default with { Content = new TextContent(suggestion.Tooltip)});
                
                if (offers.Count is 0)
                    return;

                @event.Cancel();
                
                await @event.Player.SendPacketAsync(new CommandSuggestionsResponsePacket
                {
                    TransactionId = packet.TransactionId,
                    Start = startPosition + 1,
                    Length = length,
                    Offers = offers
                }, cancellationToken);
                break;
        }
    }

    [Subscribe]
    public async ValueTask OnAvailableCommands(AvailableCommandsEvent @event, CancellationToken cancellationToken)
    {
        await commands.CopyToAsync(@event.Node, @event.Player, cancellationToken);
    }

    public async ValueTask<bool> HandleCommandAsync(ILink link, string command, bool isSigned, CancellationToken cancellationToken)
    {
        var cancelled = await events.ThrowWithResultAsync(new ChatCommandEvent(link, link.Player, command, isSigned), cancellationToken);

        if (isSigned && cancelled)
            logger.LogDebug("Signed command cannot be canceled: {Command}", command);

        return cancelled;
    }

    [Subscribe]
    public async ValueTask OnChatCommand(ChatCommandEvent @event, CancellationToken cancellationToken)
    {
        if (!@event.Player.IsMinecraft)
            return;

        if (!IsSupportedVersion(@event.Player.ProtocolVersion))
            return;

        @event.Result = await commands.ExecuteAsync(@event.Player, @event.Command, Side.Client, cancellationToken) is CommandExecutionResult.Executed;
    }

    [Subscribe]
    public async ValueTask OnChatMessageSend(ChatCommandSendEvent @event, CancellationToken cancellationToken)
    {
        if (@event.Origin is not Side.Proxy)
            return;

        if (!@event.Player.IsMinecraft)
            return;

        if (!IsSupportedVersion(@event.Player.ProtocolVersion))
            return;

        await SendChatCommandAsync(@event.Player, @event.Command, cancellationToken);
    }

    protected abstract ValueTask<bool> SendChatCommandAsync(IPlayer player, string command, CancellationToken cancellationToken);
    protected abstract bool IsSupportedVersion(ProtocolVersion version);
}
