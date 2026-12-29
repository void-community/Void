using System;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Events;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Events;

// The listeners that come and go fill the thread pool for a while. Tests running in parallel would become slow and pass their timeouts.
[CollectionDefinition(DisableParallelization = true)]
public class EventServiceTestsCollection;

[Collection(typeof(EventServiceTestsCollection))]
public class EventServiceTests
{
    [Fact]
    public async Task EventsReachListenersWhileOtherListenersComeAndGo()
    {
        // Players register and unregister their listeners on threads of their own, while events of other players are invoked.
        const int eventCount = 20_000;

        var events = CreateEvents();
        var listener = new CountingListener();
        events.RegisterListeners(listener);

        using var churnCancellation = new CancellationTokenSource();
        var churn = Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            while (!churnCancellation.IsCancellationRequested)
            {
                var otherListener = new CountingListener();
                events.RegisterListeners(otherListener);
                events.UnregisterListeners(otherListener);
            }
        })));

        try
        {
            await Parallel.ForAsync(0, eventCount, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (_, cancellationToken) => await events.ThrowAsync(new CountedEvent(), cancellationToken));
        }
        finally
        {
            await churnCancellation.CancelAsync();
            await churn;
        }

        Assert.Equal(eventCount, listener.Count);
    }

    [Fact]
    public async Task ListenerUnregisteredDuringAnEventDoesNotReceiveIt()
    {
        var events = CreateEvents();
        var unregistered = new CountingListener();
        var registered = new CountingListener();
        events.RegisterListeners(new UnregisteringListener(events, unregistered), unregistered, registered);

        await events.ThrowAsync(new CountedEvent(), TestContext.Current.CancellationToken);

        Assert.Equal(0, unregistered.Count);
        Assert.Equal(1, registered.Count);
    }

    [Fact]
    public async Task ListenerOfAPlayerReceivesTheEventsOfThatPlayer()
    {
        var events = CreateEvents();
        using var client = new TcpClient();
        var listener = new PlayerListener();
        events.RegisterListeners(Player(client, ProtocolVersion.Oldest), TestContext.Current.CancellationToken, listener);

        // The proxy replaces the object of a player once it knows more about it
        await events.ThrowAsync(new PlayerEvent(Player(client, ProtocolVersion.Latest)), TestContext.Current.CancellationToken);
        using var otherClient = new TcpClient();
        await events.ThrowAsync(new PlayerEvent(Player(otherClient, ProtocolVersion.Latest)), TestContext.Current.CancellationToken);
        await events.ThrowAsync(new CountedEvent(), TestContext.Current.CancellationToken);

        Assert.Equal((1, 2, 1), (listener.OwnPlayerEvents, listener.PlayerEvents, listener.OtherEvents));
    }

    private static MinecraftPlayer Player(TcpClient client, ProtocolVersion version)
    {
        return new MinecraftPlayer(client, StandIn.Create<IPlayerContext>((_, _) => null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, version);
    }

    private static EventService CreateEvents()
    {
        return new EventService(NullLogger<EventService>.Instance);
    }

    public sealed record CountedEvent : IEvent;

    public sealed record PlayerEvent(IPlayer Player) : IScopedEvent;

    public sealed class PlayerListener : IEventListener
    {
        public int OwnPlayerEvents { get; private set; }
        public int PlayerEvents { get; private set; }
        public int OtherEvents { get; private set; }

        [Subscribe]
        public void OnOwnPlayerEvent(PlayerEvent @event) => OwnPlayerEvents++;

        [Subscribe(bypassScopedFilter: true)]
        public void OnPlayerEvent(PlayerEvent @event) => PlayerEvents++;

        [Subscribe]
        public void OnCountedEvent(CountedEvent @event) => OtherEvents++;
    }

    public sealed class UnregisteringListener(EventService events, IEventListener listener) : IEventListener
    {
        [Subscribe]
        public void OnCountedEvent(CountedEvent @event)
        {
            events.UnregisterListeners(listener);
        }
    }

    public sealed class CountingListener : IEventListener
    {
        private int _count;

        public int Count => _count;

        [Subscribe]
        public void OnCountedEvent(CountedEvent @event)
        {
            Interlocked.Increment(ref _count);
        }
    }
}
