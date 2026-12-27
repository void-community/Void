using Void.Minecraft.Network.Streams.Packet;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Extensions;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Clientbound;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Serverbound;

namespace Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Extensions;

public static class PlayerExtensions
{
    public static async ValueTask<bool> IsAuthenticatedAsync(this IPlayer player, CancellationToken cancellationToken = default)
    {
        return await player.IsPlayingAsync(cancellationToken) || await player.IsConfiguringAsync(cancellationToken);
    }

    public static async ValueTask<bool> IsPlayingAsync(this IPlayer player, CancellationToken cancellationToken = default)
    {
        var channel = await player.GetChannelAsync(cancellationToken);

        if (!channel.TryGet<IMinecraftPacketMessageStream>(out var stream))
            return false;

        var registry = stream.Registries.PacketIdSystem;

        // if registry contains one of Play state packet
        return registry.Contains<StartConfigurationPacket>();
    }

    public static async ValueTask<bool> IsConfiguringAsync(this IPlayer player, CancellationToken cancellationToken = default)
    {
        var channel = await player.GetChannelAsync(cancellationToken);

        if (!channel.TryGet<IMinecraftPacketMessageStream>(out var stream))
            return false;

        var registry = stream.Registries.PacketIdSystem;

        // if registry contains one of Configuration state packet
        return registry.Contains<FinishConfigurationPacket>();
    }

    /// <summary>
    /// Tells whether the player was told to leave the Play state and has not answered yet. It then reads Configuration packets, and still
    /// sends Play packets.
    /// </summary>
    public static async ValueTask<bool> IsFinishingPlayAsync(this IPlayer player, CancellationToken cancellationToken = default)
    {
        var channel = await player.GetChannelAsync(cancellationToken);

        if (!channel.TryGet<IMinecraftPacketMessageStream>(out var stream))
            return false;

        var registry = stream.Registries.PacketIdSystem;
        return registry.Contains<FinishConfigurationPacket>() && registry.Contains<AcknowledgeConfigurationPacket>();
    }

    public static async ValueTask<bool> IsLoggingInAsync(this IPlayer player, CancellationToken cancellationToken = default)
    {
        var channel = await player.GetChannelAsync(cancellationToken);

        if (!channel.TryGet<IMinecraftPacketMessageStream>(out var stream))
            return false;

        var registry = stream.Registries.PacketIdSystem;

        // if registry contains one of Login state packet
        return registry.Contains<LoginSuccessPacket>();
    }
}
