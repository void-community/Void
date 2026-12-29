using Microsoft.Extensions.Logging;
using Void.Minecraft.Commands.Brigadier.Registry;
using Void.Minecraft.Events;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Definitions;
using Void.Minecraft.Players.Extensions;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Network;
using Void.Proxy.Plugins.Common.Events;
using Void.Proxy.Plugins.ModsSupport.Fabric.Packets;

namespace Void.Proxy.Plugins.ModsSupport.Fabric.Services;

/// <summary>Reads the IDs Fabric and Quilt servers sync for command argument types.</summary>
public class ArgumentTypeIdsService(IEventService events) : IEventListener
{
    // The registries the server syncs in the current phase.
    private FabricRegistrySync? _registrySync;

    [Subscribe]
    public void OnPhaseChanged(PhaseChangedEvent @event)
    {
        var protocolVersion = @event.Player.ProtocolVersion;

        // Servers sync registries during configuration since Minecraft 1.20.2, and before that in play, while argument types are numbered
        // only since 1.19.
        var mappings = @event switch
        {
            { Side: Side.Server, Phase: Phase.Configuration } => PacketIdDefinitions.ClientboundConfigurationPluginMessage,
            { Side: Side.Server, Phase: Phase.Play } when protocolVersion >= ProtocolVersion.MINECRAFT_1_19 && protocolVersion < ProtocolVersion.MINECRAFT_1_20_2 => PacketIdDefinitions.ClientboundPlayPluginMessage,
            _ => null
        };

        if (mappings is null)
            return;

        _registrySync = new FabricRegistrySync(protocolVersion);
        @event.Player.RegisterPacket<PluginMessagePacket>(@event.Channel, Operation.Read, mappings);
    }

    [Subscribe]
    public async ValueTask OnPluginMessageReceived(MessageReceivedEvent @event, CancellationToken cancellationToken)
    {
        if (@event is not { Direction: Direction.Clientbound, Message: PluginMessagePacket packet })
            return;

        ArgumentTypeIds? argumentTypeIds;

        try
        {
            argumentTypeIds = _registrySync?.Read(packet.Channel, packet.Data.Span);
        }
        catch (Exception exception)
        {
            // The registry is incomplete now, so none of its IDs are used. Command trees are read with the protocol's IDs, which are right unless
            // a mod shifted them.
            _registrySync = null;
            @event.Player.Logger.LogWarning(exception, "Command argument types that {Server} synced can't be read", @event.Link.Server);
            return;
        }

        if (argumentTypeIds is not null)
            await events.ThrowAsync(new ArgumentTypeIdsSyncedEvent(@event.Player, argumentTypeIds), cancellationToken);
    }
}
