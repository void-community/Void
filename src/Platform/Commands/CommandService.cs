using System.Reflection;
using Void.Minecraft.Commands.Brigadier;
using Void.Minecraft.Commands.Brigadier.Context;
using Void.Minecraft.Commands.Brigadier.Exceptions;
using Void.Minecraft.Commands.Brigadier.Suggestion;
using Void.Minecraft.Commands.Brigadier.Tree;
using Void.Minecraft.Commands.Brigadier.Tree.Nodes;
using Void.Minecraft.Events.Chat;
using Void.Minecraft.Players.Extensions;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Extensions.Reflection;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Players;
using StringReader = Void.Minecraft.Commands.Brigadier.StringReader;

namespace Void.Proxy.Commands;

public class CommandService(ILogger<ICommandService> logger, IEventService events, IHostApplicationLifetime hostApplicationLifetime) : ICommandService, IEventListener
{
    private readonly CommandDispatcher _dispatcher = new();

    public ICommandDispatcher Dispatcher => _dispatcher;

    public async ValueTask<CommandExecutionResult> ExecuteAsync(ICommandSource source, string command, CancellationToken cancellationToken = default)
    {
        return await ExecuteAsync(source, command, Side.Proxy, cancellationToken);
    }

    public async ValueTask<CommandExecutionResult> ExecuteAsync(ICommandSource source, string command, Side origin, CancellationToken cancellationToken = default)
    {
        // A player's command comes without the slash the player typed. Another one is part of its name, such as in //wand.
        if (origin is Side.Proxy && command.StartsWith('/'))
            command = command[1..];

        try
        {
            var player = source as IPlayer;
            player?.Logger.LogInformation("Entered command: {Command}", command);

            var results = await _dispatcher.ParseAsync(new StringReader(command), source, cancellationToken);

            if (results.Reader.CanRead || ContextChain.TryFlatten(results.Context.Build(results.Reader.Source)) is null)
            {
                if (player is null)
                    return CommandExecutionResult.Executed;

                await events.ThrowAsync(new ChatCommandSendEvent(player, command, origin), cancellationToken);
                return CommandExecutionResult.Forwarded;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    // TODO: Handle error codes appropriately
                    _ = await _dispatcher.ExecuteAsync(results, cancellationToken);
                }
                catch (StreamException)
                {
                    // Ignore
                }
                catch (OperationCanceledException exception) when (hostApplicationLifetime.ApplicationStopping.IsCancellationRequested)
                {
                    // Such as a move to another server
                    logger.LogDebug(exception, "Command {Command} from {Source} was canceled because the proxy stops", command, source);
                }
                catch (Exception exception)
                {
                    logger.LogCritical(exception, "An exception occurred while executing command {Command} from {Source}", command, source);
                }
            }, cancellationToken);

