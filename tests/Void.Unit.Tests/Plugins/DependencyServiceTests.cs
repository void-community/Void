using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using DryIoc.Microsoft.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Dependencies;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Plugins;

public class DependencyServiceTests
{
    public static MatrixTheoryData<Type, ServiceLifetime> DisposableServices => new(
        [typeof(SyncService), typeof(AsyncService), typeof(SyncAndAsyncService)],
        [ServiceLifetime.Singleton, ServiceLifetime.Scoped, ServiceLifetime.Transient]);

    [Fact]
    public async Task PlayersJoiningAndLeavingAtOnceLeaveAPluginThatUnloads()
    {
        // Players join and leave on threads of their own, while the proxy may be shutting down and unloading plugins.
        var root = new Container();
        root.RegisterInstance(StandIn.Create<IEventService>((method, _) => method.Name is "get_Listeners" ? Array.Empty<IEventListener>() : null));

        var dependencies = new DependencyService(NullLogger<DependencyService>.Instance, root);
        var plugin = await dependencies.CreateInstanceAsync<TestPlugin>(TestContext.Current.CancellationToken);
        var playerNumber = 0;

        await Parallel.ForAsync(0, 4000, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (index, cancellationToken) =>
        {
            var context = PlayerContext(Interlocked.Increment(ref playerNumber));
            dependencies.ActivatePlayerScope(context);

            if (index % 2 is 0)
                await dependencies.DisposePlayerScopeAsync(context, cancellationToken);
        });

        await dependencies.OnPluginUnloaded(new PluginUnloadedEvent(plugin), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false, typeof(ILinkService), false)]
    [InlineData(true, typeof(ILinkService), false)]
    [InlineData(true, typeof(IPlayerService), true)] // The proxy's container has it
    [InlineData(true, typeof(ILogger<TestPlugin>), false)] // The proxy's container has it, but would keep the plugin alive with it
    public async Task LookupContinuesWhenAPluginUnloadsMeanwhile(bool hasAnswered, Type serviceType, bool isFound)
    {
        var root = new Container();
        root.Register(typeof(ILogger<>), typeof(NullLogger<>));
        root.RegisterDelegate(_ => StandIn.Create<IPlayerService>((_, _) => null));
        root.RegisterInstance(StandIn.Create<IEventService>((method, _) => method.Name is "get_Listeners" ? Array.Empty<IEventListener>() : null));

        var dependencies = new DependencyService(NullLogger<DependencyService>.Instance, root);
        var plugin = await dependencies.CreateInstanceAsync<TestPlugin>(TestContext.Current.CancellationToken);
        Task? unload = null;

        var unloadingAnswer = StandIn.Create<IServiceProviderIsService>((_, _) =>
        {
            unload = dependencies.OnPluginUnloaded(new PluginUnloadedEvent(plugin), TestContext.Current.CancellationToken).AsTask();
            return hasAnswered;
        });

        // The lookup asks the plugin, the proxy, and then the plugin again, which has a container of its own and one for each player. The
        // plugin unloads right after it answered that it has the service, or while the proxy is asked.
        if (hasAnswered)
            dependencies.Register(services => services.AddSingleton(unloadingAnswer), activate: false);
        else
            root.RegisterInstance(unloadingAnswer);

        Assert.Equal(isFound, dependencies.GetEntryPoint(PlayerContext(1).Player).GetService(serviceType) is not null);

        Assert.NotNull(unload);
        await unload;
    }

    [Theory]
    [MemberData(nameof(DisposableServices))]
    public async Task PluginThatUnloadsDisposesItsServices(Type serviceType, ServiceLifetime lifetime)
    {
        // Issue #2020: a service that is only IAsyncDisposable was skipped, and its connection kept the plugin alive.
        var (events, dependencies) = CreateServices();
        var plugin = await dependencies.CreateInstanceAsync<TestPlugin>(TestContext.Current.CancellationToken);
        dependencies.Register(services => services.Add(new ServiceDescriptor(serviceType, serviceType, lifetime)), activate: false);

        var service = Resolve(dependencies, PlayerContext(1), serviceType);
        await events.ThrowAsync(new PluginUnloadedEvent(plugin), TestContext.Current.CancellationToken);

        Assert.Equal(1, service.Disposals);
    }

