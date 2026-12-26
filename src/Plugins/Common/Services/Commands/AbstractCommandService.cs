using Microsoft.Extensions.Logging;
using Void.Minecraft.Commands.Brigadier.Tree.Nodes;
using Void.Minecraft.Components.Text;
using Void.Minecraft.Components.Text.Properties.Content;
using Void.Minecraft.Events.Chat;
using Void.Minecraft.Links.Extensions;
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
            
            case CommandSuggestionsRequestPacket packet:
                // TODO: Suggest player names if completing not command
                var isCommand = packet.AssumeCommand == true || packet.Command.StartsWith('/');

                var suggestions = await commands.SuggestAsync(packet.Command.TrimStart('/'), @event.Player, cancellationToken);
                var materialized = suggestions.ToArray();
                
                var startPosition = materialized.Select(suggestion => suggestion.Start).DefaultIfEmpty(-1).Min();
                var length = packet.Command.Length - startPosition - 1;
                var offers = materialized.ToDictionary(suggestion => suggestion.Text, suggestion => string.IsNullOrWhiteSpace(suggestion.Tooltip) ? null : Component.Default with { Content = new TextContent(suggestion.Tooltip)});
                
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
            logger.LogDebug("Canceled the signed command {Command}. If the player signed its arguments, the server rejects the player's next chat messages or disconnects the player", command);

        return cancelled;
    }

    // Runs last, so that a plugin can cancel the proxy's own commands without a special order
    [Subscribe(PostOrder.Last)]
    public async ValueTask OnChatCommand(ChatCommandEvent @event, CancellationToken cancellationToken)
    {
        // Another plugin canceled the command, or already handled it.
        if (@event.Result)
            return;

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

    // A signed command also tells the server how many chat messages the player has seen. A server that misses this disconnects the player at
    // its next chat message or, up to 1.20.4, command. So the proxy tells it when the command doesn't reach it. While the player still joins
    // the server, the command is left over from the previous one, whose messages the server doesn't know. Up to Minecraft 1.20.1, the link is
    // alive before the player has read that it joined, so a command from this short time still disconnects the player.
    protected static async ValueTask AcknowledgeMessagesAsync(ILink link, int messageCount, CancellationToken cancellationToken)
    {
        if (messageCount > 0 && link.IsAlive)
            await link.SendPacketAsync(new ChatAcknowledgementPacket { MessageCount = messageCount }, cancellationToken);
    }

    protected abstract ValueTask<bool> SendChatCommandAsync(IPlayer player, string command, CancellationToken cancellationToken);
    protected abstract bool IsSupportedVersion(ProtocolVersion version);
}
