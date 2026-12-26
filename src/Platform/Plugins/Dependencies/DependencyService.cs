using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using DryIoc;
using DryIoc.ImTools;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Plugins.Dependencies.Extensions;
using KeyValuePair = System.Collections.Generic.KeyValuePair;

namespace Void.Proxy.Plugins.Dependencies;

public class DependencyService(ILogger<DependencyService> logger, IContainer rootContainer) : IDependencyService
{
    // DryIoc has one static empty request. After a collection is resolved from it, it holds a stack of dependency requests, and every
    // later resolution shares that stack. The stack keeps the container of each request alive, even the container of an unloaded plugin.
    // DryIoc has no way to clear it.
    private static readonly FieldInfo EmptyRequestStackField = typeof(Request).GetField("DepRequestStack", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("DryIoc has no dependency request stack to drop the containers of unloaded plugins from");

    // DryIoc reuses the request of a finished resolution for the next one. The request still holds the constructor it selected, even of
    // an unloaded plugin.
    private static readonly FieldInfo PooledRequestField = typeof(Request).GetField("_pooledRequest", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("DryIoc has no pooled request to drop the constructors of unloaded plugins from");

    // DryIoc gives each disposed scope its static empty maps, and every scope opened later starts from them. A resolution that was
    // running when its scope was disposed still stores its service in those maps. That service can belong to an unloaded plugin or to a
    // player that left.
    private static readonly FieldInfo EmptyScopeMapsField = typeof(Scope).GetField("_emptyMaps", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("DryIoc has no empty scope maps to drop the services of disposed scopes from");

    private static readonly MethodInfo CreateEmptyScopeMapsMethod = typeof(Scope).GetMethod("CreateEmptyMaps", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("DryIoc has no empty scope maps to start the scopes it opens after from");

    // Services that never finish disposing, such as those closing a dead connection, must not keep the proxy from stopping. So the services of a
    // container share this limit. Those that are left when it is over are still disposed, but nothing waits for them.
    private static readonly TimeSpan DisposalTimeout = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<Assembly, PluginContainer> _plugins = [];

    public async ValueTask<TService> CreateInstanceAsync<TService>(CancellationToken cancellationToken = default, params object[] parameters)
    {
        return await CreateInstanceAsync<TService>(typeof(TService), cancellationToken, parameters);
    }

    public async ValueTask<TService> CreateInstanceAsync<TService>(Type serviceType, CancellationToken cancellationToken = default, params object[] parameters)
    {
        return (TService?)await CreateInstanceAsync(serviceType, cancellationToken, parameters) ??
               throw new InvalidOperationException($"Unable to cast instance of {serviceType} to {typeof(TService)}");
    }

    public async ValueTask<object> CreateInstanceAsync(Type serviceType, CancellationToken cancellationToken = default, params object[] parameters)
    {
        var assembly = serviceType.Assembly;

        if (serviceType.IsAssignableTo(typeof(IPlugin)))
        {
            logger.LogTrace("Injecting {PluginType}", serviceType);

            // The first plugin created from an assembly creates the assembly's container. The container is removed when a plugin of the assembly
            // unloads.
            var bringsContainer = !_plugins.ContainsKey(assembly);
            var pluginContainers = GetPluginContainer(assembly, cancellationToken);

            // Plugin => Plugin
            pluginContainers.Root.Add(ServiceDescriptor.Singleton(serviceType, serviceType));
            pluginContainers.Root.Add(ServiceDescriptor.Singleton(provider => (IPlugin)provider.GetRequiredService(serviceType)));
            pluginContainers.Root.Add(ServiceDescriptor.Singleton(provider => GetEntryPoint(assembly).GetRequiredService<ILoggerFactory>().CreateLogger(serviceType.Name)));

            try
            {
                GetEntryPoint(preferredAssembly: assembly).GetRequiredService(serviceType);
            }
            catch
            {
                // A plugin that couldn't be created will never unload. So remove what it created now, or it would keep its context alive.
                if (bringsContainer)
                    await RemovePluginAsync(assembly, cancellationToken);

                throw;
            }
        }

        var composite = GetEntryPoint(preferredAssembly: assembly);
        var instance = composite.GetService(serviceType) ?? ActivatorUtilities.CreateInstance(composite, serviceType, parameters);

        if (instance is not IEventListener listener)
            return instance;

        var events = rootContainer.Resolve<IEventService>();
        var unloading = FindPluginContainer(listener.GetType().Assembly)?.CancellationToken ?? CancellationToken.None;
        events.RegisterListeners(cancellationToken.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, unloading).Token : unloading, listener);

        return instance;
    }

    public void Register(Action<ServiceCollection> configure, bool activate = true)
    {
        var services = new ServiceCollection();
        configure(services);

        var assembly = configure.Method.DeclaringType?.Assembly ?? GetType().Assembly;

        foreach (var service in services)
            GetPluginContainer(assembly).Root.Add(service);

        if (!activate)
            return;

        foreach (var service in services)
        {
            if (service.Lifetime is ServiceLifetime.Transient)
                continue;

            var serviceType = service.ServiceType;

            if (serviceType.IsOpenGeneric())
                continue;

            switch (service.Lifetime)
            {
                case ServiceLifetime.Scoped:
                    {
                        var players = rootContainer.GetRequiredService<IPlayerService>();

                        foreach (var player in players.All)
                        {
                            // A player that leaves during this has its scopes disposed. It needs none of its services any more.
                            try
                            {
                                GetEntryPoint(player, assembly).GetRequiredService(serviceType);
                            }
                            // DryIoc fails in different ways when the player's scope is disposed during the resolution.
                            catch (Exception) when (player.Context.IsDisposed)
                            {
                                logger.LogTrace("Player {Player} left before its {ServiceType} service activated", player, serviceType);
                            }
                        }

                        break;
                    }
                case ServiceLifetime.Singleton:
                    GetEntryPoint(assembly).GetRequiredService(serviceType);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported service lifetime: {service.Lifetime}");
            }
        }
    }

    public object? GetService(Type serviceType)
    {
        return GetEntryPoint(preferredAssembly: serviceType.Assembly).GetService(serviceType);
    }

    public TService? GetService<TService>()
    {
        return GetEntryPoint(preferredAssembly: typeof(TService).Assembly).GetService<TService>();
    }

    public void ActivatePlayerScope(IPlayerContext context)
    {
        var playerStableHashCode = context.Player.GetStableHashCode();
        // Take a snapshot first. The queue would copy the dictionary's count and its items in two steps, and plugins can load or unload in between.
        var plugins = new Queue<KeyValuePair<Assembly, PluginContainer>>(_plugins.ToArray());

        while (plugins.TryDequeue(out var plugin))
        {
            var (assembly, container) = plugin;

            if (GetPlayerScope(container, playerStableHashCode, context) is not { } playerScope)
                continue;

            try
            {
                foreach (var registration in playerScope.Container.GetServiceRegistrations())
                {
                    if (registration.ServiceType.IsOpenGeneric())
                        continue;

                    if (registration.Factory?.Reuse is not CurrentScopeReuse)
                        continue;

                    _ = GetEntryPoint(context.Player, assembly).GetRequiredService(registration.ServiceType);
                }
            }
            // The plugin's container is removed from the entry point before it is disposed. After that the entry point has none of its services.
            catch (Exception exception) when (exception is ContainerException or InvalidOperationException && (container.Root.Container.IsDisposed || !_plugins.ContainsKey(assembly)))
            {
                // The plugin unloaded in the meantime. It has no services for the player any more.
            }
        }
    }

    public async ValueTask DisposePlayerScopeAsync(IPlayerContext context, CancellationToken cancellationToken = default)
    {
        var events = rootContainer.Resolve<IEventService>();
        var playerStableHashCode = context.Player.GetStableHashCode();
        var scopes = new List<IResolverContext>();

        foreach (var plugin in _plugins.Values)
        {
            if (!plugin.Scopes.TryRemove(playerStableHashCode, out var resolverContext))
                continue;

            foreach (var scope in resolverContext.CurrentScope)
            {
                foreach (var service in scope.GetSnapshotOfServicesWithFactoryIDs())
                {
                    if (service.Value is not IEventListener listener)
                        continue;

                    events.UnregisterListeners(listener);
                }
            }

            scopes.Add(resolverContext);
        }

        await Task.WhenAll(scopes.Select(scope => DisposeContainerAsync(scope, cancellationToken).AsTask()));
    }

    public bool TryGetServiceReuse(Type serviceType, out ServiceLifetime reuse)
    {
        var registration = _plugins.TryGetValue(serviceType.Assembly, out var pluginContainer)
            ? pluginContainer.Root.Container.GetServiceRegistrations().FirstOrDefault(registration => registration.ServiceType == serviceType)
            : default;
        var registered = registration.Factory is not null;

        reuse = registration.Factory?.Reuse switch
        {
            SingletonReuse => ServiceLifetime.Singleton,
            CurrentScopeReuse => ServiceLifetime.Scoped,
            _ => ServiceLifetime.Transient
        };

        return registered;
    }

    public IServiceProvider GetEntryPoint(IPlayer player, Assembly? preferredAssembly = null)
    {
        var playerStableHashCode = player.GetStableHashCode();

        foreach (var container in _plugins.Values)
            GetPlayerScope(container, playerStableHashCode, player.Context);

        return CombineLazy(
            () => GetScopedContainers(playerStableHashCode, preferredAssembly),
            () => GetRootContainers(preferredAssembly),
            player.Context);
    }

    public IServiceProvider GetEntryPoint(Assembly? preferredAssembly = null)
    {
        return CombineLazy(() => GetRootContainers(preferredAssembly));
    }

    /// <summary>
    /// Gets every service registered as <typeparamref name="TService" /> or as a type derived from it, in the proxy's container and in the
    /// container of every loaded plugin. The services of a plugin that unloaded are not included.
    /// </summary>
    internal IReadOnlyList<TService> GetAllServices<TService>()
    {
        var services = new List<TService>();

        foreach (var serviceProvider in GetRootContainers())
        {
            var container = serviceProvider.Container;

            try
            {
                var serviceTypes = container.GetServiceRegistrations().Select(registration => registration.ServiceType).Where(type => type.IsAssignableTo(typeof(TService))).Distinct();

                foreach (var serviceType in serviceTypes)
                    services.AddRange(container.ResolveMany(serviceType).OfType<TService>());
            }
            // A plugin that unloads in the meantime disposes its container. It has no services any more.
            catch (ContainerException) when (container.IsDisposed)
            {
            }
        }

        return services;
    }

    public bool IsInPlayerScope(IPlayer player, object service)
    {
        var serviceType = service.GetType();
        var playerStableHashCode = player.GetStableHashCode();

        if (!_plugins.TryGetValue(serviceType.Assembly, out var pluginContainer))
            return false;

        if (!pluginContainer.Scopes.TryGetValue(playerStableHashCode, out var playerScope))
            return false;

        return playerScope.CurrentScope.SelectMany(scope => scope.GetSnapshotOfServicesWithFactoryIDs()).Any(scopedService => ReferenceEquals(scopedService.Value, service));
    }

    // Runs after the plugin's own unloading listeners. Those still use the plugin's services and listen to the events they raise, such as a kick.
    [Subscribe(PostOrder.First)]
    public async ValueTask OnPluginUnloaded(PluginUnloadedEvent @event, CancellationToken cancellationToken)
    {
        await RemovePluginAsync(@event.Plugin.GetType().Assembly, cancellationToken);
    }

    private async ValueTask RemovePluginAsync(Assembly assembly, CancellationToken cancellationToken)
    {
        // Remove the container before the listeners. A listener that the container resolves in the meantime unregisters itself, because its
        // plugin is gone.
        var removed = _plugins.TryRemove(assembly, out var container);

        // The assemblies that the plugin depends on load into its context and unload with it. So their listeners are removed with the plugin too.
        var context = AssemblyLoadContext.GetLoadContext(assembly) is { IsCollectible: true } pluginContext ? pluginContext : null;

        var events = rootContainer.GetRequiredService<IEventService>();
        events.UnregisterListeners(events.Listeners.Where(listener => IsOfPlugin(listener.GetType().Assembly)));

        if (!removed || container is null)
            return;

        await DisposeContainerAsync(container.Root.Container, cancellationToken);

        await Task.WhenAll(container.Scopes.Values.Select(scope => DisposeContainerAsync(scope, cancellationToken).AsTask()));

        // DryIoc creates a new stack the next time it needs one. Resolutions that are running keep the stack they already hold.
        EmptyRequestStackField.SetValue(Request.Empty, null);
        PooledRequestField.SetValue(null, null);

        return;

        bool IsOfPlugin(Assembly listenerAssembly) => listenerAssembly == assembly || (context is not null && AssemblyLoadContext.GetLoadContext(listenerAssembly) == context);
    }

    // Disposes a plugin's container or a player's scope opened from it, and then the services it created. DryIoc can't be left to dispose the
    // services: its Dispose skips those that are only IAsyncDisposable, and its DisposeAsync hides a failure or skips the services after it.
    private async ValueTask DisposeContainerAsync(IResolverContext container, CancellationToken cancellationToken)
    {
        // A player can leave while the plugin unloads. Only one of them gets the services to dispose. A resolution that is running can still add a
        // service, and DryIoc fails to when the map has no entry for it.
        var services = Interlocked.Exchange(ref GetDisposables((Scope)container.CurrentOrSingletonScope), ImHashMap.Entry(0, ImList<object>.Empty));

        // Nothing resolves the services any more once they are being disposed. That can take a while, and scopes open in the meantime.
        container.Dispose();
        DropDisposedScopeMaps();

        var limit = Task.Delay(DisposalTimeout, cancellationToken);

        foreach (var service in services.Enumerate().SelectMany(entry => entry.Value.Enumerate()))
        {
            var disposal = DisposeServiceAsync(service, cancellationToken);

            if (await Task.WhenAny(disposal, limit) != disposal)
                logger.LogWarning("{ServiceType} service is still being disposed, but nothing waits for it any more", service.GetType());
        }
    }

    private async Task DisposeServiceAsync(object service, CancellationToken cancellationToken)
    {
        try
        {
            // DisposeAsync can also block before it returns its task
            if (service is IAsyncDisposable asyncDisposable)
                await Task.Run(() => asyncDisposable.DisposeAsync().AsTask(), cancellationToken);
            else
                ((IDisposable)service).Dispose();
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "{ServiceType} service failed to dispose", service.GetType());
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_disposables")]
    private static extern ref ImHashMap<int, ImList<object>> GetDisposables(Scope scope);

    // From now on, new scopes start from empty maps of their own. Services stored late go to the old maps, which only the disposed scopes keep.
    private static void DropDisposedScopeMaps()
    {
        EmptyScopeMapsField.SetValue(null, CreateEmptyScopeMapsMethod.Invoke(null, null));
    }

    private IEnumerable<IServiceProvider> GetScopedContainers(int playerStableHashCode, Assembly? preferredAssembly = null)
    {
        foreach (var assembly in GetPluginAssemblies(preferredAssembly))
        {
            if (!_plugins.TryGetValue(assembly, out var pluginContainer))
                continue;

            if (!pluginContainer.Scopes.TryGetValue(playerStableHashCode, out var playerScope))
                continue;

            yield return playerScope;
        }

        foreach (var serviceProvider in GetRootContainers(preferredAssembly))
            yield return serviceProvider;
    }

    private IEnumerable<IServiceProvider> GetRootContainers(Assembly? preferredAssembly = null)
    {
        if (preferredAssembly is not null && _plugins.TryGetValue(preferredAssembly, out var preferredContainer))
            yield return preferredContainer.Root;

        yield return rootContainer;

        foreach (var assembly in GetPluginAssemblies(preferredAssembly))
        {
            if (assembly == preferredAssembly)
                continue;

            // Skip a plugin that is unloading right now. Giving it a new container would keep it alive.
            if (_plugins.TryGetValue(assembly, out var pluginContainer))
                yield return pluginContainer.Root;
        }
    }

    private IEnumerable<Assembly> GetPluginAssemblies(Assembly? preferredAssembly = null)
    {
        var assemblies = _plugins.Keys.AsEnumerable();

        if (preferredAssembly is not null)
            assemblies = assemblies.OrderByDescending(assembly => assembly == preferredAssembly);

        return assemblies;
    }

    private IResolverContext? GetPlayerScope(PluginContainer container, int playerStableHashCode, IPlayerContext context)
    {
        if (container.Scopes.TryGetValue(playerStableHashCode, out var playerScope))
            return playerScope;

        // A player that left gets no scopes: a scope would keep the player and the plugins of its services alive. A plugin that unloaded has
        // no scopes either.
        if (context.IsDisposed || container.Root.Container.IsDisposed)
            return null;

        try
        {
            playerScope = container.Root.Container.OpenScope(nameof(IPlayer));
        }
        catch (ContainerException) when (container.Root.Container.IsDisposed)
        {
            return null;
        }

        playerScope.Use(context);

        if (!container.Scopes.TryAdd(playerStableHashCode, playerScope))
        {
            playerScope.Dispose();
            return container.Scopes.GetValueOrDefault(playerStableHashCode);
        }

        // The player left while the scope was being opened, after its other scopes were disposed.
        if (context.IsDisposed && container.Scopes.TryRemove(KeyValuePair.Create(playerStableHashCode, playerScope)))
        {
            playerScope.Dispose();
            DropDisposedScopeMaps();
            return null;
        }

        return playerScope;
    }

    // A plugin's listeners can also come from the assemblies it depends on. Those load into the plugin's context, next to its own assembly.
    private PluginContainer? FindPluginContainer(Assembly assembly)
    {
        if (_plugins.TryGetValue(assembly, out var pluginContainer))
            return pluginContainer;

        var context = AssemblyLoadContext.GetLoadContext(assembly);
        return _plugins.FirstOrDefault(plugin => AssemblyLoadContext.GetLoadContext(plugin.Key) == context).Value;
    }

    private PluginContainer GetPluginContainer(Assembly pluginAssembly, CancellationToken cancellationToken = default)
    {
        if (_plugins.TryGetValue(pluginAssembly, out var pluginContainer))
            return pluginContainer;

        var emptyContainer = Combine();
        pluginContainer = new PluginContainer(Root: emptyContainer, Scopes: [], cancellationToken);

        // DryIoc keeps track of the transient services that are IDisposable, to dispose them with whatever they were created for, and gives them
        // another reuse. This does the same for the others that are IAsyncDisposable. Like DryIoc, it goes by the registered type and not by the
        // instance, because a factory can return a service that is still in use, such as a singleton.
        emptyContainer.RegisterInitializer<object>((service, owner) => owner.TrackAsyncDisposable((IAsyncDisposable)service),
            request => request.Reuse == Reuse.Transient && request.GetKnownImplementationOrServiceType().IsAssignableTo(typeof(IAsyncDisposable)));

        if (_plugins.TryAdd(pluginAssembly, pluginContainer))
            return pluginContainer;

        emptyContainer.Dispose();

        if (_plugins.TryGetValue(pluginAssembly, out pluginContainer))
            return pluginContainer;

        throw new InvalidOperationException($"Failed to get or create plugin container for {pluginAssembly.FullName}.");
    }

    private Container Combine(params IServiceProvider[] containers)
    {
        return CombineLazy(() => containers);
    }

    private Container CombineLazy(Func<IEnumerable<IServiceProvider>> getContainers, Func<IEnumerable<IServiceProvider>>? getSingletonContainers = null, IPlayerContext? playerContext = null)
    {
        var events = rootContainer.Resolve<IEventService>();
        var getSingletonResolutionContainers = getSingletonContainers ?? getContainers;

        return new Container(rootContainer.Rules.WithUnknownServiceResolvers(ResolveFactory));

        InstanceFactory? ResolveFactory(Request request)
        {
            var getResolutionContainers =
                request.Flags.HasFlag(RequestFlags.IsSingletonOrDependencyOfSingleton) || IsSingletonService(request.ServiceType)
                    ? getSingletonResolutionContainers
                    : getContainers;

            var service = ResolveService(request.ServiceType, getResolutionContainers, request.Container);
            return service is null ? null : InstanceFactory.Of(service);
        }

        object? ResolveService(Type serviceType, Func<IEnumerable<IServiceProvider>> getServiceProviders, IContainer entryPointContainer)
        {
            var ownerContainer = AdoptOpenGenericRegistrations(serviceType);
            var serviceProviders = getServiceProviders()
                .OrderByDescending(serviceProvider => GetServiceProviderPriority(serviceProvider.Container, serviceType))
                .ThenByDescending(serviceProvider => serviceProvider.Container == ownerContainer);

            foreach (var serviceProvider in serviceProviders)
            {
                // A service closed over the types of a plugin that unloaded meanwhile would keep it alive in any other container
                if (ownerContainer is { IsDisposed: true })
                    return null;

                var container = serviceProvider.Container;
                object? service;

                try
                {
                    if (!container.CanGetService(serviceType))
                        continue;

                    var configuredContainer = container.With(
                        parent: entryPointContainer,
                        rules: container.Rules.WithUnknownServiceResolvers(ResolveFactory),
                        scopeContext: null,
                        registrySharing: RegistrySharing.CloneAndDropCache,
                        singletonScope: container.SingletonScope,
                        currentScope: null,
                        isRegistryChangePermitted: null);

                    var resolver = serviceProvider is IResolverContext { CurrentScope: not null } resolverContext
                        ? configuredContainer.WithCurrentScope(resolverContext.CurrentScope)
                        : configuredContainer;

                    service = resolver.Resolve(serviceType, IfUnresolved.ReturnDefault);
                }
                // A plugin that unloads disposes its containers and the player scopes opened from them. It then provides no services, not even to a
                // resolution that reaches it through another plugin's container. DryIoc fails such a resolution with whatever the disposal left half
                // done, for example a NullReferenceException. So for a player scope, check the container it was opened from.
                catch (Exception exception) when (exception is ContainerException { Error: var error } && (error == Error.ContainerIsDisposed || error == Error.ScopeIsDisposed) ||
                                                  container.IsDisposed || container.Parent is { IsDisposed: true } ||
                                                  serviceProvider is IResolverContext { CurrentScope.IsDisposed: true })
                {
                    continue;
                }

                if (service is null)
                    continue;

                if (service is IEventListener listener)
                {
                    events.RegisterListeners(FindPluginContainer(listener.GetType().Assembly)?.CancellationToken ?? CancellationToken.None, listener);

                    // A player can connect while a plugin unloads. It then resolves the plugin's services after the plugin's listeners were unregistered.
                    // A player can also leave while its services are being activated. Its scopes, and their listeners, are disposed in the meantime.
                    if ((listener.GetType().Assembly is { IsCollectible: true } listenerAssembly && FindPluginContainer(listenerAssembly) is null) || (playerContext is { IsDisposed: true } && !IsSingletonService(serviceType)))
                        events.UnregisterListeners(listener);
                }

                return service;
            }

            return null;
        }

        static int GetServiceProviderPriority(IContainer container, Type serviceType)
        {
            if (!serviceType.IsConstructedGenericType)
                return 0;

            if (container.IsRegistered(serviceType))
                return 3;

            if (HasRelatedClosedGenericRegistration(container, serviceType))
                return 2;

            if (container.IsRegistered(serviceType.GetGenericTypeDefinition()))
                return 1;

            return 0;
        }

        static bool HasRelatedClosedGenericRegistration(IContainer container, Type serviceType)
        {
            var genericArguments = serviceType.GetGenericArguments();

            return container
                .GetServiceRegistrations()
                .Any(registration =>
                {
                    if (!registration.ServiceType.IsConstructedGenericType)
                        return false;

                    return registration.ServiceType.GetGenericArguments().Any(genericArguments.Contains);
                });
        }

        bool IsSingletonService(Type serviceType)
        {
            return getSingletonResolutionContainers()
                .Select(serviceProvider => serviceProvider.Container)
                .SelectMany(container => container.GetServiceRegistrations())
                .Any(registration => Matches(serviceType, registration.ServiceType) && registration.Factory?.Reuse is SingletonReuse);
        }

        static bool Matches(Type requestedServiceType, Type registeredServiceType)
        {
            return requestedServiceType == registeredServiceType || requestedServiceType.IsConstructedGenericType && requestedServiceType.GetGenericTypeDefinition() == registeredServiceType;
        }
    }

    /// <summary>
    /// Some services are closed generics over a plugin's types, such as <c>ILogger&lt;T&gt;</c> for a plugin's service. Their open generics
    /// are registered in other containers. This method registers those open generics in the plugin's own container as well.
    /// A container caches every closed generic it creates, and its singletons, for as long as the container lives. That would keep the plugin
    /// alive after it unloads. So the plugin's container creates them, and disposes them when the plugin unloads.
    /// </summary>
    /// <returns>The container of the plugin whose types the service type is closed over, or <see langword="null" /> when there is no such plugin.</returns>
    private IContainer? AdoptOpenGenericRegistrations(Type serviceType)
    {
        if (!serviceType.IsConstructedGenericType || FindOwnerContainer(serviceType) is not { } ownerContainer)
            return null;

        var definition = serviceType.GetGenericTypeDefinition();

        if (ownerContainer.IsRegistered(definition))
            return ownerContainer;

        foreach (var serviceProvider in GetRootContainers())
        {
            var container = serviceProvider.Container;

            if (container == ownerContainer)
                continue;

            foreach (var registration in container.GetServiceRegistrations())
            {
                if (registration.ServiceType != definition || registration.Factory is not ReflectionFactory factory)
                    continue;

                // Several resolutions can adopt the same registrations at once. Each implementation is still appended only once.
                ownerContainer.Register(ReflectionFactory.Of(factory.ImplementationType, factory.Reuse, factory.Made, factory.Setup), definition, registration.OptionalServiceKey, IfAlreadyRegistered.AppendNewImplementation, isStaticallyChecked: true);
            }
        }

        return ownerContainer;
    }

    private IContainer? FindOwnerContainer(Type type)
    {
        if (_plugins.TryGetValue(type.Assembly, out var pluginContainer))
            return pluginContainer.Root.Container;

        if (type.HasElementType && type.GetElementType() is { } elementType && FindOwnerContainer(elementType) is { } elementOwnerContainer)
            return elementOwnerContainer;

        if (!type.IsGenericType)
            return null;

        foreach (var argument in type.GetGenericArguments())
        {
            if (FindOwnerContainer(argument) is { } argumentOwnerContainer)
                return argumentOwnerContainer;
        }

        return null;
    }

    // Players join and leave on threads of their own, each opening or disposing its scopes. The token is canceled when the plugin unloads.
    private record PluginContainer(IServiceProvider Root, ConcurrentDictionary<int, IResolverContext> Scopes, CancellationToken CancellationToken);
}
