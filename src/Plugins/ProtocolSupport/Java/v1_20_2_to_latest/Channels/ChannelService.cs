using System.Diagnostics.CodeAnalysis;
using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Network;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;
using Void.Proxy.Plugins.Common.Services.Channels;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Clientbound;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Serverbound;

namespace Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Channels;

public class ChannelService : AbstractChannelService
{
    // Runs after the last plugin that can cancel the message
    [Subscribe(PostOrder.Last + 1)]
    public static void OnMessageReceived(MessageReceivedEvent @event)
    {
        // While the proxy authenticates the player itself, the link isn't alive yet, and the proxy goes on reading
        if (@event.Result || @event.Link is not { IsAlive: true })
            return;

        // The player's answer changes how the server's next messages are read. So the server isn't read until the answer has been passed on.
        if (@event.Message is EncryptionRequestPacket or LoginKeyRequestPacket or ApplyOptionsPacket or LoginSuccessPacket or StartConfigurationPacket)
            @event.Link.ServerChannel.Pause();

        // These messages change how the player's next ones are read. So the player isn't read until that is done, unless a kick stopped it already.
        if (@event.Message is SetCompressionPacket or LoginSuccessPacket)
            @event.Link.PlayerChannel.TryPause();
    }

    [Subscribe(PostOrder.Last)]
    public static void OnMessageSent(MessageSentEvent @event)
    {
        if (@event.Origin is Side.Proxy)
            return;

        if (@event.Message is EncryptionResponsePacket or LoginKeyResponsePacket or OptionsAppliedPacket or LoginAcknowledgedPacket or AcknowledgeConfigurationPacket)
            @event.Link.ServerChannel.Resume();

        if (@event.Message is SetCompressionPacket or LoginSuccessPacket)
            @event.Link.PlayerChannel.TryResume();
    }

    protected override bool IsSupportedVersion(ProtocolVersion protocolVersion)
    {
        return Plugin.SupportedVersions.Contains(protocolVersion);
    }

    protected override bool IsSupportedHandshake(Memory<byte> memory, [MaybeNullWhen(false)] out ProtocolVersion protocolVersion)
    {
        var buffer = new MinecraftBuffer(memory.Span);
        var length = buffer.ReadVarInt();
        var packet = buffer.Read(length);

        buffer = new MinecraftBuffer(packet);
        var packetId = buffer.ReadVarInt();

        var decoded = HandshakePacket.Decode(ref buffer, Plugin.SupportedVersions.First());
        protocolVersion = ProtocolVersion.Get(decoded.ProtocolVersion);

        return packetId == 0 && Plugin.SupportedVersions.Contains(protocolVersion) && !buffer.HasData;
    }
}
