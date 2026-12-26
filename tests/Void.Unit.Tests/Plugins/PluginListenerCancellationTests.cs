using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Dependencies;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Plugins;

public class PluginListenerCancellationTests : IAsyncLifetime
{
    private readonly CancellationTokenSource _unloading = new();
    private readonly ConcurrentQueue<object?> _loggedExceptions = new();
    private readonly DependencyService _dependencies;
    private readonly EventService _events;

    public PluginListenerCancellationTests()
    {
        var root = new Container();
        _dependencies = new DependencyService(NullLogger<DependencyService>.Instance, root);
        _events = new EventService(StandIn.Create<ILogger<EventService>>((method, arguments) =>
        {
            if (method.Name is nameof(ILogger.Log))
                _loggedExceptions.Enqueue(arguments[3]);

            return null;
        }), root);

        root.RegisterInstance<IEventService>(_events);
        root.RegisterInstance<IDependencyService>(_dependencies);
    }

    public async ValueTask InitializeAsync()
    {
        await _dependencies.CreateInstanceAsync<WaitingPlugin>(_unloading.Token);
        _dependencies.Register(services => services.AddSingleton<WaitingService>());
        await _dependencies.CreateInstanceAsync<WaitingListener>();
        await _dependencies.CreateInstanceAsync<WaitingListener>(TestContext.Current.CancellationToken);

        _events.RegisterListeners(new LastListener());
    }

    public ValueTask DisposeAsync()
    {
        _unloading.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task PluginThatUnloadsStopsItsRunningListeners()
    {
        var @event = new TestEvent();
        var invocation = _events.ThrowAsync(@event, TestContext.Current.CancellationToken).AsTask();

        Assert.False(invocation.IsCompleted);
        await _unloading.CancelAsync();
        await invocation.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(5, @event.Listeners);
        Assert.Empty(_loggedExceptions);
    }

    [Fact]
    public async Task PluginThatUnloadsStopsTheListenersOfItsLibraries()
    {
        var context = new AssemblyLoadContext(nameof(PluginThatUnloadsStopsTheListenersOfItsLibraries), isCollectible: true);
        var libraryListener = LoadTypeInItsOwnAssembly(context, "Library", typeof(LibraryListener));
        await _dependencies.CreateInstanceAsync<IPlugin>(LoadTypeInItsOwnAssembly(context, "Plugin", typeof(PluginWithLibrary)), _unloading.Token);
        _dependencies.Register(services => services.AddSingleton(libraryListener));

        var invocation = _events.ThrowAsync(new LibraryEvent(), TestContext.Current.CancellationToken).AsTask();

        Assert.False(invocation.IsCompleted);
        await _unloading.CancelAsync();
        await invocation.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ListenerIsAlsoStoppedByTheTokenItWasCreatedWith()
    {
        using var match = new CancellationTokenSource();
        await _dependencies.CreateInstanceAsync<LibraryListener>(match.Token);
        var invocation = _events.ThrowAsync(new LibraryEvent(), TestContext.Current.CancellationToken).AsTask();

        Assert.False(invocation.IsCompleted);
        await match.CancelAsync();
        await invocation.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CanceledListenerThatFailsDoesNotFailTheEvent()
    {
        _events.RegisterListeners(_unloading.Token, new FailingListener());
        var invocation = _events.ThrowAsync(new FailingEvent(), TestContext.Current.CancellationToken).AsTask();

        Assert.False(invocation.IsCompleted);
        await _unloading.CancelAsync();
        await invocation.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.IsType<ObjectDisposedException>(Assert.Single(_loggedExceptions));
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

    private static Type LoadTypeInItsOwnAssembly(AssemblyLoadContext context, string name, Type baseType)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        assembly.DefineDynamicModule(name).DefineType(name, TypeAttributes.Public, baseType).CreateType();

        using var stream = new MemoryStream();
        assembly.Save(stream);
        stream.Position = 0;

        return context.LoadFromStream(stream).GetTypes().Single();
    }

    public sealed class LibraryEvent : IEvent;

    public abstract class PluginWithLibrary : IPlugin
    {
        public string Name => GetType().Name;
    }

    public class LibraryListener : IEventListener
    {
        [Subscribe]
        public async ValueTask OnLibraryEvent(LibraryEvent @event, CancellationToken cancellationToken) => await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    public sealed class FailingEvent : IEvent;

    public sealed class FailingListener : IEventListener
    {
        [Subscribe]
        public async ValueTask OnFailing(FailingEvent @event, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw new ObjectDisposedException("a service of the plugin");
            }
        }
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

    // Not registered as a service
    public sealed class WaitingListener : IEventListener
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
