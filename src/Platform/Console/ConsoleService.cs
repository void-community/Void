using System.CommandLine;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Nito.AsyncEx;
using Void.Proxy.Api;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Events.Proxy;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Plugins.Context;
using Void.Terminal;
using SystemConsole = System.Console;

namespace Void.Proxy.Console;

public class ConsoleService(ILogger<ConsoleService> logger, ConsoleConfiguration consoleConfiguration, IRunOptions runOptions, ICommandService commands) : IConsoleService, IEventListener
{
    private readonly AsyncLock _optionDiscoveryLock = new();

    // Options that a plugin discovers belong to that plugin. They are removed with it, so the plugin can discover them again when it loads
    // again. They are stored under the name of the plugin's context, not under its assembly. A reference to the assembly would keep the
    // context alive for as long as an option is stored.
    private readonly Dictionary<string, List<Option>> _pluginOptions = [];
    private IPlugin? _loadingPlugin;

    private readonly PromptReader _reader = new();
    public static bool IsEnabled => !SystemConsole.IsInputRedirected && !SystemConsole.IsOutputRedirected;
    public IEnumerable<Option> DiscoveredOptions => consoleConfiguration.RootCommand.Options;

    public bool TryGetOptionValue<TValue>(Option<TValue> option, [MaybeNullWhen(false)] out TValue value)
    {
        EnsureOptionDiscovered(option);

        var parseResult = consoleConfiguration.RootCommand.Parse(runOptions.Arguments);
        var optionResult = parseResult.GetResult(option);

        value = parseResult.GetValue(option);
        return value is not null && optionResult is not null && !optionResult.Implicit;
    }

    public TValue? GetOptionValue<TValue>(Option<TValue> option)
    {
        EnsureOptionDiscovered(option);
        return consoleConfiguration.RootCommand.Parse(runOptions.Arguments).GetValue(option);
    }

    public TValue GetRequiredOptionValue<TValue>(Option<TValue> option)
    {
        EnsureOptionDiscovered(option);
        return consoleConfiguration.RootCommand.Parse(runOptions.Arguments).GetRequiredValue(option);
    }

    public void EnsureOptionDiscovered(Option option)
    {
        using var lockDisposable = _optionDiscoveryLock.Lock();

        if (consoleConfiguration.RootCommand.Options.Contains(option))
            return;

        // Find the plugin whose code asks for the option. A joining player can make one plugin ask while another plugin is loading.
        // A plugin that is unloading gets no more options, because its unloading could no longer remove them.
        var plugin = TryFindCaller(out var callingPlugin) ? callingPlugin : _loadingPlugin?.GetType().Assembly;

        var pluginContext = plugin is null ? null : AssemblyLoadContext.GetLoadContext(plugin) as PluginAssemblyLoadContext;

        if (pluginContext is { IsUnloading: true })
            return;

        foreach (var existingOption in consoleConfiguration.RootCommand.Options)
        {
            var existingAliases = existingOption.Aliases ?? [];
            var optionAliases = option.Aliases ?? [];

            if (!existingOption.Name.Equals(option.Name, StringComparison.OrdinalIgnoreCase) && !existingAliases.Any(alias => optionAliases.Contains(alias, StringComparer.OrdinalIgnoreCase)))
                continue;

            throw new InvalidOperationException($"Option with name or alias '{option.Name}' already exists. " +
                                                $"Discovered: {option.Name} ({string.Join(", ", optionAliases)}), " +
                                                $"Existing: {existingOption.Name} ({string.Join(", ", existingAliases)})");
        }

        var options = consoleConfiguration.RootCommand.Options;

        // Find the position where the new option should be inserted so that the list
        // remains ordered by two keys:
        //   1. Alias count, in descending order (options with more aliases come first)
        //   2. Name, in ascending order, case-insensitive
        //
        // The trick: build a tuple (-AliasCount, NameLowercase). Negating the alias count
        // flips the order so higher counts sort first. We then CompareTo the new option’s
        // tuple and TakeWhile all existing entries that are "less" than it, leaving us
        // with the correct insert index.

        var insertIndex = options.TakeWhile(existing => (-(existing.Aliases?.Count ?? 0), existing.Name?.ToLowerInvariant() ?? string.Empty).CompareTo((-(option.Aliases?.Count ?? 0), option.Name?.ToLowerInvariant() ?? string.Empty)) < 0).Count();
        options.Insert(insertIndex, option);

        if (pluginContext?.Name is not { } pluginName)
            return;

        if (!_pluginOptions.TryGetValue(pluginName, out var pluginOptions))
            _pluginOptions[pluginName] = pluginOptions = [];

        pluginOptions.Add(option);
        logger.LogTrace("Console option {Option} belongs to {Plugin}, which {How}", option.Name, pluginName, callingPlugin is null ? "was loading" : "asked for it");
    }

