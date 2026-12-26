using System;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Dependencies;
using Xunit;

namespace Void.Unit.Tests.Plugins;

public class PluginListenerCancellationTests
{
    private readonly CancellationTokenSource _unloading = new();
    private readonly EventService _events;

    public PluginListenerCancellationTests()
    {
        var root = new Container();
        var dependencies = new DependencyService(NullLogger<DependencyService>.Instance, root);
        _events = new EventService(NullLogger<EventService>.Instance, root);

        root.RegisterInstance<IEventService>(_events);
        root.RegisterInstance<IDependencyService>(dependencies);

        dependencies.CreateInstance<WaitingPlugin>(_unloading.Token);
        dependencies.Register(services => services.AddSingleton<WaitingService>());

        _events.RegisterListeners(new LastListener());
    }

    [Fact]
    public async Task PluginThatUnloadsStopsItsRunningListeners()
    {
        var @event = new TestEvent();
        var invocation = _events.ThrowAsync(@event, TestContext.Current.CancellationToken).AsTask();

        Assert.False(invocation.IsCompleted);
        await _unloading.CancelAsync();
        await invocation.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(3, @event.Listeners);
    }

    [Fact]
    public async Task CancellationByTheCallerStillReachesTheCaller()
    {
        using var caller = new CancellationTokenSource();
        var @event = new TestEvent();
        var invocation = _events.ThrowAsync(@event, caller.Token).AsTask();

        await caller.CancelAsync();
        await _unloading.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invocation.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.Equal(1, @event.Listeners);
    }

    [Fact]
    public async Task CancellationByTheListenerStillReachesTheCaller()
    {
        _events.RegisterListeners(_unloading.Token, new TimeoutListener());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _events.ThrowAsync(new TimeoutEvent(), TestContext.Current.CancellationToken).AsTask());
    }

    public sealed class TimeoutEvent : IEvent;

    public sealed class TimeoutListener : IEventListener
    {
        [Subscribe]
        public ValueTask OnTimeout(TimeoutEvent @event) => ValueTask.FromException(new TaskCanceledException());
    }

    public sealed class TestEvent : IEvent
    {
        public int Listeners { get; set; }
    }

    public sealed class WaitingPlugin : IPlugin
    {
        public string Name => nameof(WaitingPlugin);

        [Subscribe]
        public async ValueTask OnTestEvent(TestEvent @event, CancellationToken cancellationToken)
        {
            @event.Listeners++;
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    public sealed class WaitingService : IEventListener
    {
        [Subscribe]
        public async ValueTask OnTestEvent(TestEvent @event, CancellationToken cancellationToken)
        {
            @event.Listeners++;
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    public sealed class LastListener : IEventListener
    {
        [Subscribe]
        public void OnTestEvent(TestEvent @event) => @event.Listeners++;
    }
}
