using System.Reflection;

namespace Void.Proxy.Api.Plugins;

/// <summary>
///     Manages the lifecycle of proxy plugins, including discovery, loading, and unloading. Each plugin is a <c>.dll</c> that
///     loads into an isolated <see cref="System.Runtime.Loader.AssemblyLoadContext" /> of its own.
/// </summary>
public interface IPluginService
{
    /// <summary>
    ///     Gets the instances of the <see cref="IPlugin" /> implementations that the loaded plugins contain.
    /// </summary>
    IEnumerable<IPlugin> All { get; }

    /// <summary>
    ///     Gets the names of the loaded plugins, such as <c>Void.Proxy.Plugins.Essentials.dll</c>.
    /// </summary>
    IEnumerable<string> Names { get; }

    /// <summary>
    ///     Loads plugins specified via the <c>--plugin</c>/<c>-p</c> command-line arguments
    ///     or the <c>VOID_PLUGINS</c> environment variable.
    ///     Each entry may be a local file path, a directory path, or an HTTP/HTTPS URL.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    ValueTask LoadEnvironmentPluginsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    ///     Loads plugins embedded as manifest resources in the executing assembly.
    ///     Resources whose names contain <c>Plugins</c> are treated as plugin assemblies.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    ValueTask LoadEmbeddedPluginsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    ///     Loads all <c>.dll</c> files found in <paramref name="path" /> as plugins.
    ///     Creates the directory when it does not already exist.
    /// </summary>
    /// <param name="path">Relative or absolute path to the plugins directory. Defaults to <c>"plugins"</c>.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    ValueTask LoadDirectoryPluginsAsync(string path = "plugins", CancellationToken cancellationToken = default);

    /// <summary>
    ///     Sequentially loads environment plugins (from command-line arguments and environment variables),
    ///     embedded plugins, and directory plugins from <paramref name="path" />.
    /// </summary>
    /// <param name="path">
    ///     Relative or absolute path to the directory scanned for plugin <c>.dll</c> files. Defaults to
    ///     <c>"plugins"</c>.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    ValueTask LoadPluginsAsync(string path = "plugins", CancellationToken cancellationToken = default);

    /// <summary>
    ///     Loads the plugin with the given name: one of the <c>.dll</c> files in the <c>plugins</c> directory or of the plugins
    ///     embedded in the proxy. A <c>.dll</c> file in the <c>plugins</c> directory is loaded in place of the embedded plugin of
    ///     the same name.
    /// </summary>
    /// <param name="name">The exact name of the plugin, such as <c>Void.Proxy.Plugins.Essentials.dll</c>.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">
    ///     The plugin is already loaded, or no plugin has that name. When several loads of one name run at once, all but one throw.
    /// </exception>
    /// <exception cref="Exception">
    ///     The plugin's assembly couldn't be read, or the plugin failed to load. The plugin isn't kept in that case, and can be loaded again.
    /// </exception>
    ValueTask LoadPluginAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Unloads every loaded plugin.
    /// </summary>
    /// <param name="cancellationToken">
    ///     A token to cancel the wait for the plugins to be collected. Plugins that have started to unload still finish unloading.
    /// </param>
    ValueTask UnloadPluginsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    ///     Unloads the plugin with the given name. It fires <c>PluginUnloadingEvent</c> for every <see cref="IPlugin" /> implementation the
    ///     plugin contains, cancels the plugin's cancellation token, then fires <c>PluginUnloadedEvent</c> for each of them, and unloads its
    ///     assemblies. Then it waits up to 10 seconds until nothing references the plugin's types or objects any more.
    /// </summary>
    /// <remarks>
    ///     If something still references the plugin after that, the plugin refuses to unload. The exception then tells what references
    ///     it: each chain of references, by type and field, from a static field, a thread or a handle to the plugin. The plugin
    ///     leaves <see cref="Names" /> once nothing references it any more. When a listener fails one of the events, the failure is
    ///     logged and the unload continues.
    /// </remarks>
    /// <param name="name">The name of the plugin to unload, as returned by <see cref="Names" />.</param>
    /// <param name="cancellationToken">
    ///     A token to cancel the wait for the plugin to be collected. A plugin that has started to unload still finishes unloading.
    /// </param>
    /// <exception cref="Exception">
    ///     Thrown when the plugin is not found, is still loading, is already unloading or unloaded, or refuses to unload within the
    ///     timeout. When several unloads of one plugin run at once, all but one throw.
    /// </exception>
    ValueTask UnloadPluginAsync(string name, CancellationToken cancellationToken = default);
}
