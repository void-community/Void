using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Void.Minecraft.Network;
using Void.Minecraft.Players.Extensions;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Plugins.Common.Services.Compression;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Clientbound;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Serverbound;

namespace Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Compression;

public class CompressionService(ILogger<CompressionService> logger) : AbstractCompressionService(logger)
{
    // Since 26.4 the compression packet only names the threshold, and a channel is compressed once Login Success, which says whether to,
    // has been acknowledged on it.
    private static readonly ConditionalWeakTable<INetworkChannel, StrongBox<int>> PendingThresholds = [];

    /// <summary>
    /// Tells whether a 26.4 or later channel was given a compression threshold that it has yet to start compressing with.
    /// </summary>
    public static bool IsCompressionPending(INetworkChannel channel)
    {
        return PendingThresholds.TryGetValue(channel, out _);
    }

    [Subscribe]
    public void OnLoginMessageReceived(MessageReceivedEvent @event)
    {
        if (!@event.Player.IsMinecraft)
            return;

        switch (@event.Message)
        {
            case LoginSuccessPacket loginSuccess when !loginSuccess.Options.HasFlag(ConnectionOptions.Compression):
                PendingThresholds.Remove(@event.Link.ServerChannel);
                break;
            case LoginAcknowledgedPacket:
                ApplyPendingCompression(@event.Link, Side.Client);
                break;
        }
    }

    [Subscribe(PostOrder.First)]
    public void OnLoginMessageSent(MessageSentEvent @event)
    {
        if (!@event.Player.IsMinecraft)
            return;

        switch (@event.Message)
        {
            case LoginSuccessPacket loginSuccess when !loginSuccess.Options.HasFlag(ConnectionOptions.Compression):
                PendingThresholds.Remove(@event.Link.PlayerChannel);
                break;
            case LoginAcknowledgedPacket:
                ApplyPendingCompression(@event.Link, Side.Server);
                break;
        }
    }

    protected override void SetCompression(ILink link, Side side, int threshold)
    {
        if (link.Player.ProtocolVersion < ProtocolVersion.MINECRAFT_26_4)
        {
            base.SetCompression(link, side, threshold);
            return;
        }

        PendingThresholds.AddOrUpdate(side is Side.Server ? link.ServerChannel : link.PlayerChannel, new StrongBox<int>(threshold));
    }

    protected override bool IsCompressionPacket(INetworkMessage message, out int threshold)
    {
        if (message is SetCompressionPacket setCompression)
        {
            threshold = setCompression.Threshold;
            return true;
        }

        threshold = 0;
        return false;
    }

    private void ApplyPendingCompression(ILink link, Side side)
    {
        var channel = side is Side.Server ? link.ServerChannel : link.PlayerChannel;

        if (!PendingThresholds.TryGetValue(channel, out var threshold))
            return;

        PendingThresholds.Remove(channel);
        base.SetCompression(link, side, threshold.Value);
    }
}