    [Theory]
    [InlineData(typeof(SyncService))]
    [InlineData(typeof(AsyncService))]
    [InlineData(typeof(SyncAndAsyncService))]
    public async Task PluginThatUnloadsDisposesItsInstances(Type serviceType)
    {
        var (events, dependencies) = CreateServices();
        var plugin = await dependencies.CreateInstanceAsync<TestPlugin>(TestContext.Current.CancellationToken);
        var service = Assert.IsAssignableFrom<TestService>(Activator.CreateInstance(serviceType));

        dependencies.Register(services => services.AddSingleton(service));
        await events.ThrowAsync(new PluginUnloadedEvent(plugin), TestContext.Current.CancellationToken);

        Assert.Equal(1, service.Disposals);
    }

    [Theory]
    [InlineData(typeof(SyncService))]
    [InlineData(typeof(AsyncService))]
    [InlineData(typeof(SyncAndAsyncService))]
    public async Task TransientServiceIsDisposedWithItsOwner(Type serviceType)
    {
        var (events, dependencies) = CreateServices();
        var plugin = await dependencies.CreateInstanceAsync<TestPlugin>(TestContext.Current.CancellationToken);

        dependencies.Register(services => services
            .AddTransient(typeof(TestService), serviceType)
            .AddSingleton<SingletonOwner>()
            .AddScoped<ScopedOwner>(), activate: false);

        // The player's scope creates the singleton too, but the singleton outlives the player.
        var player = PlayerContext(1);
        var services = dependencies.GetEntryPoint(player.Player);
        var ofScoped = services.GetRequiredService<ScopedOwner>().Service;
        var ofSingleton = services.GetRequiredService<SingletonOwner>().Service;
        var ofPlayer = services.GetRequiredService<TestService>();
        var ofPlugin = dependencies.GetEntryPoint(typeof(TestPlugin).Assembly).GetRequiredService<TestService>();

        await dependencies.DisposePlayerScopeAsync(player, TestContext.Current.CancellationToken);
        Assert.Equal([1, 1, 0, 0], [ofScoped.Disposals, ofPlayer.Disposals, ofSingleton.Disposals, ofPlugin.Disposals]);

        await events.ThrowAsync(new PluginUnloadedEvent(plugin), TestContext.Current.CancellationToken);
        Assert.Equal([1, 1, 1, 1], [ofScoped.Disposals, ofPlayer.Disposals, ofSingleton.Disposals, ofPlugin.Disposals]);
    }

    [Theory]
    [InlineData(typeof(AsyncService))]
    [InlineData(typeof(SyncAndAsyncService))]
    public async Task SingletonBehindATransientServiceOutlivesThePlayer(Type serviceType)
    {
        var (events, dependencies) = CreateServices();
        var plugin = await dependencies.CreateInstanceAsync<TestPlugin>(TestContext.Current.CancellationToken);

        dependencies.Register(services => services
            .AddSingleton(serviceType)
            .AddTransient(provider => (TestService)provider.GetRequiredService(serviceType)), activate: false);

        var player = PlayerContext(1);
        var singleton = Resolve(dependencies, player, typeof(TestService));

        await dependencies.DisposePlayerScopeAsync(player, TestContext.Current.CancellationToken);
        Assert.Equal(0, singleton.Disposals);

        await events.ThrowAsync(new PluginUnloadedEvent(plugin), TestContext.Current.CancellationToken);
        Assert.Equal(1, singleton.Disposals);
    }

    [Fact]
    public async Task PluginThatFailsToStartDisposesItsServices()
    {
        var (_, dependencies) = CreateServices();

        await Assert.ThrowsAnyAsync<Exception>(async () => await dependencies.CreateInstanceAsync<FailingPlugin>(TestContext.Current.CancellationToken));

        Assert.Equal(1, FailingPlugin.Service?.Disposals);
    }

