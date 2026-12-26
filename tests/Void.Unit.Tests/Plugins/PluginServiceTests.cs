using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins;
using Void.Proxy.Plugins.Containers;
using Void.Proxy.Plugins.Dependencies;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Plugins;

public class PluginServiceTests
{
    private static readonly ConcurrentQueue<string> UnloadingPlugins = new();
    private static readonly ConcurrentQueue<string> UnloadedPlugins = new();

    [Fact]
    public async Task EveryPluginOfAFileIsToldThatItUnloads()
    {
        const string fileName = "ThreePlugins.dll";
        var workingDirectory = Directory.CreateTempSubdirectory();

        try
        {
            WritePlugins(Path.Combine(workingDirectory.CreateSubdirectory(PluginService.DefaultPluginsPath).FullName, fileName), "First", "Second", "Third");

            var plugins = CreatePluginService(workingDirectory.FullName);
            await plugins.LoadPluginAsync(fileName, TestContext.Current.CancellationToken);
            await plugins.UnloadPluginAsync(fileName, TestContext.Current.CancellationToken);

            Assert.Equal(["First", "Second", "Third"], UnloadingPlugins);
            Assert.Equal(["First", "Second", "Third"], UnloadedPlugins);
        }
        finally
        {
            workingDirectory.Delete(recursive: true);
        }
    }

    private static PluginService CreatePluginService(string workingDirectory)
    {
        var root = new Container();
        var events = new EventService(NullLogger<EventService>.Instance, root);
        var dependencies = new DependencyService(NullLogger<DependencyService>.Instance, root);
        var containers = new CopyOnWriteCollection<WeakPluginContainer>();

        root.RegisterInstance<IEventService>(events);
        root.RegisterInstance<IDependencyService>(dependencies);
        root.Register(typeof(ILogger<>), typeof(NullLogger<>));
        root.RegisterInstance(new ManagedResolver(NullLogger<ManagedResolver>.Instance, StandIn.Create<INuGetDependencyResolver>((_, _) => null), StandIn.Create<IEmbeddedDependencyResolver>((_, _) => null), StandIn.Create<IFileDependencyResolver>((_, _) => null), containers));
        events.RegisterListeners(dependencies, new CollectingListener());

        var runOptions = StandIn.Create<IRunOptions>((method, _) => method.Name is "get_WorkingDirectory" ? workingDirectory : null);
        return new PluginService(NullLogger<PluginService>.Instance, runOptions, events, dependencies, StandIn.Create<IConsoleService>((_, _) => null), StandIn.Create<ICommandService>((_, _) => null), new HttpClient(), containers);
    }

    private static void WritePlugins(string path, params string[] names)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName("ThreePlugins"), typeof(object).Assembly);
        var module = assembly.DefineDynamicModule("ThreePlugins");

        foreach (var name in names)
            module.DefineType(name, TypeAttributes.Public, typeof(TestPlugin)).CreateType();

        assembly.Save(path);
    }

    // Collects garbage on each event, as the proxy does for another plugin that unloads at the same time
    private class CollectingListener : IEventListener
    {
        [Subscribe]
        public void OnPluginUnloaded(PluginUnloadedEvent @event)
        {
            UnloadedPlugins.Enqueue(@event.Plugin.Name);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
    }

    // The plugins in the file derive from this one
    public abstract class TestPlugin : IPlugin
    {
        public string Name => GetType().Name;

        [Subscribe]
        public void OnPluginUnloading(PluginUnloadingEvent @event)
        {
            if (@event.Plugin == this)
                UnloadingPlugins.Enqueue(Name);
        }
    }
}
