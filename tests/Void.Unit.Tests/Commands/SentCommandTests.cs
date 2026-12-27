using System;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Events.Chat;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Registries;
using Void.Minecraft.Network.Registries.PacketId;
using Void.Minecraft.Network.Streams.Packet;
using Void.Minecraft.Players;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Plugins.Common.Services.Commands;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;
using ChatCommandPacket = Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Serverbound.ChatCommandPacket;
using ChatMessagePacket = Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1.Packets.Serverbound.ChatMessagePacket;
using CommandService = Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1.Commands.CommandService;
using NewCommandService = Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Commands.CommandService;
using OldChatMessagePacket = Void.Proxy.Plugins.ProtocolSupport.Java.v1_7_2_to_1_12_2.Packets.Serverbound.ChatMessagePacket;
using OldCommandService = Void.Proxy.Plugins.ProtocolSupport.Java.v1_7_2_to_1_12_2.Commands.CommandService;

namespace Void.Unit.Tests.Commands;

public class SentCommandTests
{
    [Theory]
    [InlineData(340, "spawn", "/spawn")]
    [InlineData(340, "/wand", "//wand")]
    [InlineData(758, "spawn", "/spawn")]
    [InlineData(758, "/wand", "//wand")]
    [InlineData(766, "spawn", "spawn")] // The packet for commands has no slash
    [InlineData(766, "/wand", "/wand")]
    public async Task CommandReachesTheServerWithItsWholeName(int protocolVersion, string command, string expected)
    {
        string? sent = null;

        var packetIds = StandIn.Create<IMinecraftPacketIdSystemRegistry>((_, _) => true);
        var registries = StandIn.Create<IRegistryHolder>((_, _) => packetIds);
        var stream = StandIn.Create<IMinecraftPacketMessageStream>((_, _) => registries);
        var channel = StandIn.Create<INetworkChannel>((method, arguments) =>
        {
            if (method.Name is nameof(INetworkChannel.TryGet))
            {
                arguments[0] = stream;
                return true;
            }

            sent = arguments[0] switch
            {
                OldChatMessagePacket packet => packet.Text,
                ChatMessagePacket packet => packet.Text,
                ChatCommandPacket packet => packet.Command,
                _ => sent
            };

            return null;
        });

        ILink? link = null;
        var events = StandIn.Create<IEventService>((_, _) => null);
        var links = StandIn.Create<ILinkService>((_, arguments) =>
        {
            arguments[1] = link;
            return true;
        });

        var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] is Type type && type == typeof(ILinkService) ? links : events);
        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Channel" ? channel : services);

        using var client = new TcpClient();
        var player = new MinecraftPlayer(client, context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.Get(protocolVersion));
        link = StandIn.Create<ILink>((method, _) => method.Name is "get_Player" ? player : channel);

        var commands = StandIn.Create<ICommandService>((_, _) => null);
        AbstractCommandService service = protocolVersion switch
        {
            340 => new OldCommandService(NullLogger<OldCommandService>.Instance, events, commands),
            758 => new CommandService(NullLogger<CommandService>.Instance, events, commands),
            _ => new NewCommandService(NullLogger<NewCommandService>.Instance, events, commands)
        };

        await service.OnChatMessageSend(new ChatCommandSendEvent(player, command, Side.Proxy), TestContext.Current.CancellationToken);

        Assert.Equal(expected, sent);
    }
}
