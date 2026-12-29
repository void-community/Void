using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Void.Minecraft.Buffers;
using Void.Minecraft.Commands.Brigadier.Registry;
using Void.Minecraft.Commands.Brigadier.Tree.Nodes;
using Void.Minecraft.Components.Text;
using Void.Minecraft.Components.Text.Properties.Content;
using Void.Minecraft.Events;
using Void.Minecraft.Events.Chat;
using Void.Minecraft.Links.Extensions;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Channels.Extensions;
using Void.Minecraft.Network.Messages.Binary;
using Void.Minecraft.Network.Messages.Packets;
using Void.Minecraft.Players.Extensions;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Commands;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Streams.Recyclable;
using Void.Proxy.Api.Players;
using Void.Proxy.Plugins.Common.Events;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;

namespace Void.Proxy.Plugins.Common.Services.Commands;

public abstract class AbstractCommandService(ILogger logger, IEventService events, ICommandService commands) : IPluginCommonService
{
    // The IDs that the server of each player synced.
    private readonly ConcurrentDictionary<IPlayer, ArgumentTypeIds> _argumentTypeIds = [];
    private readonly ConcurrentDictionary<IPlayer, SeenMessages> _seenMessages = [];

    [Subscribe]
    public void OnArgumentTypeIdsSynced(ArgumentTypeIdsSyncedEvent @event)
    {
        _argumentTypeIds[@event.Player] = @event.ArgumentTypeIds;
    }

    [Subscribe]
    public void OnPhaseChanged(PhaseChangedEvent @event)
    {
        // The next server has IDs of its own.
        if (@event is { Side: Side.Server, Phase: Phase.Handshake })
            _argumentTypeIds.TryRemove(@event.Player, out _);
    }

    // A server knows nothing about the messages of the previous one. From 1.20.5 on, the proxy can send a command that tells nothing about them.
    [Subscribe]
    public void OnSeenMessagesPhaseChanged(PhaseChangedEvent @event)
    {
        if (@event is not { Phase: Phase.Play, Side: Side.Server } || !IsSupportedVersion(@event.Player.ProtocolVersion))
            return;

        if (@event.Player.ProtocolVersion >= ProtocolVersion.MINECRAFT_1_19_3 && @event.Player.ProtocolVersion < ProtocolVersion.MINECRAFT_1_20_5)
            _seenMessages[@event.Player] = new SeenMessages();
    }

    [Subscribe]
    public void OnPlayerDisconnected(PlayerDisconnectedEvent @event)
    {
        _argumentTypeIds.TryRemove(@event.Player, out _);
        _seenMessages.TryRemove(@event.Player, out _);
    }

    // Runs before every plugin, because a plugin can replace a message with a copy, which has to tell the server the same
    [Subscribe(PostOrder.First - 1)]
    public void OnSeenMessagesReceiving(MessageReceivedEvent @event)
    {
        if (GetSeenMessages(@event.Link) is not { } seenMessages)
            return;

        switch (@event.Message)
        {
            case ISeenMessagesPacket packet:
                packet.MessageCount = seenMessages.StartHandling(packet, packet.MessageCount);
                break;
            case ChatAcknowledgementPacket packet:
                seenMessages.StartHandling(packet, packet.MessageCount);
                break;
        }
    }

    // Runs after every plugin, because a plugin can't cancel a message anymore once it is sent
    [Subscribe(PostOrder.Last + 1)]
    public async ValueTask OnSeenMessagesReceived(MessageReceivedEvent @event, CancellationToken cancellationToken)
    {
        if (GetSeenMessages(@event.Link) is not { } seenMessages)
            return;

        switch (@event.Message)
        {
            case ISeenMessagesPacket packet when !@event.Result:
                @event.Cancel();
                await seenMessages.FinishHandlingAsync(@event.Link, packet, cancellationToken);
                break;
            case ISeenMessagesPacket or ChatAcknowledgementPacket:
                @event.Cancel();
                await seenMessages.FinishHandlingAsync(@event.Link, packet: null, cancellationToken);
                break;
            case IMinecraftBinaryMessage when @event.Direction is Direction.Serverbound && seenMessages.IsHandling:
                // A plugin that fails ends the event of a chat message early. The link has gone on to the player's next packet by now.
                await seenMessages.FinishHandlingAsync(@event.Link, packet: null, cancellationToken);
                break;
        }
    }

    [Subscribe]
    public void OnSeenMessagesSent(MessageSentEvent @event)
    {
        if (@event is not { Direction: Direction.Serverbound, Message: IMinecraftPacket packet })
            return;

        if (GetSeenMessages(@event.Link) is { IsSending: false } seenMessages)
            seenMessages.OnSentByPlugin(ReadPluginPacket(@event.Link, packet));
    }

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
                var serializer = new CommandTreeSerializer(@event.Player.ProtocolVersion, _argumentTypeIds.GetValueOrDefault(@event.Player), LogArgumentLeftOut);
                RootCommandNode rootNode;

