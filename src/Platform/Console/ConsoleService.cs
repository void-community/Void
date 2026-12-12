using System.Collections.Frozen;
using System.CommandLine;
using System.Diagnostics.CodeAnalysis;
using Nito.AsyncEx;
using Void.Proxy.Api;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Console.Extensions;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Events.Proxy;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Plugins.Dependencies;
using Void.Terminal;
using SystemConsole = System.Console;

namespace Void.Proxy.Console;

public class ConsoleService(ILogger<ConsoleService> logger, ConsoleConfiguration consoleConfiguration, IRunOptions runOptions, ICommandService commands, IDependencyService dependencies) : IConsoleService, IEventListener
{
    // Guards the root command's options. They are a plain list of System.CommandLine, which is not thread-safe, and plugins that load and
    // unload at the same time change it. Reads don't take this lock: they use the parse result published after each change.
    private readonly AsyncLock _syncLock = new();

    // The options added from the containers. The root command also has options of its own, such as --help, which stay. Changed only under
    // _syncLock.
    private readonly HashSet<Option> _registeredOptions = [];

    // The registered options and the arguments parsed with them, replaced as a whole after each change.
    private ParsedOptions? _parsedOptions;

    private readonly PromptReader _reader = new();
    public static bool IsEnabled => !SystemConsole.IsInputRedirected && !SystemConsole.IsOutputRedirected;
    public IEnumerable<Option> DiscoveredOptions => consoleConfiguration.RootCommand.Options;

    public bool TryGetOptionValue<TValue>(Option<TValue> option, [MaybeNullWhen(false)] out TValue value)
    {
        var parseResult = Parse(option);
        var optionResult = parseResult.GetResult(option);

        value = parseResult.GetValue(option);
        return value is not null && optionResult is not null && !optionResult.Implicit;
    }

    public TValue? GetOptionValue<TValue>(Option<TValue> option)
    {
        return Parse(option).GetValue(option);
    }

    public TValue GetRequiredOptionValue<TValue>(Option<TValue> option)
    {
        return Parse(option).GetRequiredValue(option);
    }

    private ParseResult Parse(Option option)
    {
        if (Volatile.Read(ref _parsedOptions) is { } parsedOptions && parsedOptions.Options.Contains(option))
            return parsedOptions.Result;

        // A plugin can register an option and read it while it is still loading, before its load syncs the options
        parsedOptions = SyncOptions();

        if (!parsedOptions.Options.Contains(option))
            throw new InvalidOperationException($"Option {option.Name} is not registered. Register it with {nameof(ServiceCollectionExtensions.AddCommandLineOption)}.");

        return parsedOptions.Result;
    }

    [Subscribe]
    public void OnPluginLoaded(PluginLoadedEvent @event)
    {
        SyncOptions();
    }

    // Runs after the plugin's container is removed, so the plugin's options are no longer registered. Removing them here, and not at the
    // next parse, keeps the root command from holding the plugin alive.
    [Subscribe(PostOrder.Last)]
    public void OnPluginUnloaded(PluginUnloadedEvent @event)
    {
        SyncOptions();
    }

    // Makes the root command's options match the options registered in the containers, and publishes the arguments parsed with them.
    private ParsedOptions SyncOptions()
    {
        using var lockDisposable = _syncLock.Lock();

        var registered = ((DependencyService)dependencies).GetAllServices<Option>().ToHashSet();
        var options = consoleConfiguration.RootCommand.Options;

        foreach (var option in _registeredOptions.Where(option => !registered.Contains(option)).ToArray())
        {
            options.Remove(option);
            _registeredOptions.Remove(option);
        }

        foreach (var option in registered.Where(option => !_registeredOptions.Contains(option)))
        {
            var optionAliases = option.Aliases ?? [];

            if (options.FirstOrDefault(existing => existing.Name.Equals(option.Name, StringComparison.OrdinalIgnoreCase) || (existing.Aliases ?? []).Any(alias => optionAliases.Contains(alias, StringComparer.OrdinalIgnoreCase))) is { } existingOption)
            {
                logger.LogError("Option {Option} ({Aliases}) is not registered, as option {Existing} ({ExistingAliases}) already has its name or an alias", option.Name, string.Join(", ", optionAliases), existingOption.Name, string.Join(", ", existingOption.Aliases ?? []));
                continue;
            }

            // Keep the options ordered by alias count, descending, then by name, ascending and ignoring case.
            var insertIndex = options.TakeWhile(existing => (-(existing.Aliases?.Count ?? 0), existing.Name?.ToLowerInvariant() ?? string.Empty).CompareTo((-(option.Aliases?.Count ?? 0), option.Name?.ToLowerInvariant() ?? string.Empty)) < 0).Count();
            options.Insert(insertIndex, option);
            _registeredOptions.Add(option);
        }

        var parsedOptions = new ParsedOptions(_registeredOptions.ToFrozenSet(), consoleConfiguration.RootCommand.Parse(runOptions.Arguments));
        Volatile.Write(ref _parsedOptions, parsedOptions);

        return parsedOptions;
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

    // Runs after the other listeners of the event, which may register options. The proxy parses its arguments once it has started, so every
    // option must be known by then.
    [Subscribe(PostOrder.Last)]
    public void OnProxyStarting(ProxyStartingEvent @event)
    {
        SyncOptions();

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

    private sealed record ParsedOptions(FrozenSet<Option> Options, ParseResult Result);
}
