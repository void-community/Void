using System.Collections;
using Void.Minecraft.Links.Extensions;
using Void.Minecraft.Network.Messages.Packets;
using Void.Proxy.Api.Links;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;

namespace Void.Proxy.Plugins.Common.Services.Commands;

/// <summary>
/// What a server up to Minecraft 1.20.4 knows about the signed messages that a player has seen. Every chat message and command of the player adds
/// to it, and the server disconnects the player when one contradicts the last. So a command that the proxy sends has to repeat the last.
/// </summary>
public class SeenMessages
{
    private readonly Lock _lock = new();
    private readonly AsyncLocal<bool> _isSending = new();
    private readonly Queue<string> _waitingCommands = [];
    private DateTimeOffset _timestamp = DateTimeOffset.UnixEpoch;
    private BitArray _acknowledged = new(SignedChatCommandPacket.WindowSize);
    private int _untoldCount;
    private IMinecraftPacket? _handled;

    /// <summary>
    /// Tells whether the caller handles the event of a packet that this instance sends itself.
    /// </summary>
    public bool IsSending => _isSending.Value;

    /// <summary>
    /// Tells whether a packet of the player is being handled, for which commands of the proxy wait.
    /// </summary>
    public bool IsHandling => _handled is not null;

    /// <summary>
    /// Adds messages that the player has received, and returns how many the server hasn't been told of. Commands of the proxy wait from now on until
    /// the packet that told of them is handled.
    /// </summary>
    public int StartHandling(IMinecraftPacket packet, int messageCount)
    {
        lock (_lock)
        {
            _handled = packet;
            return _untoldCount += messageCount;
        }
    }

    /// <summary>
    /// Sends a chat message or command of the player to the server, and then the commands that waited for it.
    /// </summary>
    /// <param name="link">The player's link to the server.</param>
    /// <param name="packet">The message, or <see langword="null" /> when the server doesn't get it.</param>
    /// <param name="cancellationToken">A token used to cancel sending.</param>
    public async ValueTask FinishHandlingAsync(ILink link, ISeenMessagesPacket? packet, CancellationToken cancellationToken)
    {
        List<Task> sending = [];

        // Starting to send a packet gives it its place among the others. So the server gets the packets in the order in which they pass here.
        lock (_lock)
        {
            // A command of the proxy would tell the server that the player hasn't seen these messages, but the player can still say that it has.
            // So the last ones are held back until the player's next message tells. The server is told of the others once they are many.
            var count = _untoldCount - SignedChatCommandPacket.WindowSize;

            if (packet is not null)
            {
                packet.MessageCount = _untoldCount;
                Remember(packet);
                sending.Add(SendPacketAsync(link, packet, cancellationToken));
            }
            else if (count >= SignedChatCommandPacket.WindowSize)
            {
                Acknowledge(count);
                sending.Add(SendPacketAsync(link, new ChatAcknowledgementPacket { MessageCount = count }, cancellationToken));
            }

            _handled = null;

            while (_waitingCommands.TryDequeue(out var command))
                sending.Add(SendCommandPacketAsync(link, command, cancellationToken));
        }

        await Task.WhenAll(sending);
    }

    /// <summary>
    /// Sends a command to the server that the player didn't type.
    /// </summary>
    public async ValueTask SendCommandAsync(ILink link, string command, CancellationToken cancellationToken)
    {
        Task sending;

        lock (_lock)
        {
            // A plugin may be sending a copy of the message right now, which the server gets before this instance hears of it
            if (IsHandling)
            {
                _waitingCommands.Enqueue(command);
                return;
            }

            sending = SendCommandPacketAsync(link, command, cancellationToken);
        }

        await sending;
    }

    /// <summary>
    /// Remembers what a plugin told the server in place of the player.
    /// </summary>
    public void OnSentByPlugin(IMinecraftPacket packet)
    {
        lock (_lock)
        {
            if (packet is ISeenMessagesPacket message)
                Remember(message);
            else if (packet is ChatAcknowledgementPacket acknowledgement && acknowledgement.MessageCount == _untoldCount && _handled is ISeenMessagesPacket handled)
                Remember(handled); // The player goes on as if the server got the message
            else if (packet is ChatAcknowledgementPacket { MessageCount: var messageCount })
                Acknowledge(messageCount);
        }
    }

    private async Task SendCommandPacketAsync(ILink link, string command, CancellationToken cancellationToken)
    {
        await SendPacketAsync(link, new SignedChatCommandPacket
        {
            Command = command,
            Timestamp = _timestamp,
            Salt = 0,
            ArgumentSignatures = [],
            MessageCount = 0,
            Acknowledged = _acknowledged
        }, cancellationToken);
    }

    private async Task SendPacketAsync(ILink link, IMinecraftServerboundPacket packet, CancellationToken cancellationToken)
    {
        // Only seen by what this call runs, such as the listeners of the packet's event
        _isSending.Value = true;

        await link.SendPacketAsync(packet, cancellationToken);
    }

    // The server then forgets as many of the oldest messages that the player had told it of
    private void Acknowledge(int messageCount)
    {
        _untoldCount -= messageCount;
        _acknowledged = new BitArray(_acknowledged).RightShift(messageCount);
    }

    private void Remember(ISeenMessagesPacket packet)
    {
        _untoldCount -= packet.MessageCount;
        _timestamp = packet.Timestamp;
        _acknowledged = packet.Acknowledged;
    }
}
