using System;
using System.Net.Sockets;
using System.Threading.Tasks;
using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Plugins.Common.Events;
using Void.Proxy.Plugins.ModsSupport.Forge;
using Void.Proxy.Plugins.ModsSupport.Forge.Packets;
using Void.Proxy.Plugins.ModsSupport.Forge.Services;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Plugins;

public class ForgeHandshakeServiceTests
{
    [Theory]
    [InlineData(Phase.Login)] // First join
    [InlineData(Phase.Play)] // Server switch
    public async Task DoesNotAnswerForAPlayerWhatForgePlayersNeverAnswer(Phase phase)
    {
        using var client = new TcpClient();
        var events = StandIn.Create<IEventService>((_, _) => null);
        var services = StandIn.Create<IServiceProvider>((_, _) => events);
        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Services" ? services : null);
        var player = new MinecraftPlayer(client, context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_20) { Phase = phase };
        var channel = StandIn.Create<INetworkChannel>((_, _) => null);
        var link = StandIn.Create<ILink>(
            (method, _) => method.Name switch
            {
                "get_Player" => player,
                "get_PlayerChannel" => channel,
                _ => null
            }
        );

        var service = new HandshakeService(context);

        var handshake = new ModdedHandshakePacket { ProtocolVersion = 763, ServerAddress = "localhost\0FML3\0", ServerPort = 25565, NextState = 2 };
        service.OnMessageReceived(new MessageReceivedEvent(Side.Client, Side.Client, Side.Proxy, Direction.Serverbound, handshake, link, player));

        // Message 5 of Forge's login handshake holds the server's mods, and needs no answer.
        var modData = new LoginPluginMessageEvent(player, link, LoginWrapperMessage.WrapperChannel, WrapLogin([5, 0]));
        await service.OnLoginPluginMessageEvent(modData, TestContext.Current.CancellationToken);

        Assert.False(modData.Result);
    }

    [Fact]
    public void HandsAServerTheHandshakeOfATransferredPlayerAsOneThatLogsIn()
    {
        using var client = new TcpClient();
        var player = new MinecraftPlayer(client, StandIn.Create<IPlayerContext>((_, _) => null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_21);
        var link = StandIn.Create<ILink>((_, _) => null);
        var service = new HandshakeService(player.Context);

        // State 3 is how a game says that a server transferred it here, which it can be since Minecraft 1.20.5.
        var handshake = new ModdedHandshakePacket { ProtocolVersion = 767, ServerAddress = "localhost\0FORGE", ServerPort = 25565, NextState = 3 };
        service.OnMessageReceived(new MessageReceivedEvent(Side.Client, Side.Client, Side.Proxy, Direction.Serverbound, handshake, link, player));

        var build = new HandshakeBuildEvent(player, link);
        service.OnServerboundHandshakeBuild(build);

        var sent = Assert.IsType<ModdedHandshakePacket>(build.Result?.Packet);
        Assert.Equal(2, sent.NextState);
        Assert.Equal(2, build.Result?.NextState);
        Assert.Equal("localhost\0FORGE", sent.ServerAddress);
    }

    private static byte[] WrapLogin(byte[] message)
    {
        var payload = new byte[64];
        var writer = new BufferSpan(payload);
        writer.WriteString("fml:handshake");
        writer.WriteVarInt(message.Length);
        writer.Write(message);

        return payload[..writer.Position];
    }
}
