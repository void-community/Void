using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Void.Minecraft.Components.Text;
using Void.Minecraft.Events;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Servers;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Essentials.Redirection;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Plugins.Essentials;

public class FailoverServiceTests
{
    [Fact]
    public async Task PlayerWithNoOtherServer_IsKickedWithTheWholeReasonOfItsServer()
    {
        var reason = Component.DeserializeSnbt("""{translate:"multiplayer.disconnect.banned.reason",with:["griefing"]}""");
        var kicks = new List<PlayerKickEvent>();
        var left = new TaskCompletionSource();

        var players = StandIn.Create<IPlayerService>((_, arguments) =>
        {
            if (arguments is [IPlayer, PlayerKickEvent kick, CancellationToken token])
            {
                Assert.Equal(TestContext.Current.CancellationToken, token);
                kicks.Add(kick);
                return new ValueTask(left.Task);
            }

            return null;
        });

        using var client = new TcpClient();
        var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments is [Type type] && type == typeof(IPlayerService) ? players : null);
        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Services" ? services : null);
        var player = new MinecraftPlayer(client, context, "player", DateTimeOffset.UtcNow, ProtocolVersion.Latest) { Phase = Phase.Play };

        var server = new RuntimeServer("a", "127.0.0.1", 25565);
        var link = StandIn.Create<ILink>((method, _) => method.Name is "get_Server" ? server : null);
        var failover = new FailoverService(StandIn.Create<IServerService>((_, _) => new IServer[] { server, new RuntimeServer("b", "127.0.0.1", 25566) }));

        var received = new MessageReceivedEvent(Side.Server, Side.Server, Side.Proxy, Direction.Clientbound, NbtDisconnectPacket.Create(reason), link, player);
        failover.OnMessageReceived(received);
        var kicking = failover.OnPlayerKick(new PlayerKickEvent(player, "No available servers to connect you to."), TestContext.Current.CancellationToken);

        Assert.True(received.Result);
        var second = Assert.IsType<MinecraftPlayerKickEvent>(Assert.Single(kicks));
        Assert.Same(reason, second.Reason);

        // The first kick only goes on once the player left with the second one
        Assert.False(kicking.IsCompleted);
        left.SetResult();
        await kicking;

        // The second kick comes by here too, and keeps the reason that a plugin gave it
        var replaced = Component.DeserializeSnbt("{text:replaced}");
        second.Reason = replaced;
        await failover.OnPlayerKick(second, TestContext.Current.CancellationToken);
        Assert.Same(replaced, second.Reason);

        // A kick that has a text component gets the reason, so it needs no second kick
        var kick = new MinecraftPlayerKickEvent(player);
        failover.OnMessageReceived(new MessageReceivedEvent(Side.Server, Side.Server, Side.Proxy, Direction.Clientbound, NbtDisconnectPacket.Create(reason), link, player));
        await failover.OnPlayerKick(kick, TestContext.Current.CancellationToken);

        Assert.Same(reason, kick.Reason);
        Assert.Single(kicks);

        // Without another server to look for, the kick reaches the player as the server sent it
        received = new MessageReceivedEvent(Side.Server, Side.Server, Side.Proxy, Direction.Clientbound, NbtDisconnectPacket.Create(reason), link, player);
        new FailoverService(StandIn.Create<IServerService>((_, _) => new IServer[] { server })).OnMessageReceived(received);

        Assert.False(received.Result);
    }
}
