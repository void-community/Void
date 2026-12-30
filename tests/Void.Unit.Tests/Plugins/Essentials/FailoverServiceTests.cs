using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Components.Text;
using Void.Minecraft.Events;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Servers;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Events;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Dependencies;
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

    [Fact]
    public async Task PlayerThatIsTransferredToItsNextServer_TakesTheReasonOfItsKickAlong()
    {
        var reason = Component.DeserializeSnbt("{text:griefing}");

        using var client = new TcpClient();
        var context = StandIn.Create<IPlayerContext>((_, _) => null);
        var player = new MinecraftPlayer(client, context, "player", DateTimeOffset.UtcNow, ProtocolVersion.Latest) { Phase = Phase.Play };
        var cameBack = new MinecraftPlayer(client, context, "player", DateTimeOffset.UtcNow, ProtocolVersion.Latest);

        var server = new RuntimeServer("a", "127.0.0.1", 25565);
        var link = StandIn.Create<ILink>((method, _) => method.Name is "get_Server" ? server : null);
        var servers = StandIn.Create<IServerService>((_, _) => new IServer[] { server, new RuntimeServer("b", "127.0.0.1", 25566) });

        // The player that is kicked, whose game is then transferred to the other server
        var failover = new FailoverService(servers);
        failover.OnMessageReceived(new MessageReceivedEvent(Side.Server, Side.Server, Side.Proxy, Direction.Clientbound, NbtDisconnectPacket.Create(reason), link, player));

        var transferring = new PlayerTransferringEvent(player, []);
        failover.OnPlayerTransferring(transferring);

        // It has left for the other server, so a kick of it by the proxy is no longer the server's
        var kick = new MinecraftPlayerKickEvent(player);
        await failover.OnPlayerKick(kick, TestContext.Current.CancellationToken);
        Assert.Null(kick.Reason);

        // The player that the game comes back as, which is kicked with the reason when the other server doesn't take it either
        var next = new FailoverService(servers);
        next.OnPlayerTransferred(new PlayerTransferredEvent(cameBack, [.. transferring.State]));

        kick = new MinecraftPlayerKickEvent(cameBack);
        await next.OnPlayerKick(kick, TestContext.Current.CancellationToken);
        Assert.Same(reason, kick.Reason);
    }

    [Fact]
    public async Task PlayerThatIsTransferred_TakesOnlyItsOwnKickAlong()
    {
        var server = new RuntimeServer("a", "127.0.0.1", 25565);
        (IServer Server, Component Reason) kick = (server, Component.DeserializeSnbt("{text:griefing}"));
        (IServer Server, Component Reason) kickOfOther = (server, Component.DeserializeSnbt("{text:spamming}"));

        // Every player has a failover of its own, the way Essentials registers it, and the proxy's events tell the one of the player they are about
        var root = new Container();
        var dependencies = new DependencyService(NullLogger<DependencyService>.Instance, root);
        var events = new EventService(NullLogger<EventService>.Instance, root);

        root.RegisterInstance<IEventService>(events);
        root.RegisterInstance<IDependencyService>(dependencies);
        root.RegisterInstance(StandIn.Create<IServerService>((_, _) => Array.Empty<IServer>()));

        // Only the players' services are created here, so the other services of Essentials need nothing of the proxy
        var registering = StandIn.Create<IDependencyService>((_, arguments) =>
        {
            if (arguments is [Action<ServiceCollection> configure, ..])
                dependencies.Register(configure, activate: false);

            return null;
        });

        var plugin = new Void.Proxy.Plugins.Essentials.Plugin(registering, StandIn.Create<IConsoleService>((_, _) => null));
        plugin.OnPluginLoading(new PluginLoadingEvent(plugin));

        var transferred = DependencyServiceTests.PlayerContext(1);
        var other = DependencyServiceTests.PlayerContext(2);
        dependencies.ActivatePlayerScope(transferred);
        dependencies.ActivatePlayerScope(other);

        // The other player has a kick of its own, and gives nothing of it away when this player leaves for its transfer
        await events.ThrowAsync(new PlayerTransferredEvent(other.Player, [kickOfOther]), TestContext.Current.CancellationToken);

        var transferring = new PlayerTransferringEvent(transferred.Player, []);
        await events.ThrowAsync(transferring, TestContext.Current.CancellationToken);
        Assert.Empty(transferring.State);

        // Nor does it take the kick that this player comes back with
        await events.ThrowAsync(new PlayerTransferredEvent(transferred.Player, [kick]), TestContext.Current.CancellationToken);

        var kicking = new MinecraftPlayerKickEvent(other.Player);
        await events.ThrowAsync(kicking, TestContext.Current.CancellationToken);
        Assert.Same(kickOfOther.Reason, kicking.Reason);

        kicking = new MinecraftPlayerKickEvent(transferred.Player);
        await events.ThrowAsync(kicking, TestContext.Current.CancellationToken);
        Assert.Same(kick.Reason, kicking.Reason);
    }

    [Fact]
    public async Task PlayerThatIsTransferredWithoutAKick_TakesNoneAlong()
    {
        using var client = new TcpClient();
        var player = new MinecraftPlayer(client, StandIn.Create<IPlayerContext>((_, _) => null), "player", DateTimeOffset.UtcNow, ProtocolVersion.Latest);
        var failover = new FailoverService(StandIn.Create<IServerService>((_, _) => Array.Empty<IServer>()));

        var transferring = new PlayerTransferringEvent(player, []);
        failover.OnPlayerTransferring(transferring);
        Assert.Empty(transferring.State);

        // What other listeners handed over is theirs
        failover.OnPlayerTransferred(new PlayerTransferredEvent(player, ["of another listener"]));

        var kick = new MinecraftPlayerKickEvent(player);
        await failover.OnPlayerKick(kick, TestContext.Current.CancellationToken);
        Assert.Null(kick.Reason);
    }
}