                try
                {
                    rootNode = serializer.Deserialize(packet.Tree);
                }
                catch (Exception exception)
                {
                    // The tree can't be read, so the proxy's commands are added beside the server's without plugins seeing it.
                    var proxyCommands = new RootCommandNode();
                    await commands.CopyToAsync(proxyCommands, @event.Player, cancellationToken);

                    if (serializer.Splice(packet.Tree, proxyCommands) is { } splicedTree)
                    {
                        packet.Tree = splicedTree;
                        logger.LogWarning(exception, "Player {Player} will see the proxy's commands beside the server's, but plugins can't change them because the command tree can't be read", @event.Player);
                    }
                    else
                    {
                        logger.LogWarning(exception, "Player {Player} will not see the proxy's commands because the command tree can't be read", @event.Player);
                    }

                    break;
                }

                var availableCommandsEvent = new AvailableCommandsEvent(@event.Link, @event.Player, rootNode);

                // Finding them walks the whole tree, which only this debug line needs
                if (logger.IsEnabled(LogLevel.Debug) && availableCommandsEvent.CommandsWithUnknownArguments is { Count: > 0 } commandsWithUnknownArguments)
                    logger.LogDebug("Player {Player} commands {Commands} have arguments of types the proxy doesn't know, which reach the player as the server sent them", @event.Player, string.Join(", ", commandsWithUnknownArguments.Select(command => command.Name)));

                await events.ThrowAsync(availableCommandsEvent, cancellationToken);
                packet.Tree = serializer.Serialize(rootNode);
                break;
            
            // Not when another plugin canceled the request, or already answered it
            case CommandSuggestionsRequestPacket packet when !@event.Result:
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

        void LogArgumentLeftOut(ArgumentCommandNode argument, Exception reason)
        {
            logger.LogDebug("Player {Player} will not see command argument {Argument} and what follows it, because the proxy can't write it: {Reason}", @event.Player, argument.Name, reason.Message);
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

        @event.Result = await SendChatCommandAsync(@event.Player, @event.Command, cancellationToken) ? ChatSendResult.Success : ChatSendResult.NotPlaying;
    }

    // A signed command also tells the server how many chat messages the player has seen. A server that misses this disconnects the player at
    // its next chat message. So the proxy tells it when the command doesn't reach it. Up to 1.20.4, the player's next message does that. While
    // the player still joins the server, the command is left over from the previous one, whose messages the server doesn't know.
    protected async ValueTask AcknowledgeMessagesAsync(ILink link, int messageCount, CancellationToken cancellationToken)
    {
        if (messageCount <= 0 || !link.IsAlive || _seenMessages.ContainsKey(link.Player))
            return;

        await link.SendPacketAsync(new ChatAcknowledgementPacket { MessageCount = messageCount }, cancellationToken);
    }

    // Returns false for a version whose command packet tells nothing about the messages that the player has seen
    protected async ValueTask<bool> TrySendSignedCommandAsync(ILink link, string command, CancellationToken cancellationToken)
    {
        if (!_seenMessages.TryGetValue(link.Player, out var seenMessages))
            return false;

        await seenMessages.SendCommandAsync(link, command, cancellationToken);
        return true;
    }

    // While the player still joins the server, its messages are left over from the previous one, and the server doesn't get them. Up to
    // Minecraft 1.20.1, the link is alive before the player has read that it joined. A message from this short time disconnects the player.
    private SeenMessages? GetSeenMessages(ILink link)
    {
        return link is { IsAlive: true } ? _seenMessages.GetValueOrDefault(link.Player) : null;
    }

    // A plugin has types of its own for the packets of the game. What such a packet told the server is read with the proxy's type for its ID.
    private static IMinecraftPacket ReadPluginPacket(ILink link, IMinecraftPacket packet)
    {
        var registries = link.ServerChannel.MinecraftRegistries;

        foreach (var registry in registries.PacketIdPlugins.Write)
        {
            if (!registry.TryGetPacketId(packet, out var id) || !registries.PacketIdSystem.Write.TryCreateDecoder(id, out var type, out var decoder))
                continue;

            if (!type.IsAssignableTo(typeof(ISeenMessagesPacket)) && type != typeof(ChatAcknowledgementPacket))
                continue;

            using var stream = RecyclableStream.RecyclableMemoryStreamManager.GetStream();
            var buffer = new MinecraftBuffer(stream);
            packet.Encode(ref buffer, link.Player.ProtocolVersion);
            stream.Position = 0;

            return decoder(ref buffer, link.Player.ProtocolVersion);
        }

        return packet;
    }

    protected abstract ValueTask<bool> SendChatCommandAsync(IPlayer player, string command, CancellationToken cancellationToken);
    protected abstract bool IsSupportedVersion(ProtocolVersion version);
}
