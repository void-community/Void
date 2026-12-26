using System.CommandLine;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Nito.AsyncEx;
using Nito.Disposables.Internals;
using Void.Minecraft.Commands.Brigadier;
using Void.Minecraft.Commands.Brigadier.Context;
using Void.Minecraft.Commands.Brigadier.Extensions;
using Void.Minecraft.Commands.Brigadier.Suggestion;
using Void.Proxy.Api;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Events.Proxy;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Extensions;
using Void.Proxy.Plugins.Containers;
using Void.Proxy.Plugins.Context;
using Void.Proxy.Plugins.Retention;

namespace Void.Proxy.Plugins;

public class PluginService(ILogger<PluginService> logger, IRunOptions runOptions, IEventService events, IDependencyService dependencies, IConsoleService consoleService, ICommandService commands, HttpClient httpClient, CopyOnWriteCollection<WeakPluginContainer> containers) : IPluginService, IEventListener
{
    public const string DefaultPluginsPath = "plugins";

    private const string ContainerArgument = "name";

    internal static readonly Option<string[]> PluginsOption = new("--plugin", "-p") { Description = "Provides a path to the file, directory or URL to load plugin." };

    // The proxy and all plugins share the JSON serializer, which keeps the types it has read and written in static caches. It has no public way
    // to clear them. But a hot reload clears them too, through the handler that the serializer's assembly names for it.
    private static readonly Action<Type[]?> ClearJsonCaches = typeof(JsonSerializer).Assembly
        .GetCustomAttribute<MetadataUpdateHandlerAttribute>()?.HandlerType
        .GetMethod("ClearCache", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?
        .CreateDelegate<Action<Type[]?>>()
        ?? throw new InvalidOperationException("The JSON serializer has no hot reload handler to drop the types of unloaded plugins with");

    // Plugins load concurrently while their dependencies resolve from other containers, so readers work on snapshots instead of locks.
    private readonly CopyOnWriteCollection<WeakPluginContainer> _containers = containers;
    private readonly TimeSpan _gcRate = TimeSpan.FromMilliseconds(500);

    private readonly AsyncLock _lock = new();
    private readonly TimeSpan _unloadTimeout = TimeSpan.FromSeconds(10);
    private readonly AsyncLock _collectionLock = new();
    private readonly AsyncLock _retentionLock = new();

    // A container that is unloading still lists its plugins, because their own unloading listeners need them. They leave the list when
    // the container is collected.
    public IEnumerable<IPlugin> All => _containers.Snapshot.SelectMany(container => container.AlivePlugins);

    // Some containers finish unloading when nobody waits for them, or after they first refused to unload. Such a container is no longer
    // listed once its plugins are collected.
    public IEnumerable<string> Names => _containers.Snapshot
        .Where(container => !container.IsUnloaded)
        .Select(container => container.Context.Name)
        .WhereNotNull();

    // The names of the containers that a name can load: the files in the plugins directory and the plugins embedded in the proxy
    private IEnumerable<string> LoadableContainers => GetDirectoryPluginNames().Concat(GetEmbeddedPluginNames()).Distinct();

    public async ValueTask LoadPluginsAsync(string path = DefaultPluginsPath, CancellationToken cancellationToken = default)
    {
        logger.LogDebug("Loading environment plugins");
        await LoadEnvironmentPluginsAsync(cancellationToken);

        logger.LogDebug("Loading embedded plugins");
        await LoadEmbeddedPluginsAsync(cancellationToken);

        logger.LogDebug("Loading directory plugins");
        await LoadDirectoryPluginsAsync(cancellationToken: cancellationToken);
    }

    public async ValueTask LoadEnvironmentPluginsAsync(CancellationToken cancellationToken = default)
    {
        var plugins = await GetArgumentsPlugins()
            .Concat(GetVariablesPlugins())
            .Select(async variable =>
            {
                if (Uri.TryCreate(variable, UriKind.Absolute, out var url))
                {
                    if (url.IsFile)
                    {
                        var name = Path.GetFileName(url.LocalPath);
                        logger.LogTrace("Found {Name} local plugin", name);

                        try
                        {
                            await using var stream = File.OpenRead(url.LocalPath);
                            return await LoadContainerAsync(name, stream, cancellationToken: cancellationToken);
                        }
                        catch (Exception exception)
                        {
                            logger.LogWarning("Local plugin {Name} couldn't be loaded: {Message}", name, exception.Message);
                            return null;
                        }
                    }

                    var remoteName = url.LocalPath;
                    logger.LogTrace("Found {Name} remote plugin", remoteName);

                    try
                    {
                        using var response = await httpClient.GetAsync(url, cancellationToken);

                        if (!response.IsSuccessStatusCode)
                        {
                            logger.LogWarning("Remote plugin {Uri} couldn't be loaded: {StatusCode}", url, response.StatusCode);
                            return null;
                        }

                        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                        return await LoadContainerAsync(remoteName, stream, cancellationToken: cancellationToken);
                    }
                    catch (Exception exception)
                    {
                        logger.LogWarning("Remote plugin {Uri} couldn't be loaded: {Message}", url, exception.Message);
                        return null;
                    }
                }

                if (!Path.IsPathRooted(variable))
                    variable = Path.Combine(runOptions.WorkingDirectory, variable);

                if (File.Exists(variable))
                {
                    var name = Path.GetFileName(variable);
                    logger.LogTrace("Found {Name} local plugin", name);

                    await using var stream = File.OpenRead(variable);
                    return await LoadContainerAsync(name, stream, cancellationToken: cancellationToken);
                }
                else if (Directory.Exists(variable))
                {
                    return await LoadDirectoryPluginTypesAsync(new DirectoryInfo(variable), cancellationToken);
                }
                else
                {
                    return null;
                }
            })
            .WhenAll();

        await LoadPluginsAsync(plugins.WhereNotNull().SelectMany(x => x), cancellationToken);

        string[] GetArgumentsPlugins() => consoleService.GetOptionValue(PluginsOption) ?? [];

        static IEnumerable<string> GetVariablesPlugins()
        {
            var args = Environment.GetEnvironmentVariable("VOID_PLUGINS");

            if (string.IsNullOrWhiteSpace(args))
                return [];

            return args.SplitInput();
        }
    }

    public async ValueTask LoadEmbeddedPluginsAsync(CancellationToken cancellationToken = default)
    {
        var assembly = Assembly.GetExecutingAssembly();

        var plugins = new List<Type>();

        foreach (var name in GetEmbeddedPluginNames())
        {
            logger.LogTrace("Found {Name} embedded plugin", name);

            if (assembly.GetManifestResourceStream(name) is not { } stream)
            {
                logger.LogWarning("Embedded plugin {Name} couldn't be loaded", name);
                continue;
            }

            await using (stream)
                plugins.AddRange(await LoadContainerAsync(name, stream, ignoreEmpty: true, cancellationToken));
        }

        await LoadPluginsAsync(plugins, cancellationToken);
    }

    public async ValueTask LoadDirectoryPluginsAsync(string path = DefaultPluginsPath, CancellationToken cancellationToken = default)
    {
        path = GetDirectoryPath(path);

        var pluginsDirectoryInfo = new DirectoryInfo(path);

        if (!pluginsDirectoryInfo.Exists)
        {
            try
            {
                pluginsDirectoryInfo.Create();
            }
            catch (UnauthorizedAccessException exception)
            {
                logger.LogWarning("Cannot create {Path} plugins path: {Message}", path, exception.Message);
            }

            return;
        }

        var plugins = await LoadDirectoryPluginTypesAsync(pluginsDirectoryInfo, cancellationToken);
        await LoadPluginsAsync(plugins, cancellationToken);
    }

    public async ValueTask LoadPluginAsync(string name, CancellationToken cancellationToken = default)
    {
        // The container is already loaded. TryLoadContainerAsync would refuse it anyway, so don't read its assembly.
        if (Names.Contains(name))
            throw new InvalidOperationException($"Plugin {name} is already loaded");

        IReadOnlyList<Type>? plugins;
        var path = Path.Combine(GetDirectoryPath(DefaultPluginsPath), name);

        // A plugin file replaces the embedded plugin of the same name.
        if (File.Exists(path))
        {
            logger.LogTrace("Found {Name} plugin", name);

            await using var stream = File.OpenRead(path);
            plugins = await TryLoadContainerAsync(name, stream, ignoreEmpty: false, cancellationToken);
        }
        else if (GetEmbeddedPluginNames().Contains(name) && Assembly.GetExecutingAssembly().GetManifestResourceStream(name) is { } stream)
        {
            logger.LogTrace("Found {Name} embedded plugin", name);

            await using (stream)
                plugins = await TryLoadContainerAsync(name, stream, ignoreEmpty: false, cancellationToken);
        }
        else
        {
            throw new InvalidOperationException($"Plugin {name} not found");
        }

        if (plugins is null)
            throw new InvalidOperationException($"Plugin {name} is already loaded");

        try
        {
            await LoadPluginsAsync(plugins, cancellationToken);
        }
        catch
        {
            await UnloadFailedContainerAsync(name);
            throw;
        }
    }

    // Unloads a container whose plugins didn't all load. A half-loaded container isn't kept, and its name must stay free to load again.
    // Nothing waits for it to be collected here: the exception of the failed load, and the load itself, still hold the plugin's code.
    private async ValueTask UnloadFailedContainerAsync(string name)
    {
        try
        {
            var (context, count) = await UnloadPluginsAsync(name, awaitCollection: false, CancellationToken.None);
            context.Free();
            ClearJsonCaches(null);

            logger.LogDebug("Unloaded {ContextName} {Count} plugin(s), as it failed to load", name, count);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Plugin {ContainerName} failed to load, and couldn't be unloaded", name);
        }
    }

    private async ValueTask LoadPluginsAsync(IEnumerable<Type> plugins, CancellationToken cancellationToken = default)
    {
        Type[] orderedPlugins = [.. plugins.OrderByDescending(plugin => plugin.IsAssignableTo(typeof(IApiPlugin)))];

        try
        {
            foreach (var plugin in orderedPlugins)
                await LoadPluginInstanceAsync(plugin, cancellationToken);
        }
        finally
        {
            // A container can unload only after each of its plugins has loaded or failed. So a failed load must not block the unload.
            foreach (var plugin in orderedPlugins)
                FindContainer(plugin)?.MarkLoaded();
        }
    }

    private async ValueTask LoadPluginAsync(Type pluginType, CancellationToken cancellationToken = default)
    {
        try
        {
            await LoadPluginInstanceAsync(pluginType, cancellationToken);
        }
        finally
        {
            FindContainer(pluginType)?.MarkLoaded();
        }
    }

    private async ValueTask LoadPluginInstanceAsync(Type pluginType, CancellationToken cancellationToken)
    {
        var container = FindContainer(pluginType) ?? throw new Exception($"No container found for {pluginType.Name} plugin");

        var plugin = await dependencies.CreateInstanceAsync<IPlugin>(pluginType, container.CancellationTokenSource.Token);

        logger.LogTrace("Loading {Name} plugin", plugin.Name);

        using (var _ = await _lock.LockAsync(cancellationToken))
        {
            // Add to container before events so listeners of the plugin loading event can resolve configs with that plugin assembly
            container.Add(plugin);

            await events.ThrowAsync(new PluginLoadingEvent(plugin), cancellationToken);
            await events.ThrowAsync(new PluginLoadedEvent(plugin), cancellationToken);
        }

        logger.LogDebug("Loaded {Name} plugin from {AssemblyName} ", plugin.Name, pluginType.Assembly.GetName().Name);
    }

    public async ValueTask UnloadPluginsAsync(CancellationToken cancellationToken = default)
    {
        logger.LogInformation("Unloading all plugins");

        // Skip containers that already refused to unload. The refusal was reported then, and nothing has changed since.
        await _containers.Snapshot
            .Where(reference => !reference.IsUnloading)
            .Select(reference => reference.Context.Name)
            .WhereNotNull()
            .Select(async name =>
            {
                // A container that refuses to unload is reported. It doesn't stop the others from unloading.
                try
                {
                    await UnloadPluginAsync(name, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogError(exception, "Plugin {ContainerName} couldn't be unloaded", name);
                }
            })
            .WhenAll();
    }

    public async ValueTask UnloadPluginAsync(string name, CancellationToken cancellationToken = default)
    {
        var (context, count) = await UnloadPluginsAsync(name, awaitCollection: true, cancellationToken);

        try
        {
            // The context can live longer than the plugin's types, while other objects of the plugin or anything else still reference it.
            // The runtime can also leave a plugin's code loaded although nothing references it, for example while a thread lists the loaded
            // assemblies. It frees that code only when it frees other collectible code. So the wait makes it free some.
            if (!await WaitForCollectionAsync(() => context.Target is null || FreeCollectibleCode(), _unloadTimeout, cancellationToken))
                throw new Exception($"Plugins context {name} refuses to unload. {await DescribeRetentionAsync(name, context, cancellationToken)}");
        }
        finally
        {
            context.Free();
        }

        logger.LogInformation("Unloaded {ContextName} {Count} plugin(s)", name, count);
    }

    // A separate method, so that it has its own state machine. The container it unloads keeps the load context alive. The caller waits
    // for that context to be collected, so the caller must not hold the container.
    private async ValueTask<(GCHandle Context, int Count)> UnloadPluginsAsync(string name, bool awaitCollection, CancellationToken cancellationToken)
    {
        var container = _containers.Snapshot.FirstOrDefault(reference => reference.Context.Name == name) ??
                        throw new Exception($"Plugin {name} not found");

        if (!container.IsAlive)
            throw new Exception("Plugin context already unloaded");

        // Several unloads of one container can run at once. Only the one that claims the container unloads it.
        if (!container.TryBeginUnload())
            throw new InvalidOperationException($"Plugin {name} is loading or already unloading");

        var count = container.Plugins.Count();

        logger.LogTrace("Unloading {ContextName} {Count} plugin(s)", name, count);

        // The plugin's types live as long as anything references the plugin. Watching only the plugin instances would miss that.
        var pluginType = TrackPluginType(container);

        try
        {
            await ThrowUnloadEventsAsync(container);

            // The plugin's own listeners are gone by now. Other containers unloading at the same time force collections, so the plugin may
            // already be collected, with nothing left to unregister.
            events.UnregisterListeners(container.AlivePlugins);

            container.Context.Unload();

            if (awaitCollection && !await WaitForCollectionAsync(() => IsCollected(pluginType), _unloadTimeout, cancellationToken))
                throw new Exception($"Plugins context {name} refuses to unload. {await DescribeRetentionAsync(name, pluginType, cancellationToken)}");
        }
        finally
        {
            if (pluginType.IsAllocated)
                pluginType.Free();
        }

        // The container's plugins are collected. Its own references to them may show that a moment later, so remove it by identity too.
        // It leaves the list before the unload is announced, so anyone who hears of the unload finds it gone.
        _containers.RemoveAll(reference => reference == container || !reference.IsAlive);

        return (TrackContext(container), count);
    }

    private async ValueTask<bool> WaitForCollectionAsync(Func<bool> isCollected, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var collectionTime = Stopwatch.GetTimestamp();

        do
        {
            // Containers that unload together collect one at a time. To make the runtime free unfreed code, each defines collectible code of its
            // own. Doing that at the same time would stop the code of another container from being freed.
            using (await _collectionLock.LockAsync(cancellationToken))
            {
                // Before each collection, as the plugin's code can still be running and use JSON again
                ClearJsonCaches(null);

                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();

                if (isCollected())
                    return true;
            }

            await Task.Delay(_gcRate, cancellationToken);
        } while (Stopwatch.GetElapsedTime(collectionTime) < timeout);

        using (await _collectionLock.LockAsync(cancellationToken))
            return isCollected();
    }

    // A separate method, so that it has its own state machine. Otherwise the caller, which waits for the plugin to be collected, would
    // hold the plugins the events were raised for.
    // An unload that has started can't be undone: the listeners already notified have let the plugin go. So nothing cancels it, and it
    // continues when a listener fails.
    private async ValueTask ThrowUnloadEventsAsync(WeakPluginContainer container)
    {
        using var _ = await _lock.LockAsync();

        // Once their listeners are gone, the plugins can be collected at any time. So this holds them until the last event.
        IPlugin[] plugins = [.. container.Plugins];

        foreach (var plugin in plugins)
        {
            logger.LogTrace("Unloading {PluginName} plugin", plugin.Name);
            await ThrowUnloadEventAsync(new PluginUnloadingEvent(plugin), plugin.Name);
        }

        // Before the services of the plugin are disposed, because listeners that still run use them
        try
        {
            await container.CancellationTokenSource.CancelAsync();
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "A cancellation callback of {ContextName} failed, and the plugin unloads regardless", container.Context.Name);
        }

        // Only now, because the first of these events removes the listeners of every plugin of the container
        foreach (var plugin in plugins)
            await ThrowUnloadEventAsync(new PluginUnloadedEvent(plugin), plugin.Name);
    }

    private async ValueTask ThrowUnloadEventAsync<TEvent>(TEvent @event, string pluginName) where TEvent : IEvent
    {
        try
        {
            await events.ThrowAsync(@event);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "A listener of {EventName} failed, and {PluginName} plugin unloads regardless", typeof(TEvent).Name, pluginName);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static GCHandle TrackPluginType(WeakPluginContainer container)
    {
        return container.Plugins.FirstOrDefault() is { } plugin ? GCHandle.Alloc(plugin.GetType(), GCHandleType.Weak) : default;
    }

    // Defines a collectible assembly that nothing references. The runtime frees it during the next collections, together with other
    // unfreed collectible code. Always returns false, so it can't be confused with the result of a collection.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool FreeCollectibleCode()
    {
        AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(nameof(FreeCollectibleCode)), AssemblyBuilderAccess.RunAndCollect).DefineDynamicModule(nameof(FreeCollectibleCode)).DefineType(nameof(FreeCollectibleCode)).CreateType();
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static GCHandle TrackContext(WeakPluginContainer container)
    {
        return GCHandle.Alloc(container.Context, GCHandleType.Weak);
    }

    // A container whose plugins all failed to load has no plugin type to wait for.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsCollected(GCHandle pluginType)
    {
        return !pluginType.IsAllocated || pluginType.Target is null;
    }

    private async ValueTask<string> DescribeRetentionAsync(string name, GCHandle plugin, CancellationToken cancellationToken)
    {
        try
        {
            // Each description dumps the whole process and reads the dump in another process. So when several containers refuse to unload at
            // once, as when the proxy stops, they are described one at a time.
            using var _ = await _retentionLock.LockAsync(cancellationToken);

            var (chains, frames) = await PluginRetentionInspector.DescribeAsync(plugin, cancellationToken);

            if (frames.Length > 0)
                logger.LogTrace("Plugins context {ContextName} is kept alive through these frames:\n\n{Frames}", name, frames);

            return $"It is kept alive by:\n\n{chains}";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogDebug(exception, "Couldn't tell what keeps the plugin alive");
            return $"What keeps it alive couldn't be told: {exception.Message}";
        }
    }

    private async ValueTask<IEnumerable<Type>> LoadContainerAsync(string name, Stream stream, bool ignoreEmpty = false, CancellationToken cancellationToken = default)
    {
        try
        {
            if (await TryLoadContainerAsync(name, stream, ignoreEmpty, cancellationToken) is { } plugins)
                return plugins;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Plugin {Name} couldn't be loaded", name);
            return [];
        }

        logger.LogWarning("Plugin {Name} is already loaded", name);
        return [];
    }

    /// <summary>
    /// Loads a container under a name that no other container has. When several loads of one name run at once, only one of them gets the name.
    /// </summary>
    /// <returns>The plugins found, if any, or <see langword="null" /> when another container has the name.</returns>
    private async ValueTask<IReadOnlyList<Type>?> TryLoadContainerAsync(string name, Stream stream, bool ignoreEmpty, CancellationToken cancellationToken)
    {
        logger.LogTrace("Loading {Name} plugins", name);

        var context = await dependencies.CreateInstanceAsync<PluginAssemblyLoadContext>(cancellationToken, name, stream);
        var plugins = GetPlugins(context.PluginAssembly ?? throw new InvalidOperationException($"Plugin context {name} unloaded as it loaded"));

        if (plugins.Count is 0)
        {
            logger.Log(ignoreEmpty ? LogLevel.Trace : LogLevel.Warning, "Plugin {ContextName} has no IPlugin implementations", context.Name);
            return plugins;
        }

        // A container that finished unloading with nobody watching is removed from the list here, so its name is free again.
        _containers.RemoveAll(static reference => reference.IsUnloaded);

        if (_containers.TryAdd(new WeakPluginContainer(context), static (existing, added) => existing.Context.Name == added.Context.Name))
            return plugins;

        context.Unload();
        return null;
    }

    private IReadOnlyList<Type> GetPlugins(Assembly assembly)
    {
        var assemblyName = assembly.GetName().Name;

        logger.LogTrace("Looking for IPlugin interfaces in {Name}", assemblyName);

        try
        {
            var plugins = assembly
                .GetTypes()
                .Where(typeof(IPlugin).IsAssignableFrom)
                .Where(type => !type.IsAbstract);

            return [..plugins];
        }
        catch (ReflectionTypeLoadException exception)
        {
            logger.LogError(exception, "Assembly {Name} cannot be loaded:", assemblyName);
        }

        return [];
    }

    public async ValueTask<IEnumerable<Type>> LoadDirectoryPluginTypesAsync(DirectoryInfo directoryInfo, CancellationToken cancellationToken = default)
    {
        return await directoryInfo
            .GetFiles("*.dll")
            .Select(fileInfo => fileInfo.FullName)
            .Select(async fileName =>
            {
                logger.LogTrace("Found {Name} plugin", Path.GetFileName(fileName));

                await using var stream = File.OpenRead(fileName);
                return await LoadContainerAsync(Path.GetFileName(fileName), stream, cancellationToken: cancellationToken);
            })
            .WhenAll()
            .ContinueWith(task => task.Result.SelectMany(plugins => plugins), cancellationToken);
    }

    [Subscribe]
    public void OnProxyStarting(ProxyStartingEvent @event)
    {
        commands.Register(builder => builder
            .Literal("plugins")
            .Executes(ListContainersAsync)
            .Then(builder => builder
                .Literal("load")
                .Then(builder => builder
                    .Argument(ContainerArgument, Arguments.String())
                    .Suggests(SuggestUnloadedContainers)
                    .Executes(LoadContainerAsync)))
            .Then(builder => builder
                .Literal("unload")
                .Then(builder => builder
                    .Argument(ContainerArgument, Arguments.String())
                    .Suggests(SuggestLoadedContainers)
                    .Executes(UnloadContainerAsync)))
            .Then(builder => builder
                .Literal("reload")
                .Then(builder => builder
                    .Argument(ContainerArgument, Arguments.String())
                    .Suggests(SuggestLoadedContainers)
                    .Executes(ReloadContainerAsync))));
    }

    private async ValueTask<int> ListContainersAsync(CommandContext context, CancellationToken cancellationToken)
    {
        await context.Source.SendMessageAsync("Loaded plugins:", cancellationToken);

        foreach (var name in Names)
            await context.Source.SendMessageAsync($"- {name}", cancellationToken);

        return 0;
    }

    private async ValueTask<int> LoadContainerAsync(CommandContext context, CancellationToken cancellationToken)
    {
        if (await FindContainerAsync(context, LoadableContainers, cancellationToken) is not { } name)
            return 1;

        if (Names.Contains(name))
        {
            await context.Source.SendMessageAsync($"Plugin {name} is already loaded", cancellationToken);
            return 1;
        }

        logger.LogInformation("Loading {ContainerName} plugin requested by {Source}", name, context.Source);
        return await TryLoadContainerAsync(context, name, "Loaded", cancellationToken);
    }

    private async ValueTask<int> UnloadContainerAsync(CommandContext context, CancellationToken cancellationToken)
    {
        if (await FindContainerAsync(context, Names, cancellationToken) is not { } name)
            return 1;

        logger.LogInformation("Unloading {ContainerName} plugin requested by {Source}", name, context.Source);

        if (!await TryUnloadContainerAsync(context, name, cancellationToken))
            return 1;

        await context.Source.SendMessageAsync($"Unloaded {name}", cancellationToken);
        return 0;
    }

    private async ValueTask<int> ReloadContainerAsync(CommandContext context, CancellationToken cancellationToken)
    {
        if (await FindContainerAsync(context, Names, cancellationToken) is not { } name)
            return 1;

        // A container that didn't come from the plugins directory or the embedded plugins can't be loaded again by name. One example is a
        // file named in the arguments. A reload would only unload it, so refuse.
        if (!LoadableContainers.Contains(name))
        {
            await context.Source.SendMessageAsync($"Plugin {name} can't be reloaded, as it is neither in the plugins directory nor embedded", cancellationToken);
            return 1;
        }

        logger.LogInformation("Reloading {ContainerName} plugin requested by {Source}", name, context.Source);

        if (!await TryUnloadContainerAsync(context, name, cancellationToken))
            return 1;

        return await TryLoadContainerAsync(context, name, "Reloaded", cancellationToken);
    }

    private async ValueTask<bool> TryUnloadContainerAsync(CommandContext context, string name, CancellationToken cancellationToken)
    {
        try
        {
            await UnloadPluginAsync(name, cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Plugin {ContainerName} couldn't be unloaded", name);
            await context.Source.SendMessageAsync($"Plugin {name} couldn't be unloaded: {exception.Message}", cancellationToken);
            return false;
        }
    }

    private async ValueTask<int> TryLoadContainerAsync(CommandContext context, string name, string verb, CancellationToken cancellationToken)
    {
        try
        {
            await LoadPluginAsync(name, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Plugin {ContainerName} couldn't be loaded", name);
            await context.Source.SendMessageAsync($"Plugin {name} couldn't be loaded: {exception.Message}", cancellationToken);
            return 1;
        }

        // A container with no plugins, such as a library, isn't kept.
        if (!Names.Contains(name))
        {
            await context.Source.SendMessageAsync($"Plugin {name} has no plugins to load", cancellationToken);
            return 1;
        }

        await context.Source.SendMessageAsync($"{verb} {name}", cancellationToken);
        return 0;
    }

    /// <summary>
    /// Finds the container that a name refers to. First the container with exactly that name, ignoring case. Otherwise the only container
    /// whose name contains it, such as <c>essentials</c> for <c>Void.Proxy.Plugins.Essentials.dll</c>. When none or several match, it tells
    /// the command source why.
    /// </summary>
    private async ValueTask<string?> FindContainerAsync(CommandContext context, IEnumerable<string> containers, CancellationToken cancellationToken)
    {
        var name = context.GetArgument<string>(ContainerArgument);
        var candidates = containers.ToArray();

        if (candidates.FirstOrDefault(candidate => candidate.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } exactMatch)
            return exactMatch;

        var matches = candidates.Where(candidate => candidate.Contains(name, StringComparison.OrdinalIgnoreCase)).ToArray();

        switch (matches.Length)
        {
            case 1:
                return matches[0];
            case 0:
                await context.Source.SendMessageAsync($"No plugin matches {name}", cancellationToken);
                return null;
            default:
                await context.Source.SendMessageAsync($"{name} matches several plugins: {string.Join(", ", matches)}", cancellationToken);
                return null;
        }
    }

    private Suggestions SuggestUnloadedContainers(CommandContext context, SuggestionsBuilder builder)
    {
        return SuggestContainers(builder, LoadableContainers.Except(Names));
    }

    private Suggestions SuggestLoadedContainers(CommandContext context, SuggestionsBuilder builder)
    {
        return SuggestContainers(builder, Names);
    }

    // Suggests the containers whose names contain the typed text, the same way FindContainerAsync matches them.
    private static Suggestions SuggestContainers(SuggestionsBuilder builder, IEnumerable<string> containers)
    {
        return containers
            .Where(name => name.Contains(builder.Remaining, StringComparison.OrdinalIgnoreCase))
            .Aggregate(builder, (suggestionsBuilder, name) => suggestionsBuilder.Suggest(name))
            .Build();
    }

    private WeakPluginContainer? FindContainer(Type pluginType)
    {
        return _containers.Snapshot.FirstOrDefault(reference => reference.Context.PluginAssembly == pluginType.Assembly);
    }

    private static IEnumerable<string> GetEmbeddedPluginNames()
    {
        return Assembly.GetExecutingAssembly().GetManifestResourceNames().Where(name => name.Contains(nameof(Plugins)));
    }

    private IEnumerable<string> GetDirectoryPluginNames()
    {
        var directoryInfo = new DirectoryInfo(GetDirectoryPath(DefaultPluginsPath));
        return directoryInfo.Exists ? directoryInfo.GetFiles("*.dll").Select(fileInfo => fileInfo.Name) : [];
    }

    private string GetDirectoryPath(string path)
    {
        return Path.IsPathRooted(path) ? path : Path.Combine(runOptions.WorkingDirectory, path);
    }
}
