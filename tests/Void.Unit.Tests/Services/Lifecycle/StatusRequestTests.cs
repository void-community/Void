using System;
using System.Net.Sockets;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Links;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Dependencies;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1.Lifecycle;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Services.Lifecycle;

public class StatusRequestTests
{
    [Theory]
    [InlineData(Phase.Status, true, LinkStopReason.ServerDisconnected, true)]
    [InlineData(Phase.Play, true, LinkStopReason.ServerDisconnected, false)]
    [InlineData(Phase.Play, false, LinkStopReason.ServerDisconnected, true)] // Encrypted with a key that the proxy doesn't have
    [InlineData(Phase.Play, false, LinkStopReason.Requested, false)] // A plugin moves the player, which goes on after the link stops
    public async Task OnlyASessionThatCannotMoveEndsWithItsServer(Phase phase, bool hasPackets, LinkStopReason reason, bool isClosed)
    {
        var closed = false;
        var playerChannel = StandIn.Create<INetworkChannel>((method, _) =>
        {
            closed |= method.Name is nameof(INetworkChannel.Close);
            return method.Name is nameof(INetworkChannel.Has) ? hasPackets : null;
        });

        using var client = new TcpClient();
        var player = new MinecraftPlayer(client, StandIn.Create<IPlayerContext>((_, _) => null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_20) { Phase = phase };
        var link = StandIn.Create<ILink>((method, _) => method.Name is "get_PlayerChannel" ? playerChannel : null);
        var service = new LifecycleService(NullLogger<LifecycleService>.Instance, StandIn.Create<IEventService>((_, _) => null), StandIn.Create<IPlayerService>((_, _) => null));

        var container = new Container();
        container.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, container));
        var events = new EventService(NullLogger<EventService>.Instance, container);

        // The platform looks for the next server. It registers its listener before the plugins do.
        var platform = new NextServerSearch(() => closed);
        events.RegisterListeners(platform, service);

        await events.ThrowAsync(new LinkStoppedEvent(link, player, reason), TestContext.Current.CancellationToken);

        Assert.Equal(isClosed, platform.FoundClosedPlayer);
    }

    [Fact]
    public void PlayerOfAnotherGameIsLeftAlone()
    {
        var service = new LifecycleService(NullLogger<LifecycleService>.Instance, StandIn.Create<IEventService>((_, _) => null), StandIn.Create<IPlayerService>((_, _) => null));
        var link = StandIn.Create<ILink>((_, _) => throw new InvalidOperationException("The link of a player of another game is used"));
        var player = StandIn.Create<IPlayer>((_, _) => null);

        service.OnLinkStopped(new LinkStoppedEvent(link, player, LinkStopReason.ServerDisconnected));
    }

    private class NextServerSearch(Func<bool> isClosed) : IEventListener
    {
        public bool FoundClosedPlayer { get; private set; }

        [Subscribe]
        public void OnLinkStopped(LinkStoppedEvent @event)
        {
            FoundClosedPlayer = isClosed();
        }
    }
}
