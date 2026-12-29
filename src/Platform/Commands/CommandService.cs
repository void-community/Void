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

            ParseResults results;

            try
            {
                results = await _dispatcher.ParseAsync(new StringReader(command), source, cancellationToken);
            }
            // The requirement of the command failed
            catch (Exception exception) when (exception is not CommandSyntaxException && (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
            {
                logger.LogError(exception, "An exception occurred while parsing command {Command} from {Source}", command, source);
                return CommandExecutionResult.Exception;
            }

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
        catch (CommandSyntaxException)
        {
            // The command can't read the unfinished input, or its requirement tells the source why it can't use the command
            return [];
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
            try
            {
                if (!await node.CanUseAsync(commandSource, cancellationToken))
                    continue;
            }
            catch (CommandSyntaxException)
            {
                // The requirement tells the source why it can't use the command, which matters once the source runs it
                continue;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(exception, "{Source} can't use command {Command} because its requirement failed", commandSource, node.Name);
                continue;
            }

            destinationRoot.RemoveChild(node.Name);
            destinationRoot.AddChild(node);
        }
    }

    [Subscribe]
    public void OnPluginUnloading(PluginUnloadingEvent @event)
    {
        lock (this)
        {
            ClearByAssembly(@event.Plugin.GetType().Assembly);
            RemoveUnusableNodes(_dispatcher.Root);
        }
    }

    // Removes a command that has nothing left to run after its plugin's handlers are gone. When the plugin loads again, it registers the
    // command as new, with its suggestions. Otherwise the new command would be merged into what is left of the old one.
    private static bool RemoveUnusableNodes(CommandNode node)
    {
        foreach (var child in node.Children.ToArray())
        {
            if (!RemoveUnusableNodes(child))
                node.RemoveChild(child.Name);
        }

        return node.Executor is not null || node.RedirectTarget is not null || node.Children.Any();
    }

    private void ClearByAssembly(Assembly assembly)
    {
        foreach (var node in _dispatcher.All())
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

    // A static method has no target, so its declaring type shows which assembly it comes from. The same is true for a lambda's closure.
    private static bool IsFromAssembly(Delegate value, Assembly assembly)
    {
        return value.Target?.GetType().Assembly == assembly || value.Method.DeclaringType?.Assembly == assembly;
    }

    private record CommandSuggestion(int Start, string Text, string? Tooltip) : ICommandSuggestion;
}
