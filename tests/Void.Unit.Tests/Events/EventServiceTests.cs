using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Plugins.Dependencies;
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

    private static EventService CreateEvents()
    {
        var container = new Container();
        container.RegisterInstance(StandIn.Create<IDependencyService>((_, _) => null));
        return new EventService(NullLogger<EventService>.Instance, container);
    }

    public sealed record CountedEvent : IEvent;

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
