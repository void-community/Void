using System.Reflection;
using System.Runtime.Loader;
using Void.Proxy.Plugins.Dependencies;

namespace Void.Proxy.Plugins.Context;

public class PluginAssemblyLoadContext : AssemblyLoadContext
{
    private readonly ILogger<PluginAssemblyLoadContext> _logger;
    private readonly ManagedResolver _resolver;

    /// <summary>
    /// The plugin assembly, until the context starts unloading. The runtime keeps an unloading context alive until its assemblies are
    /// collected. So a context that kept a reference to its assembly would never unload.
    /// </summary>
    public Assembly? PluginAssembly { get; private set; }

    /// <summary>
    /// Gets whether the context's container has started to unload. It becomes true before the plugins are notified. Services that keep
    /// things a plugin gives them use it to accept nothing more from that plugin.
    /// </summary>
    public bool IsUnloading => _unloading;

    private volatile bool _unloading;

    public PluginAssemblyLoadContext(ILogger<PluginAssemblyLoadContext> logger, ManagedResolver resolver, string name, Stream assemblyStream) : base(name, true)
    {
        _logger = logger;
        _resolver = resolver;

        PluginAssembly = LoadFromStream(assemblyStream);
        Unloading += context => PluginAssembly = null;
    }

    internal void BeginUnload()
    {
        _unloading = true;
    }

    protected override Assembly Load(AssemblyName assemblyName)
    {
        _logger.LogTrace("Loading {AssemblyName} assembly into {ContextName} context", assemblyName.Name, Name);

        var assembly = _resolver.Resolve(this, assemblyName) ??
            throw new FileNotFoundException("Unable to resolve requested dependency");

        // Sorry, but where am I supposed to find your dependency?
        // Throw is mandatory to prevent unwanted search in Default context

        return assembly;
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName)
    {
        if (_resolver.ResolveUnmanagedDll(unmanagedDllName) is not { } libraryPath)
            return nint.Zero;

        return LoadUnmanagedDllFromPath(libraryPath);
    }
}
