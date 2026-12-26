using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Buffers;
using Void.Minecraft.Nbt.Serializers.Json;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Definitions;
using Void.Minecraft.Network.Messages.Packets;
using Void.Minecraft.Network.Registries.PacketId.Mappings;
using Void.Minecraft.Players;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Network.Streams.Manual.Binary;
using Void.Proxy.Api.Network.Streams.Recyclable;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Plugins.Common.Network.Channels;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Packets.Transformations;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Network.Packets.Transformations;

public class DisconnectTransformationsTests
{
    [Theory]
    [InlineData(Phase.Play, 47, """{"clickEvent":{"action":"open_url","value":"https://example.com"},"hoverEvent":{"action":"show_item","value":"{id:\"minecraft:wool\",Count:3b,Damage:14s}"},"text":"T"}""")]
    [InlineData(Phase.Play, 340, """{"clickEvent":{"action":"open_url","value":"https://example.com"},"hoverEvent":{"action":"show_text","value":{"text":"a"}},"text":"T"}""")]
    // Newer games have no color that sets the default color again
    [InlineData(Phase.Play, 578, """{"clickEvent":{"action":"open_url","value":"https://example.com"},"color":"reset","hoverEvent":{"action":"show_text","value":{"text":"a"}},"text":"T"}""", """{"clickEvent":{"action":"open_url","value":"https://example.com"},"color":"white","hoverEvent":{"action":"show_text","value":{"text":"a"}},"text":"T"}""")]
    [InlineData(Phase.Play, 754, """{"clickEvent":{"action":"open_url","value":"https://example.com"},"hoverEvent":{"action":"show_text","contents":{"text":"a"}},"text":"T"}""")]
    [InlineData(Phase.Play, 764, """{"clickEvent":{"action":"open_url","value":"https://example.com"},"hoverEvent":{"action":"show_text","contents":{"text":"a"}},"text":"T"}""")]
    [InlineData(Phase.Play, 769, """{"clickEvent":{"action":"open_url","value":"https://example.com"},"hoverEvent":{"action":"show_text","contents":{"text":"a"}},"text":"T"}""")]
    [InlineData(Phase.Play, 770, """{"click_event":{"action":"open_url","url":"https://example.com"},"hover_event":{"action":"show_text","value":{"text":"a"}},"text":"T"}""")]
    // A key can be there twice when somebody wrote the reason by hand
    [InlineData(Phase.Play, 340, """{"clickEvent":{"action":"open_url","value":"https://example.com"},"color":"red","color":"blue","hoverEvent":{"action":"show_text","value":{"text":"a"}},"text":"T"}""", """{"clickEvent":{"action":"open_url","value":"https://example.com"},"color":"blue","hoverEvent":{"action":"show_text","value":{"text":"a"}},"text":"T"}""")]
    [InlineData(Phase.Configuration, 769, """{"clickEvent":{"action":"open_url","value":"https://example.com"},"hoverEvent":{"action":"show_text","contents":{"text":"a"}},"text":"T"}""")]
    [InlineData(Phase.Login, 769, """{"clickEvent":{"action":"open_url","value":"https://example.com"},"hoverEvent":{"action":"show_text","contents":{"text":"a"}},"text":"T"}""")]
    [InlineData(Phase.Login, 758, """{"clickEvent":{"action":"open_url","value":"https://example.com"},"hoverEvent":{"action":"show_text","contents":{"text":"a"}},"text":"T"}""")]
    public void KickReasonKeepsItsClickAndHoverEvents(Phase phase, int protocol, string json, string? expected = null)
    {
        var protocolVersion = ProtocolVersion.Get(protocol);
        var isNbt = phase is not Phase.Login && protocolVersion >= ProtocolVersion.MINECRAFT_1_20_3;
        var mapping = phase switch
        {
            Phase.Login => PacketIdDefinitions.ClientboundLoginDisconnect,
            Phase.Configuration => PacketIdDefinitions.ClientboundConfigurationDisconnect,
            _ => PacketIdDefinitions.ClientboundPlayDisconnect
        };
        var packets = new Dictionary<MinecraftPacketIdMapping[], Type> { { mapping, phase is not Phase.Login && protocolVersion >= ProtocolVersion.MINECRAFT_1_20_2 ? typeof(NbtDisconnectPacket) : typeof(JsonDisconnectPacket) } };

        using var written = new MemoryStream();
        var packetStream = new MinecraftPacketMessageStream
        {
            BaseStream = StandIn.Create<ICompleteMessageStream>((_, arguments) =>
            {
                if (arguments is [ICompleteBinaryMessage message])
                    message.Stream.WriteTo(written);

                return null;
            })
        };

        packetStream.Registries.PacketIdSystem.ProtocolVersion = protocolVersion;
        packetStream.Registries.PacketIdSystem.ReplacePackets(Operation.Read, packets);
        packetStream.Registries.PacketIdSystem.ReplacePackets(Operation.Write, packets);

        using var channel = new SimpleMinecraftChannel(packetStream);
        using var client = new TcpClient();
        var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments is [Type type] && type == typeof(ILoggerFactory) ? NullLoggerFactory.Instance : null);
        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Services" ? services : null);
        var player = new MinecraftPlayer(client, context, "player", DateTimeOffset.UtcNow, protocolVersion);

        NetworkTransformations.Register(StandIn.Create<ILink>((method, _) => method.Name is "get_Player" ? player : channel), player, phase);

        using var stream = RecyclableStream.RecyclableMemoryStreamManager.GetStream();
        var buffer = new MinecraftBuffer(stream);
        buffer.WriteVarInt(mapping.Last(mapping => mapping.ProtocolVersion <= protocolVersion).Id);

        if (isNbt)
            buffer.WriteTag(NbtJsonSerializer.Deserialize(json), writeName: false);
        else
            buffer.WriteString(json);

        var packet = Assert.IsAssignableFrom<DisconnectPacket>(packetStream.DecodePacket(stream));

        Assert.NotNull(packet.Reason.Interactivity.ClickEvent);
        Assert.NotNull(packet.Reason.Interactivity.HoverEvent);

        packetStream.WritePacket((IMinecraftPacket)packet);
        written.Position = 0;

        var result = new MinecraftBuffer(written);
        result.ReadVarInt();

        var reason = isNbt ? NbtJsonSerializer.Serialize(result.ReadTag(readName: false)) : JsonNode.Parse(result.ReadString());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected ?? json), reason), reason?.ToJsonString());
    }
}
