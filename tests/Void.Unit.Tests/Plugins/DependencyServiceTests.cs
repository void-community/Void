using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Events.Services;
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
    [Fact]
    public void PlayersJoiningAndLeavingAtOnceLeaveAPluginThatUnloads()
    {
        // Players join and leave on threads of their own, while the proxy may be shutting down and unloading plugins.
        var root = new Container();
        root.RegisterInstance(StandIn.Create<IEventService>((method, _) => method.Name is "get_Listeners" ? Array.Empty<IEventListener>() : null));

        var dependencies = new DependencyService(NullLogger<DependencyService>.Instance, root);
        var plugin = dependencies.CreateInstance<TestPlugin>();
        var playerNumber = 0;

        Parallel.For(0, 4000, new ParallelOptions { MaxDegreeOfParallelism = 16 }, index =>
        {
            var context = PlayerContext(Interlocked.Increment(ref playerNumber));
            dependencies.ActivatePlayerScope(context);

            if (index % 2 is 0)
                dependencies.DisposePlayerScope(context);
        });

        dependencies.OnPluginUnloaded(new PluginUnloadedEvent(plugin));
    }

    [Fact]
    public async Task ScopedListenersGetNoEventsOfOtherPlayersWhileTheirPluginUnloads()
    {
        var context = PlayerContext(1);
        var otherPlayer = PlayerContext(2).Player;

        var plugin = new LoadedPlugin();
        plugin.Dependencies.ActivatePlayerScope(context);
        plugin.UnregisteringListeners = () => plugin.Events.ThrowAsync(new PlayerEvent(otherPlayer)).AsTask().GetAwaiter().GetResult();

        var listener = Assert.Single(plugin.Events.Listeners.OfType<ScopedListener>());
        await plugin.Events.ThrowAsync(new PlayerEvent(context.Player), TestContext.Current.CancellationToken);
        plugin.Unload();

        Assert.Equal([context.Player], listener.Players);
        Assert.Empty(plugin.Events.Listeners);
    }

    [Fact]
    public void ListenersOfPlayersWhoJoinWhileAPluginUnloadsAreRemoved()
    {
        var playerNumber = 0;

        var plugin = new LoadedPlugin();
        plugin.UnregisteringListeners = () => plugin.Dependencies.ActivatePlayerScope(PlayerContext(++playerNumber));
        plugin.Unload();

        Assert.NotEqual(0, playerNumber);
        Assert.Empty(plugin.Events.Listeners);
    }

    private static IPlayerContext PlayerContext(int stableHashCode)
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

    // A plugin with a listener for each player, in the real services
    private sealed class LoadedPlugin
    {
        private readonly TestPlugin _plugin;

        public LoadedPlugin()
        {
            var root = new Container();
            Events = new EventService(NullLogger<EventService>.Instance, root);
            Dependencies = new DependencyService(NullLogger<DependencyService>.Instance, root);

            root.RegisterInstance<IDependencyService>(Dependencies);
            root.RegisterInstance(StandIn.Create<IEventService>((method, arguments) =>
            {
                if (method.Name is nameof(IEventService.UnregisterListeners))
                    UnregisteringListeners?.Invoke();

                return method.Invoke(Events, arguments);
            }));

            _plugin = Dependencies.CreateInstance<TestPlugin>();
            Dependencies.Register(services => services.AddScoped<ScopedListener>(), activate: false);
        }

        public EventService Events { get; }
        public DependencyService Dependencies { get; }

        // Runs just before the proxy removes listeners
        public Action? UnregisteringListeners { get; set; }

        public void Unload()
        {
            Dependencies.OnPluginUnloaded(new PluginUnloadedEvent(_plugin));
        }
    }

    public sealed record PlayerEvent(IPlayer Player) : IScopedEvent;

    public sealed class ScopedListener : IEventListener
    {
        public List<IPlayer> Players { get; } = [];

        [Subscribe]
        public void OnPlayerEvent(PlayerEvent @event)
        {
            Players.Add(@event.Player);
        }
    }

    // The players' scopes are opened in the container of each plugin, such as this one.
    public sealed class TestPlugin : IPlugin
    {
        public string Name => nameof(TestPlugin);
    }
}
