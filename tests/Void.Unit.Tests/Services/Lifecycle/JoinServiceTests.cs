using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Links;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Dependencies;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Lifecycle;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Services.Lifecycle;

public class JoinServiceTests
{
    [Fact]
    public async Task PlayerJoinsWithTheJoinGameAndIsRedirectedByLaterLinks()
    {
        Assert.Equal([false, true, false], await JoinAsync(ProtocolVersion.MINECRAFT_1_20_2, firstLinks: [true, false, true]));
    }

    [Fact]
    public async Task PlayerOfAnotherVersionIsLeftToItsOwnPlugin()
    {
        Assert.Empty(await JoinAsync(ProtocolVersion.MINECRAFT_1_20, firstLinks: [true, false]));
    }

    /// <summary>Starts links one after another, and sends the player two messages through each. The second one is the Join Game.</summary>
    /// <returns>For each join that was reported, whether the player was redirected.</returns>
    private static async Task<IEnumerable<bool>> JoinAsync(ProtocolVersion protocolVersion, bool[] firstLinks)
    {
        using var client = new TcpClient();
        var join = new JoinService();
        var services = StandIn.Create<IServiceProvider>((_, _) => join);
        var player = new MinecraftPlayer(client, StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Services" ? services : null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, protocolVersion);
        var link = StandIn.Create<ILink>((_, _) => null);

        var container = new Container();
        var events = new EventService(NullLogger<EventService>.Instance, container);
        container.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, container));

        var joins = new JoinListener();
        events.RegisterListeners(join, joins, new LifecycleService(NullLogger<LifecycleService>.Instance, events, StandIn.Create<IPlayerService>((_, _) => null)));

        INetworkMessage[] messages = [StandIn.Create<INetworkMessage>((_, _) => null), (JoinGamePacket)RuntimeHelpers.GetUninitializedObject(typeof(JoinGamePacket))];

        foreach (var isFirstLink in firstLinks)
        {
            await events.ThrowAsync(new LinkStartedEvent(link, player, isFirstLink, IsAnonymous: false), TestContext.Current.CancellationToken);
            var count = joins.Redirected.Count;

            foreach (var message in messages)
            {
                Assert.Equal(count, joins.Redirected.Count);
                await events.ThrowAsync(new MessageSentEvent(Side.Server, Side.Proxy, Side.Client, Direction.Clientbound, message, link, player), TestContext.Current.CancellationToken);
            }
        }

        return joins.Redirected;
    }

    private class JoinListener : IEventListener
    {
        public List<bool> Redirected { get; } = [];

        [Subscribe]
        public void OnPlayerJoinedServer(PlayerJoinedServerEvent @event)
        {
            Redirected.Add(@event.IsRedirected);
        }
    }
}
