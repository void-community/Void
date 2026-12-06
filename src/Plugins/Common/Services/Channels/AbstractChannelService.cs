using Microsoft.Extensions.Logging;
using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using Void.Minecraft.Network;
using Void.Minecraft.Players.Extensions;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Channels;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Players;
using Void.Proxy.Plugins.Common.Extensions;
using Void.Proxy.Plugins.Common.Network.Channels;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;
using Void.Proxy.Plugins.Common.Network.Streams.Network;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;

namespace Void.Proxy.Plugins.Common.Services.Channels;

public abstract class AbstractChannelService : IPluginCommonService
{
    private static readonly TimeSpan AcceptingPollInterval = TimeSpan.FromMilliseconds(10);

    // While the plugin loads, its services register their listeners one at a time. A player accepted before loading ends would meet
    // only some of them. So the plugin accepts players only after it has loaded.
    private volatile bool _accepting;
    private int _searches;

    [Subscribe]
    public void OnPluginLoaded(PluginLoadedEvent @event)
    {
        if (@event.Plugin.GetType().Assembly == GetType().Assembly)
            _accepting = true;
    }

    // A plugin that is unloading accepts no new players. New players are forwarded as players of a version that no plugin supports.
    // Players it already accepted finish with it. This runs first, before the plugin's lifecycle waits for those players. The lifecycle
    // can wait only for players that are fully accepted, so this waits for the ones that are being accepted right now.
    [Subscribe(PostOrder.First)]
    public async ValueTask OnPluginUnloading(PluginUnloadingEvent @event, CancellationToken cancellationToken)
    {
        if (@event.Plugin.GetType().Assembly != GetType().Assembly)
            return;

        _accepting = false;

        // A full memory fence. After it, any search that still saw the plugin accepting is already counted.
        Interlocked.MemoryBarrier();

        while (Volatile.Read(ref _searches) > 0)
            await Task.Delay(AcceptingPollInterval, cancellationToken);
    }

    [Subscribe]
    public async ValueTask OnDetectChannelBuilder(DetectChannelBuilderEvent @event, CancellationToken cancellationToken)
    {
        // Count the search before reading whether the plugin accepts. Then an unloading plugin waits for a player that saw it accepting.
        Interlocked.Increment(ref _searches);

        try
        {
            // Log which protocol accepted a player, and why the others didn't. Nothing else shows it. It is needed when a player is forwarded
            // as a player of no supported version.
            if (!_accepting)
            {
                @event.Player.Context.Logger.LogTrace("{Protocol} takes no players as it loads or unloads", GetType().Assembly.GetName().Name);
                return;
            }

            ProtocolVersion protocolVersion;

            // Clients that aren't Minecraft send data that no protocol can read. That only means this protocol doesn't support the client.
            try
            {
                if (!IsSupportedHandshake(@event.Buffer, out protocolVersion))
                {
                    @event.Player.Context.Logger.LogTrace("{Protocol} supports no handshake of {Length} bytes of version {Version}", GetType().Assembly.GetName().Name, @event.Buffer.Length, protocolVersion);
                    return;
                }
            }
            catch (Exception exception)
            {
                @event.Player.Context.Logger.LogTrace(exception, "{Protocol} could not read a handshake of {Length} bytes", GetType().Assembly.GetName().Name, @event.Buffer.Length);
                return;
            }

            // This is definitely a Minecraft connection
            var player = await @event.Player.UpgradeToMinecraftAsync(protocolVersion, cancellationToken);

            @event.Result = ChannelBuilderAsync;
        }
        finally
        {
            Interlocked.Decrement(ref _searches);
        }
    }

    // The protocol that plays a player builds the channels of the servers it joins, with no handshake to read again
    [Subscribe]
    public void OnRequestChannelBuilder(RequestChannelBuilderEvent @event)
    {
        if (@event.Player.IsMinecraft && IsSupportedVersion(@event.Player.ProtocolVersion))
            @event.Result = ChannelBuilderAsync;
    }

    protected abstract bool IsSupportedHandshake(Memory<byte> memory, [MaybeNullWhen(false)] out ProtocolVersion protocolVersion);

    protected abstract bool IsSupportedVersion(ProtocolVersion protocolVersion);

    // Static on purpose. The player's channel builder keeps this delegate. A non-static delegate would also keep the service, and with
    // it the protocol plugin, alive.
    private static async ValueTask<INetworkChannel> ChannelBuilderAsync(IPlayer player, Side side, NetworkStream stream, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var channel = new SimpleMinecraftChannel(new SimpleNetworkStream(stream));
        channel.Add<MinecraftPacketMessageStream>();

        return channel;
    }
}