    [Theory]
    [InlineData(typeof(SyncService))]
    [InlineData(typeof(AsyncService))]
    [InlineData(typeof(SyncAndAsyncService))]
    public async Task PlayerThatLeavesDisposesItsOwnServicesOnce(Type serviceType)
    {
        var (events, dependencies) = CreateServices();
        var plugin = await dependencies.CreateInstanceAsync<TestPlugin>(TestContext.Current.CancellationToken);
        dependencies.Register(services => services.AddScoped(serviceType), activate: false);

        var leaving = PlayerContext(1);
        var leavingService = Resolve(dependencies, leaving, serviceType);
        var stayingService = Resolve(dependencies, PlayerContext(2), serviceType);

        await dependencies.DisposePlayerScopeAsync(leaving, TestContext.Current.CancellationToken);

        Assert.Equal(1, leavingService.Disposals);
        Assert.Equal(0, stayingService.Disposals);

        await events.ThrowAsync(new PluginUnloadedEvent(plugin), TestContext.Current.CancellationToken);

        Assert.Equal(1, leavingService.Disposals);
        Assert.Equal(1, stayingService.Disposals);
    }

    [Theory]
    [InlineData(ServiceLifetime.Scoped, typeof(EventListener), 1)]
    [InlineData(ServiceLifetime.Scoped, typeof(IPlayerEventListener), 1)]
    [InlineData(ServiceLifetime.Singleton, typeof(EventListener), 1)]
    [InlineData(ServiceLifetime.Transient, typeof(EventListener), 2)]
    public async Task OnlyScopedListenersAreLimitedToTheirPlayer(ServiceLifetime lifetime, Type serviceType, int listenersPerEvent)
    {
        var (events, dependencies) = CreateServices();
        dependencies.Register(services => services.Add(new ServiceDescriptor(serviceType, typeof(EventListener), lifetime)), activate: false);

        IPlayerContext[] players = [PlayerContext(1), PlayerContext(2)];

        foreach (var player in players)
            dependencies.GetEntryPoint(player.Player).GetRequiredService(serviceType);

        foreach (var player in players)
        {
            var @event = new PlayerEvent(player.Player);
            await events.ThrowAsync(@event, TestContext.Current.CancellationToken);

            Assert.Equal(listenersPerEvent, @event.Listeners.Count);
        }
    }

    [Fact]
    public async Task ScopedListenerHearsNoOtherPlayerWhileItsPluginUnloads()
    {
        var root = new Container(DryIocAdapter.MicrosoftDependencyInjectionRules);
        var events = new EventService(NullLogger<EventService>.Instance);
        var dependencies = new DependencyService(NullLogger<DependencyService>.Instance, root);
        var otherPlayersEvent = new PlayerEvent(PlayerContext(2).Player);
        Task? otherPlayer = null;

        root.RegisterInstance(StandIn.Create<IEventService>((method, arguments) =>
        {
            // The services of the plugin are gone when its listeners are removed. An event of another player comes right then.
            if (method.Name is nameof(IEventService.UnregisterListeners))
                otherPlayer = events.ThrowAsync(otherPlayersEvent, TestContext.Current.CancellationToken).AsTask();

            return method.Invoke(events, arguments);
        }));

        var plugin = await dependencies.CreateInstanceAsync<TestPlugin>(TestContext.Current.CancellationToken);
        dependencies.Register(services => services.AddScoped<EventListener>(), activate: false);
        dependencies.ActivatePlayerScope(PlayerContext(1));

        await dependencies.OnPluginUnloaded(new PluginUnloadedEvent(plugin), TestContext.Current.CancellationToken);

        Assert.NotNull(otherPlayer);
        await otherPlayer;
        Assert.Empty(otherPlayersEvent.Listeners);
        Assert.Empty(events.Listeners);
    }

