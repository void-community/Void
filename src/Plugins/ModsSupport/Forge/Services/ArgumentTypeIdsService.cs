using Microsoft.Extensions.Logging;
using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Commands.Brigadier.Registry;
using Void.Minecraft.Network;
using Void.Minecraft.Players.Extensions;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Plugins.Common.Events;
using Void.Proxy.Plugins.ModsSupport.Forge.Packets;

namespace Void.Proxy.Plugins.ModsSupport.Forge.Services;

/// <summary>Reads the IDs that Forge and NeoForge servers give command argument types from the registries they sync to players.</summary>
public class ArgumentTypeIdsService(IEventService events) : IEventListener
{
    private const string RegistryName = "minecraft:command_argument_type";

    private enum LoginHandshakeMessage
    {
        Registry = 3
    }

    private enum ConfigurationHandshakeMessage
    {
        RegistryData = 4
    }

    // Forge syncs its registries during login up to Minecraft 1.20.1, and NeoForge up to its betas for 1.20.4.
    [Subscribe]
    public async ValueTask OnLoginPluginMessage(LoginPluginMessageEvent @event, CancellationToken cancellationToken)
    {
        if (@event.Channel is LoginWrapperMessage.WrapperChannel)
            await SyncAsync(@event.Link, () => ReadLoginMessage(@event.Data, @event.Player.ProtocolVersion), cancellationToken);
    }

    [Subscribe]
    public async ValueTask OnPluginMessageReceived(MessageReceivedEvent @event, CancellationToken cancellationToken)
    {
        if (@event is { Direction: Direction.Clientbound, Message: PluginMessagePacket packet })
            await SyncAsync(@event.Link, () => ReadConfigurationMessage(packet), cancellationToken);
    }

    private async ValueTask SyncAsync(ILink link, Func<ArgumentTypeIds?> read, CancellationToken cancellationToken)
    {
        ArgumentTypeIds? argumentTypeIds;

        try
        {
            argumentTypeIds = read();
        }
        catch (Exception exception)
        {
            // The first NeoForge betas for 1.20.2 write each ID after its name. The protocol's IDs are right there unless a mod shifted them.
            link.Player.Logger.LogWarning(exception, "Command argument types that {Server} synced can't be read", link.Server);
            return;
        }

        if (argumentTypeIds is not null)
            await events.ThrowAsync(new ArgumentTypeIdsSyncedEvent(link.Player, argumentTypeIds), cancellationToken);
    }

    private static ArgumentTypeIds? ReadLoginMessage(byte[] payload, ProtocolVersion protocolVersion)
    {
        var message = LoginWrapperMessage.Read(payload);

        if (message is not { Channel: "fml:handshake", Id: (int)LoginHandshakeMessage.Registry })
            return null;

        var buffer = new MinecraftBuffer(message.Data.Span);
        var registryName = buffer.ReadString();
        var hasSnapshot = buffer.ReadBoolean();

        if (registryName is not RegistryName || !hasSnapshot)
            return null;

        // Since Minecraft 1.20.2, only NeoForge syncs registries during login.
        return ReadIds(ref buffer, idFirst: protocolVersion >= ProtocolVersion.MINECRAFT_1_20_2);
    }

    private static ArgumentTypeIds? ReadConfigurationMessage(PluginMessagePacket packet)
    {
        var buffer = new MinecraftBuffer(packet.Data.Span);

        switch (packet.Channel)
        {
            case "neoforge:frozen_registry":
                return buffer.ReadString() is RegistryName ? ReadIds(ref buffer, idFirst: true) : null;

            case "forge:handshake" when buffer.ReadVarInt() is (int)ConfigurationHandshakeMessage.RegistryData:
                // The token players acknowledge the message with comes before the registry's name.
                buffer.ReadVarInt();
                return buffer.ReadString() is RegistryName ? ReadIds(ref buffer, idFirst: false) : null;

            default:
                return null;
        }
    }

    // NeoForge writes each ID before its name, and Forge after it.
    private static ArgumentTypeIds ReadIds(ref MinecraftBuffer buffer, bool idFirst)
    {
        var count = buffer.ReadVarInt();
        var identifiers = new Dictionary<int, string>();

        for (var i = 0; i < count; i++)
        {
            if (idFirst)
            {
                var id = buffer.ReadVarInt();
                identifiers[id] = buffer.ReadString();
            }
            else
            {
                var identifier = buffer.ReadString();
                identifiers[buffer.ReadVarInt()] = identifier;
            }
        }

        return new ArgumentTypeIds(identifiers);
    }
}
