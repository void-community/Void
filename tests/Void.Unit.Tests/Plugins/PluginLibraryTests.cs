using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Dependencies;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Plugins;

/// <summary>A plugin and a library that it brings, each in an assembly of its own.</summary>
public class PluginLibraryTests : IAsyncLifetime
{
    private readonly Container _root = new();
    private readonly DependencyService _dependencies;
    private readonly EventService _events;
    private readonly Type _plugin = PluginAssemblies.LoadPlugin("Plugin", typeof(TestPlugin));
    private readonly Type _otherPlugin = PluginAssemblies.LoadPlugin("OtherPlugin", typeof(TestPlugin));
    private readonly Type _listener;

    public PluginLibraryTests()
    {
        _listener = PluginAssemblies.LoadLibrary(_plugin, "Library", typeof(LibraryListener));
        _dependencies = new DependencyService(NullLogger<DependencyService>.Instance, _root);
        _events = new EventService(NullLogger<EventService>.Instance, _root);

        _root.RegisterInstance<IEventService>(_events);
        _root.RegisterInstance<IDependencyService>(_dependencies);
        _root.Register(typeof(ILogger<>), typeof(NullLogger<>), Reuse.Singleton);
        _root.RegisterInstance(StandIn.Create<IPlayerService>((method, _) => method.Name is "get_All" ? Array.Empty<IPlayer>() : null));
    }

    public async ValueTask InitializeAsync()
    {
        await _dependencies.CreateInstanceAsync<IPlugin>(_plugin, TestContext.Current.CancellationToken);
        await _dependencies.CreateInstanceAsync<IPlugin>(_otherPlugin, TestContext.Current.CancellationToken);

        // An assembly of the proxy that registers services too
        _dependencies.Register(services => services.AddSingleton(new Service("proxy's assembly")));
    }

    public ValueTask DisposeAsync()
    {
        _root.Dispose();
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServicesAreRemovedWithThePlugin(bool registeredByLibrary)
    {
        RegisterListener(registeredByLibrary);
        Assert.True(_dependencies.TryGetServiceReuse(_listener, out var reuse));
        Assert.Equal(ServiceLifetime.Scoped, reuse);

        _dependencies.ActivatePlayerScope(DependencyServiceTests.PlayerContext(1));
        Assert.Contains(_events.Listeners, listener => listener.GetType() == _listener);

        await UnloadPluginAsync();
        Assert.False(_dependencies.TryGetServiceReuse(_listener, out _));
        Assert.DoesNotContain(_events.Listeners, listener => listener.GetType() == _listener);
    }

    [Fact]
    public async Task GenericServicesOfTheLibraryAreRemovedWithThePlugin()
    {
        // The proxy registers ILogger<> for everybody. The logger of a library's type would keep the library loaded if the proxy kept it.
        var loggerType = typeof(ILogger<>).MakeGenericType(_listener);
        var logger = _dependencies.GetService(loggerType);
        Assert.NotNull(logger);

        await UnloadPluginAsync();
        Assert.NotSame(logger, _dependencies.GetService(loggerType));
    }

    [Fact]
    public void LibraryGetsTheServicesOfItsPluginFirst()
    {
        _root.RegisterInstance(new Service("proxy"));
        PluginAssemblies.Register(_dependencies, _otherPlugin, services => services.AddSingleton(new Service("other plugin")));
        PluginAssemblies.Register(_dependencies, _listener, services => services.AddSingleton(new Service("library")));

        Assert.All([_dependencies.GetEntryPoint(_listener.Assembly), _dependencies.GetEntryPoint(DependencyServiceTests.PlayerContext(1).Player, _listener.Assembly)], services =>
        {
            Assert.Equal("library", services.GetRequiredService<Service>().Owner);
            Assert.IsType(_plugin, services.GetRequiredService<IPlugin>());
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScopedListenerHearsOnlyItsPlayer(bool registeredByLibrary)
    {
        RegisterListener(registeredByLibrary);

        var first = DependencyServiceTests.PlayerContext(1);
        var second = DependencyServiceTests.PlayerContext(2);
        _dependencies.ActivatePlayerScope(first);
        _dependencies.ActivatePlayerScope(second);

        var @event = new LibraryEvent(first.Player);
        await _events.ThrowAsync(@event, TestContext.Current.CancellationToken);

        Assert.Single(@event.Listeners);
    }

    private async Task UnloadPluginAsync()
    {
        var plugin = _dependencies.GetEntryPoint(_plugin.Assembly).GetRequiredService<IPlugin>();
        Assert.IsType(_plugin, plugin);

        await _dependencies.OnPluginUnloaded(new PluginUnloadedEvent(plugin), TestContext.Current.CancellationToken);
    }

    private void RegisterListener(bool registeredByLibrary)
    {
        PluginAssemblies.Register(_dependencies, registeredByLibrary ? _listener : _plugin, services => services.AddScoped(_listener));
    }

    public abstract class TestPlugin : IPlugin
    {
        public string Name => GetType().Name;
    }

    public record Service(string Owner);

    public class LibraryListener : IEventListener
    {
        [Subscribe]
        public void OnLibraryEvent(LibraryEvent @event) => @event.Listeners.Add(this);
    }

    public record LibraryEvent(IPlayer Player) : IScopedEvent
    {
        public List<LibraryListener> Listeners { get; } = [];
    }
}