    [Fact]
    public async Task ListenerWhosePlayerLeavesAsItIsCreatedIsNotRegistered()
    {
        var (events, dependencies) = CreateServices();
        var player = PlayerContext(1);
        Task? leaving = null;

        dependencies.Register(services => services.AddScoped(_ =>
        {
            leaving = dependencies.DisposePlayerScopeAsync(player, TestContext.Current.CancellationToken).AsTask();
            return new EventListener();
        }), activate: false);

        dependencies.GetEntryPoint(player.Player).GetService<EventListener>();

        Assert.NotNull(leaving);
        await leaving;
        Assert.Empty(events.Listeners.OfType<EventListener>());
    }

    [Fact]
    public async Task PlayerThatLeavesHasNoListenersWhileItsServicesAreDisposed()
    {
        var (events, dependencies) = CreateServices();
        Action<ServiceCollection> configure = services => services.AddScoped<PlayerListener>();

        // Two plugins. A delegate to another delegate belongs to an assembly of .NET, which stands in for the second one.
        dependencies.Register(configure, activate: false);
        dependencies.Register(new Action<ServiceCollection>(configure.Invoke), activate: false);

        var player = PlayerContext(1);
        dependencies.ActivatePlayerScope(player);

        var listeners = events.Listeners.OfType<PlayerListener>().ToArray();
        await dependencies.DisposePlayerScopeAsync(player, TestContext.Current.CancellationToken);

        Assert.Equal([0, 0], listeners.Select(listener => listener.ListenersWhenDisposed));
    }

    [Theory(Timeout = 30_000)]
    [InlineData(typeof(FailingSyncService))]
    [InlineData(typeof(FailingAsyncService))]
    [InlineData(typeof(BlockingService))]
    public async Task ServiceThatFailsToDisposeDoesNotKeepTheOthers(Type failingServiceType)
    {
        var (events, dependencies) = CreateServices();
        var plugin = await dependencies.CreateInstanceAsync<TestPlugin>(TestContext.Current.CancellationToken);
        dependencies.Register(services => services.AddSingleton<SyncService>().AddSingleton(failingServiceType).AddScoped<AsyncService>(), activate: false);

        // Services are disposed in the reverse order, so the failing one comes before the other singleton.
        var player = PlayerContext(1);
        var singleton = Resolve(dependencies, player, typeof(SyncService));
        var failing = Resolve(dependencies, player, failingServiceType);
        var scoped = Resolve(dependencies, player, typeof(AsyncService));

        await events.ThrowAsync(new PluginUnloadedEvent(plugin), TestContext.Current.CancellationToken);

        Assert.Equal(1, failing.Disposals);
        Assert.Equal(1, singleton.Disposals);
        Assert.Equal(1, scoped.Disposals);
    }

    [Fact(Timeout = 30_000)]
    public async Task ServicesThatNeverFinishDisposingShareOneLimit()
    {
        var (events, dependencies) = CreateServices();
        var plugin = await dependencies.CreateInstanceAsync<TestPlugin>(TestContext.Current.CancellationToken);
        dependencies.Register(services => services.AddTransient<HangingService>(), activate: false);

        // Three services for each of three players
        var players = new[] { PlayerContext(1), PlayerContext(2), PlayerContext(3) };
        var services = players.SelectMany(player => Enumerable.Range(0, 3).Select(_ => Resolve(dependencies, player, typeof(HangingService)))).ToArray();

        // The limit is 5 seconds. It would be 15 if either the players or the services of a player had one each.
        await events.ThrowAsync(new PluginUnloadedEvent(plugin), TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(12), TestContext.Current.CancellationToken);

        // Nothing waits for the last ones, but they are disposed too
        Assert.True(SpinWait.SpinUntil(() => services.All(service => service.Disposals is 1), TimeSpan.FromSeconds(10)));
    }

