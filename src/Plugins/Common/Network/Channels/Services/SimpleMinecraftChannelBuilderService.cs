using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Nito.AsyncEx;
using Void.Proxy.Api.Events.Channels;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Servers;
using Void.Proxy.Plugins.Common.Network.Streams.Network;
using Void.Proxy.Plugins.Common.Network.Streams.Transparent;

namespace Void.Proxy.Plugins.Common.Network.Channels.Services;

public class SimpleMinecraftChannelBuilderService(ILogger<SimpleMinecraftChannelBuilderService> logger, IEventService events) : IChannelBuilderService
{
    public const int MaxHandshakeSize = 4096;

    private readonly AsyncLock _lock = new();
    private Memory<byte> _buffer = Memory<byte>.Empty;
    private ChannelBuilder? _builder;
    private bool _executed;

    public bool IsFallbackBuilder { get; private set; }

    public async ValueTask SearchChannelBuilderAsync(IPlayer player, CancellationToken cancellationToken = default)
    {
        using var _ = await _lock.LockAsync(cancellationToken);

        if (_executed)
            return;

        logger.LogTrace("Searching for channel builder for a {Player} player", player);

        // A player that has its channel sent its handshake to the builder that built it. Another builder, as the player has after the
        // plugin of that one unloaded, has no handshake to read, and requests the builder from the protocol that plays the player.
        if (player.Context.Channel is not null)
        {
            var request = new RequestChannelBuilderEvent(player);
            await events.ThrowAsync(request, cancellationToken);

            if (request.Result is not null)
            {
                _builder = request.Result;
            }
            else
            {
                _builder = FallbackBuilder;
                IsFallbackBuilder = true;
                logger.LogTrace("No protocol plays a {Player} player any more", player);
            }

            _executed = true;
            return;
        }

        var searchProtocolCodec = new DetectChannelBuilderEvent(player, await ReadHandshakeAsync(player, cancellationToken));
        await events.ThrowAsync(searchProtocolCodec, cancellationToken);

        if (searchProtocolCodec.Result is not null)
        {
            _builder = searchProtocolCodec.Result;
        }
        else
        {
            _builder = FallbackBuilder;
            IsFallbackBuilder = true;
            logger.LogWarning("Channel builder not found for a {Player} player", player);
        }

        _buffer = searchProtocolCodec.Buffer;
        _executed = true;
    }

    private static async ValueTask<Memory<byte>> ReadHandshakeAsync(IPlayer player, CancellationToken cancellationToken)
    {
        var stream = player.Client.GetStream();
        var buffer = new byte[MaxHandshakeSize];

        int length;

        try
        {
            length = await stream.ReadAsync(buffer, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or SocketException)
        {
            throw new EndOfStreamException($"Failed to read handshake data from {player}.", exception);
        }

        if (length <= 0)
            throw new EndOfStreamException($"No handshake data is read data from {player}.");

        return buffer.AsMemory(0, length);
    }

    public async ValueTask<INetworkChannel> BuildPlayerChannelAsync(IPlayer player, CancellationToken cancellationToken = default)
    {
        logger.LogTrace("Building channel for a {Player} player", player);
        var channel = await BuildChannelAsync(player, Side.Client, player.Client.GetStream(), cancellationToken);
        logger.LogTrace("Client {RemoteEndPoint} is using {ChannelTypeName} channel implementation", player.RemoteEndPoint, channel.GetType().Name);

        if (_buffer.Length <= 0)
            return channel;

        channel.PrependBuffer(_buffer);
        _buffer = Memory<byte>.Empty;

        return channel;
    }

    public async ValueTask<INetworkChannel> BuildServerChannelAsync(IPlayer player, IServer server, CancellationToken cancellationToken = default)
    {
        logger.LogTrace("Building channel for a {Server} server", server);

        var client = await server.CreateTcpClientAsync(cancellationToken);
        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

        logger.LogTrace("Connected to server {Name} at {RemoteEndPoint}", server.Name, client.Client.RemoteEndPoint);

        var channel = await BuildChannelAsync(player, Side.Server, client.GetStream(), cancellationToken);
        logger.LogTrace("Server {Name} is using {ChannelTypeName} channel implementation", server.Name, channel.GetType().Name);

        return channel;
    }

    private async ValueTask<INetworkChannel> BuildChannelAsync(IPlayer player, Side side, NetworkStream stream, CancellationToken cancellationToken = default)
    {
        if (_builder is null)
            throw new InvalidOperationException($"{nameof(IChannelBuilderService)} is not found yet. Call {nameof(SearchChannelBuilderAsync)} before channel building.");

        var channel = await _builder(player, side, stream, cancellationToken);

        if (!channel.IsConfigured)
            channel.Add<TransparentMessageStream>();

        return channel;
    }

    private static ValueTask<INetworkChannel> FallbackBuilder(IPlayer player, Side side, NetworkStream networkStream, CancellationToken cancellationToken)
    {
        return ValueTask.FromResult<INetworkChannel>(new SimpleMinecraftChannel(new SimpleNetworkStream(networkStream)));
    }
}
