using Microsoft.Extensions.Logging;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Plugins.Common.Network.Streams.Compression;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;

namespace Void.Proxy.Plugins.Common.Services.Compression;

public abstract class AbstractCompressionService(ILogger<AbstractCompressionService> logger) : IPluginCommonService
{
    [Subscribe]
    public void OnMessageReceived(MessageReceivedEvent @event)
    {
        if (!IsCompressionPacket(@event.Message, out var threshold))
            return;

        SetCompression(@event.Link, Side.Server, threshold);
    }

    [Subscribe(PostOrder.First)]
    public void OnMessageSent(MessageSentEvent @event)
    {
        if (!IsCompressionPacket(@event.Message, out var threshold))
            return;

        SetCompression(@event.Link, Side.Client, threshold);
    }

    /// <summary>
    /// Handles a compression packet that passed a channel. The channel is compressed at once, which protocols that compress later override.
    /// </summary>
    /// <param name="link">The link the packet passed.</param>
    /// <param name="side">The side whose channel the packet passed: the server's it came from, or the player's it went to.</param>
    /// <param name="threshold">The size from which packets are compressed.</param>
    protected virtual void SetCompression(ILink link, Side side, int threshold)
    {
        EnableCompression(link, side, threshold);
    }

    protected void EnableCompression(ILink link, Side side, int threshold)
    {
        var channel = side is Side.Server ? link.ServerChannel : link.PlayerChannel;

        channel.AddBefore<MinecraftPacketMessageStream, SharpZipLibCompressionMessageStream>();
        logger.LogTrace("Link {Link} enabled compression in {Side} channel with threshold {CompressionThreshold}", link, side is Side.Server ? "server" : "player", threshold);

        var zlibStream = channel.Get<SharpZipLibCompressionMessageStream>();
        zlibStream.CompressionThreshold = threshold;
    }

    protected abstract bool IsCompressionPacket(INetworkMessage message, out int threshold);
}