    [Fact(Timeout = 30_000)]
    public async Task CancellingEndsTheWaitForAServiceThatNeverFinishesDisposing()
    {
        var (_, dependencies) = CreateServices();
        dependencies.Register(services => services.AddScoped<HangingService>(), activate: false);

        var player = PlayerContext(1);
        var service = Resolve(dependencies, player, typeof(HangingService));

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var disposal = dependencies.DisposePlayerScopeAsync(player, cancellation.Token).AsTask();
        Assert.True(SpinWait.SpinUntil(() => service.Disposals is 1, TimeSpan.FromSeconds(3)));
        await cancellation.CancelAsync();

        // The limit of 5 seconds would end the wait too, but later
        await disposal.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    // The dependency service hears of the unload through the event, as in the proxy. The event ends only after its listeners have.
    private static (EventService Events, DependencyService Dependencies) CreateServices()
    {
        var root = new Container(DryIocAdapter.MicrosoftDependencyInjectionRules);
        var events = new EventService(NullLogger<EventService>.Instance);
        var dependencies = new DependencyService(NullLogger<DependencyService>.Instance, root);

        root.RegisterInstance<IEventService>(events);
        root.RegisterInstance<IDependencyService>(dependencies);
        events.RegisterListeners(dependencies);

        return (events, dependencies);
    }

    private static TestService Resolve(DependencyService dependencies, IPlayerContext context, Type serviceType)
    {
        return (TestService)dependencies.GetEntryPoint(context.Player).GetRequiredService(serviceType);
    }

    internal static IPlayerContext PlayerContext(int stableHashCode)
    {
        IPlayerContext? context = null;
        var player = StandIn.Create<IPlayer>((method, _) => method.Name switch
        {
            nameof(IPlayer.GetStableHashCode) => stableHashCode,
            "get_Client" => new TcpClient(),
            "get_Context" => context,
            _ => null
        });

        context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Player" ? player : null);
        return context;
    }

    // The players' scopes are opened in the container of each plugin, such as this one.
    public sealed class TestPlugin : IPlugin
    {
        public string Name => nameof(TestPlugin);
    }

    public sealed class FailingPlugin : IPlugin
    {
        public FailingPlugin(IDependencyService dependencies)
        {
            dependencies.Register(services => services.AddSingleton<AsyncService>());
            Service = dependencies.GetService<AsyncService>();

            throw new InvalidOperationException("synthetic failure");
        }

        public static AsyncService? Service { get; private set; }

        public string Name => nameof(FailingPlugin);
    }

    public sealed record SingletonOwner(TestService Service);

    public sealed record ScopedOwner(TestService Service);

    public abstract class TestService
    {
        public int Disposals { get; protected set; }
    }

    public sealed class SyncService : TestService, IDisposable
    {
        public void Dispose()
        {
            Disposals++;
        }
    }

    public sealed class AsyncService : TestService, IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            // Closing a connection takes a while. Whoever doesn't wait for it finds the service not disposed yet.
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            Disposals++;
        }
    }

    public sealed class SyncAndAsyncService : TestService, IDisposable, IAsyncDisposable
    {
        public void Dispose()
        {
            throw new InvalidOperationException("DisposeAsync comes first");
        }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }

    public sealed class FailingSyncService : TestService, IDisposable
    {
        public void Dispose()
        {
            Disposals++;
            throw new InvalidOperationException("synthetic failure");
        }
    }

    public sealed class FailingAsyncService : TestService, IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Disposals++;
            await Task.Yield();
            throw new InvalidOperationException("synthetic failure");
        }
    }

    public sealed record PlayerEvent(IPlayer Player) : IScopedEvent
    {
        public List<EventListener> Listeners { get; } = [];
    }

    public interface IPlayerEventListener;

    public sealed class EventListener : IPlayerEventListener, IEventListener
    {
        [Subscribe]
        public void OnPlayerEvent(PlayerEvent @event) => @event.Listeners.Add(this);
    }

    public sealed class PlayerListener(IEventService events) : IEventListener, IDisposable
    {
        public int? ListenersWhenDisposed { get; private set; }

        [Subscribe]
        public void OnPluginUnloaded(PluginUnloadedEvent @event)
        {
        }

        public void Dispose()
        {
            ListenersWhenDisposed = events.Listeners.OfType<PlayerListener>().Count();
        }
    }

    public sealed class BlockingService : TestService, IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            Disposals++;
            Thread.Sleep(Timeout.Infinite);
            return ValueTask.CompletedTask;
        }
    }

    public sealed class HangingService : TestService, IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Disposals++;
            await Task.Delay(Timeout.Infinite);
        }
    }
}