            return CommandExecutionResult.Executed;
        }
        catch (CommandSyntaxException exception)
        {
            if (source is IPlayer player)
                await player.SendChatMessageAsync(exception.Message, cancellationToken);

            return CommandExecutionResult.Exception;
        }
    }

    public async ValueTask<IEnumerable<ICommandSuggestion>> SuggestAsync(string input, ICommandSource source, CancellationToken cancellationToken = default)
    {
        try
        {
            var suggestions = await _dispatcher.SuggestAsync(input, source, cancellationToken);
            return [.. suggestions.All.Select(suggestion => new CommandSuggestion(suggestion.Range.Start, suggestion.Text, suggestion.Tooltip?.Value))];
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "An exception occurred while suggesting completions of {Input} to {Source}", input, source);
            return [];
        }
    }

    public async ValueTask CopyToAsync(ICommandNode commandNode, ICommandSource commandSource, CancellationToken cancellationToken = default)
    {
        if (commandNode is not RootCommandNode destinationRoot)
            throw new ArgumentException(@"Command node must be a root node", nameof(commandNode));

        foreach (var node in _dispatcher.Root.Children)
        {
            if (!await node.CanUseAsync(commandSource, cancellationToken))
                continue;

            destinationRoot.RemoveChild(node.Name);
            destinationRoot.AddChild(node);
        }
    }

    [Subscribe]
    public void OnPluginUnloading(PluginUnloadingEvent @event)
    {
        lock (this)
        {
            var assembly = @event.Plugin.GetType().Assembly;

            ClearByAssembly(assembly);
            RemoveUnusableNodes(_dispatcher.Root, assembly);
        }
    }

    // Removes a command that has nothing left to run after its plugin's handlers are gone. When the plugin loads again, it registers the
    // command as new, with its suggestions. Otherwise the new command would be merged into what is left of the old one. A command that stays
    // loses its redirect to such a command. The redirect leads to nothing that can run, and it would keep the command with any code of the
    // plugin that is left on it.
    private static void RemoveUnusableNodes(CommandNode root, Assembly assembly)
    {
        foreach (var node in FindReachable(root, []))
        {
            foreach (var child in node.Children)
            {
                if (!IsUsable(child, assembly, []))
                    node.RemoveChild(child.Name);
            }

            if (node.RedirectTarget is { } target && !IsUsable(target, assembly, []))
                node.RedirectTarget = null;
        }
    }

    // A redirect can lead to a node that is not in the tree, such as a subcommand of a command that was removed
    private static IEnumerable<CommandNode> FindReachable(CommandNode node, HashSet<CommandNode> visited)
    {
        if (!visited.Add(node))
            yield break;

        yield return node;

        foreach (var child in node.RedirectTarget is { } target ? node.Children.Append(target) : node.Children)
        {
            foreach (var reachable in FindReachable(child, visited))
                yield return reachable;
        }
    }

    // Redirects can lead back to a node that was visited before
    private static bool IsUsable(CommandNode node, Assembly assembly, HashSet<CommandNode> visited)
    {
        if (!visited.Add(node) || HasCodeFromAssembly(node, assembly))
            return false;

        return node.Executor is not null || node.Children.Any(child => IsUsable(child, assembly, visited)) || (node.RedirectTarget is { } target && IsUsable(target, assembly, visited));
    }

    private void ClearByAssembly(Assembly assembly)
    {
        foreach (var node in FindReachable(_dispatcher.Root, []))
        {
            if (node.Executor is not null)
            {
                foreach (var invocation in node.Executor.GetInvocationList().Cast<CommandExecutor>())
                {
                    Delegate command = invocation.Target?.GetFieldValue("command") switch
                    {
                        CommandExecutorSync value => value,
                        CommandExecutor value => value,
                        _ => invocation
                    };

                    if (!IsFromAssembly(command, assembly))
                        continue;

                    node.Executor -= invocation;
                }
            }

            if (node is ArgumentCommandNode { CustomSuggestions: not null } argumentCommandNode)
            {
                foreach (var invocation in argumentCommandNode.CustomSuggestions.GetInvocationList().Cast<SuggestionProvider>())
                {
                    Delegate provider = invocation.Target?.GetFieldValue("provider") switch
                    {
                        SuggestionProviderSync value => value,
                        SuggestionProvider value => value,
                        _ => invocation
                    };

                    if (!IsFromAssembly(provider, assembly))
                        continue;

                    argumentCommandNode.CustomSuggestions -= invocation;
                }
            }
        }
    }

    // A command can't stay without this code. Without its requirement, for example, every player could use it.
    private static bool HasCodeFromAssembly(CommandNode node, Assembly assembly)
    {
        if (node.Requirement is { } requirement && IsFromAssembly(requirement, assembly))
            return true;

        if (node is ArgumentCommandNode argument && argument.Type.GetType().Assembly == assembly)
            return true;

        return node.RedirectModifier is { } modifier && IsFromAssembly(modifier.Target?.GetFieldValue("modifier") as SingleRedirectModifier ?? (Delegate)modifier, assembly);
    }

    // A static method has no target, so its declaring type shows which assembly it comes from. The same is true for a lambda's closure.
    private static bool IsFromAssembly(Delegate value, Assembly assembly)
    {
        return value.Target?.GetType().Assembly == assembly || value.Method.DeclaringType?.Assembly == assembly;
    }

    private record CommandSuggestion(int Start, string Text, string? Tooltip) : ICommandSuggestion;
}
