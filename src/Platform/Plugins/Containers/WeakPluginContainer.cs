using System.Diagnostics.CodeAnalysis;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Plugins.Context;

namespace Void.Proxy.Plugins.Containers;

public class WeakPluginContainer
{
    private readonly CopyOnWriteCollection<WeakReference<IPlugin>> _references = new();
    private State _state = State.Loading;

    private enum State
    {
        Loading,
        Loaded,
        Unloading
    }

    [SuppressMessage("Style", "IDE0290:Use primary constructor", Justification = "They keep a strict reference to parameters")]
    public WeakPluginContainer(PluginAssemblyLoadContext context, params IPlugin[] plugins)
    {
        Context = context;

        foreach (var plugin in plugins)
            _references.Add(new WeakReference<IPlugin>(plugin, true));
    }

    public IEnumerable<IPlugin> Plugins => GetReferences();

    /// <summary>
    /// Gets the plugins of the container that are still alive. The plugins of an unloading container stop being alive when they are collected.
    /// </summary>
    public IEnumerable<IPlugin> AlivePlugins => _references.Snapshot.Select(reference => reference.TryGetTarget(out var plugin) ? plugin : null).OfType<IPlugin>();
    public bool IsAlive => _references.Snapshot.All(plugin => plugin.TryGetTarget(out _));
    public PluginAssemblyLoadContext Context { get; }

    /// <summary>
    /// Gets whether the container has started to unload and is still referenced. A container that refused to unload stays in this state.
    /// </summary>
    public bool IsUnloading => _state is State.Unloading;

    /// <summary>
    /// Gets whether the container has started to unload and none of its plugins is alive any more. It doesn't matter whether anything waited
    /// for that.
    /// </summary>
    public bool IsUnloaded => IsUnloading && !AlivePlugins.Any();
    public CancellationTokenSource CancellationTokenSource { get; } = new();

    /// <summary>
    /// Marks the plugins of the container as loaded. Only then can the container be unloaded.
    /// </summary>
    public void MarkLoaded()
    {
        Interlocked.CompareExchange(ref _state, State.Loaded, State.Loading);
    }

    /// <summary>
    /// Claims the container for unloading. Only one caller can claim it, and only after its plugins are loaded.
    /// </summary>
    /// <returns><see langword="true" /> for the caller that claimed it; <see langword="false" /> while it is loading, or after another caller claimed it.</returns>
    public bool TryBeginUnload()
    {
        if (Interlocked.CompareExchange(ref _state, State.Unloading, State.Loaded) is not State.Loaded)
            return false;

        Context.BeginUnload();
        return true;
    }

    public void Add(IPlugin plugin)
    {
        if (Plugins.Any(existingPlugin => existingPlugin.GetType().Assembly != plugin.GetType().Assembly))
            throw new InvalidOperationException($"Plugin {plugin.Name} is not from the same assembly as the others");

        _references.Add(new WeakReference<IPlugin>(plugin, true));
    }

    private IEnumerable<IPlugin> GetReferences()
    {
        foreach (var reference in _references.Snapshot)
        {
            yield return !reference.TryGetTarget(out var plugin)
                ? throw new ObjectDisposedException(Context.Name)
                : plugin;
        }
    }
}