    // Tells whether Void's own code asks for the option, and which plugin that code is in, if any. Plugins load into collectible
    // contexts, and the proxy's own code doesn't. The nearest Void frame on the stack decides. The proxy's code can run below a plugin's
    // frames, for example in a continuation that a plugin's listener completes inline. Options asked for there belong to the proxy.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryFindCaller(out Assembly? plugin)
    {
        foreach (var frame in new StackTrace().GetFrames())
        {
            if (frame.GetMethod()?.DeclaringType is not { } type || type == typeof(ConsoleService) || type.DeclaringType == typeof(ConsoleService))
                continue;

            plugin = type.Assembly.IsCollectible ? type.Assembly : null;

            // Framework and library code only passes the request on, and the API only declares it. Skip their frames.
            if (plugin is not null || (type.Assembly.GetName().Name is { } name && name.StartsWith("Void.", StringComparison.Ordinal) && name != typeof(IConsoleService).Assembly.GetName().Name))
                return true;
        }

        plugin = null;
        return false;
    }

    // Plugins load one at a time. So the options discovered until a plugin has finished loading belong to that plugin.
    [Subscribe(PostOrder.First)]
    public void OnPluginLoading(PluginLoadingEvent @event)
    {
        using var lockDisposable = _optionDiscoveryLock.Lock();
        _loadingPlugin = @event.Plugin;
    }

    [Subscribe]
    public void OnPluginLoaded(PluginLoadedEvent @event)
    {
        using var lockDisposable = _optionDiscoveryLock.Lock();

        if (_loadingPlugin == @event.Plugin)
            _loadingPlugin = null;
    }

    [Subscribe]
    public void OnPluginUnloading(PluginUnloadingEvent @event)
    {
        using var lockDisposable = _optionDiscoveryLock.Lock();

        if (_loadingPlugin == @event.Plugin)
            _loadingPlugin = null;

        RemovePluginOptions(@event.Plugin);
    }

    // Remove them again after the plugin's listeners are gone. The plugin's code may have asked for an option in the meantime.
    [Subscribe(PostOrder.Last)]
    public void OnPluginUnloaded(PluginUnloadedEvent @event)
    {
        using var lockDisposable = _optionDiscoveryLock.Lock();
        RemovePluginOptions(@event.Plugin);
    }

    private void RemovePluginOptions(IPlugin plugin)
    {
        if (AssemblyLoadContext.GetLoadContext(plugin.GetType().Assembly)?.Name is not { } pluginName || !_pluginOptions.Remove(pluginName, out var pluginOptions))
            return;

        logger.LogTrace("Console options {Options} leave with {Plugin}", string.Join(", ", pluginOptions.Select(option => option.Name)), pluginName);

        foreach (var option in pluginOptions)
            consoleConfiguration.RootCommand.Options.Remove(option);
    }

    public async ValueTask HandleCommandsAsync(CancellationToken cancellationToken = default)
    {
        if (!consoleConfiguration.HasTerminal || !IsEnabled)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return;
        }

        var command = await _reader.ReadLineAsync(async (input, readLineCancellationToken) =>
        {
            var suggestions = await SuggestAsync(input, readLineCancellationToken);
            return suggestions.Select(suggestion => suggestion.Text).ToArray();
        }, cancellationToken);

        logger.LogInformation("Proxy issued command: {Command}", command);

        if (string.IsNullOrWhiteSpace(command))
            return;

        try
        {
            await commands.ExecuteAsync(this, command, cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogError("{Exception}", exception);
        }
    }

    [Subscribe(PostOrder.Last)]
    public void OnProxyStarting(ProxyStartingEvent @event)
    {
        if (!consoleConfiguration.HasTerminal)
            return;

        SystemConsole.SetOut(_reader.TextWriter);

        if (!IsEnabled)
            return;

        _reader.ResetStyle();
        _reader.HideCursor();
    }

    [Subscribe]
    public void OnProxyStopping(ProxyStoppingEvent @event)
    {
        if (!consoleConfiguration.HasTerminal)
            return;

        if (!IsEnabled)
            return;

        _reader.ResetStyle();
        _reader.ShowCursor();
    }

    public ValueTask SendMessageAsync(string message, CancellationToken cancellationToken = default)
    {
        logger.LogInformation("{Message}", message);
        return ValueTask.CompletedTask;
    }

    public override string ToString()
    {
        return nameof(Console);
    }

    private async ValueTask<IEnumerable<ICommandSuggestion>> SuggestAsync(string input, CancellationToken cancellationToken = default)
    {
        return await commands.SuggestAsync(input, this, cancellationToken);
    }
}
