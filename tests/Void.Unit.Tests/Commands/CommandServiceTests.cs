using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Commands.Brigadier;
using Void.Minecraft.Commands.Brigadier.ArgumentTypes;
using Void.Minecraft.Commands.Brigadier.Builder;
using Void.Minecraft.Commands.Brigadier.Context;
using Void.Minecraft.Commands.Brigadier.Extensions;
using Void.Minecraft.Commands.Brigadier.Suggestion;
using Void.Minecraft.Commands.Brigadier.Tree.Nodes;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Commands;
using Void.Proxy.Events;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Commands;

public class CommandServiceTests
{
    // A compiled expression belongs to no assembly, and so not to the plugin
    private static readonly CommandExecutorSync ExecutorOfTheProxy = Expression.Lambda<CommandExecutorSync>(Expression.Constant(0), Expression.Parameter(typeof(CommandContext))).Compile();

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public async Task RunsEveryExecutionWithoutCriticalLogs(int callers)
    {
        // A command that returns at once often finishes before ExecuteAsync returns, from one player or many at once (issue #1598).
        const int executions = 2_000;

        var logger = new CapturingLogger();
        var commands = new CommandService(logger, new EventService(NullLogger<EventService>.Instance, new Container()), StandIn.Create<IHostApplicationLifetime>((_, _) => null));
        var executed = 0;
        var allExecuted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        commands.Register(builder => builder
            .Literal("ping")
            .Executes(_ =>
            {
                if (Interlocked.Increment(ref executed) is executions)
                    allExecuted.SetResult();

                return 0;
            }));

        var options = new ParallelOptions { MaxDegreeOfParallelism = callers, CancellationToken = TestContext.Current.CancellationToken };

        await Parallel.ForAsync(0, executions, options, async (_, cancellationToken) =>
        {
            var result = await commands.ExecuteAsync(new CommandSource(), "ping", cancellationToken);
            Assert.Equal(CommandExecutionResult.Executed, result);
        });

        await allExecuted.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Empty(logger.Critical);
    }

    [Theory]
    [InlineData(true, true, LogLevel.Debug)] // Such as a move to another server, which the stopping proxy cancels
    [InlineData(true, false, LogLevel.Critical)] // Such as a web request that timed out
    [InlineData(false, true, LogLevel.Critical)]
    public async Task CommandThatTheStoppingProxyCancelsIsNotLoggedAsAFailure(bool isCanceled, bool isStopping, LogLevel level)
    {
        Exception exception = isCanceled ? new OperationCanceledException() : new InvalidOperationException();
        var logger = new CapturingLogger();
        var lifetime = StandIn.Create<IHostApplicationLifetime>((method, _) => method.Name is "get_ApplicationStopping" ? new CancellationToken(isStopping) : null);
        var commands = new CommandService(logger, new EventService(NullLogger<EventService>.Instance, new Container()), lifetime);

        commands.Register(builder => builder.Literal("fail").Executes(_ => throw exception));
        await commands.ExecuteAsync(new CommandSource(), "fail", TestContext.Current.CancellationToken);

        Assert.Equal(level, await logger.FirstLevel.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("server", Side.Client, CommandExecutionResult.Executed)]
    [InlineData("/server", Side.Client, CommandExecutionResult.Forwarded)] // The player typed //server, which is a command of its server
    [InlineData("/wand", Side.Client, CommandExecutionResult.Executed)] // The player typed //wand
    [InlineData("/server", Side.Server, CommandExecutionResult.Forwarded)]
    [InlineData("server", Side.Proxy, CommandExecutionResult.Executed)]
    [InlineData("/server", Side.Proxy, CommandExecutionResult.Executed)]
    [InlineData("//wand", Side.Proxy, CommandExecutionResult.Executed)]
    [InlineData("/wand", Side.Proxy, CommandExecutionResult.Forwarded)] // The same as "wand", which is not a command of the proxy
    public async Task CommandThatStartsWithASlashIsAnotherOneUnlessTheProxyRunsIt(string command, Side origin, CommandExecutionResult expected)
    {
        var commands = new CommandService(NullLogger<ICommandService>.Instance, new EventService(NullLogger<EventService>.Instance, new Container()), StandIn.Create<IHostApplicationLifetime>((_, _) => null));
        var services = StandIn.Create<IServiceProvider>((_, _) => NullLoggerFactory.Instance);
        var context = StandIn.Create<IPlayerContext>((_, _) => services);
        var player = StandIn.Create<IPlayer>((_, _) => context);

        commands.Register(builder => builder.Literal("server").Executes(_ => 0));
        commands.Register(builder => builder.Literal("/wand").Executes(_ => 0));

        Assert.Equal(expected, await commands.ExecuteAsync(player, command, origin, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CopiesCommandsWhilePluginsRegisterAndRemoveThem()
    {
        // When a player joins a server, the proxy's commands are copied into the server's. At the same time, plugins that load or unload
        // change the proxy's commands.
        var commands = new CommandService(NullLogger<ICommandService>.Instance, new EventService(NullLogger<EventService>.Instance, new Container()), StandIn.Create<IHostApplicationLifetime>((_, _) => null));
        var source = new CommandSource();
        using var changing = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var change = Task.Run(() =>
        {
            for (var index = 0; !changing.IsCancellationRequested; index++)
            {
                var name = $"command{index % 64}";

                commands.Register(builder => builder.Literal(name).Executes(_ => 0));
                ((CommandDispatcher)commands.Dispatcher).Root.RemoveChild(name);
            }
        }, TestContext.Current.CancellationToken);

        try
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                for (var copy = 0; copy < 20_000; copy++)
                    await commands.CopyToAsync(new RootCommandNode(), source, TestContext.Current.CancellationToken);
            }, TestContext.Current.CancellationToken)));
        }
        finally
        {
            await changing.CancelAsync();
            await change;
        }
    }

    [Fact]
    public async Task SuggestsWhileAPluginTakesItsSuggestionsAway()
    {
        SuggestionProvider suggestRed = (context, builder, cancellationToken) => ValueTask.FromResult(builder.Suggest("red").Build());
        var argument = Assert.IsType<ArgumentCommandNode>(RequiredArgumentBuilder.Create("enabled", BoolArgumentType.Bool()).Build());
        var dispatcher = new CommandDispatcher();
        dispatcher.Root.AddChild(argument);

        using var changing = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var change = Task.Run(() =>
        {
            while (!changing.IsCancellationRequested)
            {
                argument.CustomSuggestions = suggestRed;
                argument.CustomSuggestions = null;
            }
        }, TestContext.Current.CancellationToken);

        try
        {
            for (var press = 0; press < 20_000; press++)
                await dispatcher.SuggestAsync("", new CommandSource(), TestContext.Current.CancellationToken);
        }
        finally
        {
            await changing.CancelAsync();
            await change;
        }

        Assert.Equal(["false", "true"], await SuggestAsync());

        argument.CustomSuggestions = suggestRed;
        Assert.Equal(["red"], await SuggestAsync());

        async Task<string[]> SuggestAsync()
        {
            var suggestions = await dispatcher.SuggestAsync("", new CommandSource(), TestContext.Current.CancellationToken);
            return [.. suggestions.All.Select(suggestion => suggestion.Text)];
        }
    }

    [Fact]
    public async Task ParsesWhileARedirectIsTakenAway()
    {
        await ReadWhileARedirectIsTakenAwayAsync(20_000, async dispatcher => await dispatcher.ParseAsync(new StringReader("dye fast"), new CommandSource(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ShowsUsageWhileARedirectIsTakenAway()
    {
        // The reads that this test guards against came right after one another, so it takes many more tries to get between them
        await ReadWhileARedirectIsTakenAwayAsync(1_000_000, async dispatcher =>
        {
            await dispatcher.GetSmartUsageAsync(dispatcher.Root, new CommandSource(), TestContext.Current.CancellationToken);
            await dispatcher.GetAllUsageAsync(dispatcher.Root, new CommandSource(), restricted: false, TestContext.Current.CancellationToken);
        });
    }

    [Fact]
    public async Task SuggestsWhatACommandSuggests()
    {
        var commands = CreateCommand(new CapturingLogger(), (context, builder, cancellationToken) => ValueTask.FromResult(builder.Suggest("red", new LiteralMessage("A color")).Build()));

        var suggestion = Assert.Single(await commands.SuggestAsync("", new CommandSource(), TestContext.Current.CancellationToken));

        Assert.Equal((0, "red", "A color"), (suggestion.Start, suggestion.Text, suggestion.Tooltip));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)] // Such as a web request that timed out
    [InlineData(false, true)]
    public async Task SuggestsNothingWhenACommandFailsToSuggest(bool isCanceled, bool isRequestCanceled)
    {
        Exception exception = isCanceled ? new OperationCanceledException() : new InvalidOperationException();
        var logger = new CapturingLogger();
        var commands = CreateCommand(logger, (context, builder, cancellationToken) => throw exception);

        Assert.Empty(await commands.SuggestAsync("", new CommandSource(), new CancellationToken(isRequestCanceled)));
        Assert.Equal(LogLevel.Error, await logger.FirstLevel.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SuggestsNothingWhenATooltipFails()
    {
        var tooltip = StandIn.Create<IMessage>((_, _) => throw new InvalidOperationException());
        var logger = new CapturingLogger();
        var commands = CreateCommand(logger, (context, builder, cancellationToken) => ValueTask.FromResult(builder.Suggest("red", tooltip).Build()));

        Assert.Empty(await commands.SuggestAsync("", new CommandSource(), TestContext.Current.CancellationToken));
        Assert.Equal(LogLevel.Error, await logger.FirstLevel.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CancelsSuggestionsWithoutLoggingAFailure()
    {
        var logger = new CapturingLogger();
        var commands = CreateCommand(logger, (context, builder, cancellationToken) => throw new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await commands.SuggestAsync("", new CommandSource(), new CancellationToken(canceled: true)));
        Assert.False(logger.FirstLevel.Task.IsCompleted);
    }

    [Fact]
    public void RedirectsThatLeadToNothingAreRemovedWithTheirCommand()
    {
        var root = UnloadPlugin((commands, root) =>
        {
            commands.Register(builder => builder.Literal("paint").Then(builder => builder.Argument("layers", Arguments.Integer()).Executes(_ => 0)));
            commands.Register(builder => builder.Literal("dye").Redirect(root.GetChild("paint")));
            commands.Register(builder => builder.Literal("tint").Redirect(root.GetChild("paint").GetChild("layers")));
            commands.Register(builder => builder.Literal("color").Then(builder => builder.Literal("all").Redirect(root.GetChild("dye"))));

            // Two redirects that lead to each other, and one to all commands
            commands.Register(builder => builder.Literal("again").Redirect(root.GetChild("color")));
            root.GetChild("color").AddChild(new LiteralCommandNode("loop", null, null, root.GetChild("again"), null, false));
            commands.Register(builder => builder.Literal("run").Redirect(root));
        });

        Assert.Empty(root.Children);
    }

    [Fact]
    public void CommandsWithCodeOfThePluginAreRemoved()
    {
        var root = UnloadPlugin((commands, root) =>
        {
            RegisterCommandOfTheProxy(commands);
            commands.Register(builder => builder.Literal("allowed").Requires((_, _) => ValueTask.FromResult(true)).Redirect(root.GetChild("stays")));
            commands.Register(builder => builder.Literal("single").Redirect(root.GetChild("stays"), context => context.Source));
            commands.Register(builder => builder.Literal("fork").Fork(root.GetChild("stays"), context => [context.Source]));
            commands.Register(builder => builder.Literal("allowed-all").Requires((_, _) => ValueTask.FromResult(true)).Then(builder => builder.Literal("run").Redirect(root)));
            commands.Register(builder => builder.Literal("allowed-shared").Requires((_, _) => ValueTask.FromResult(true)).Executes(_ => 0));
            commands.Register(builder => builder.Literal("allowed-shared").Executes(ExecutorOfTheProxy));
            commands.Register(builder => builder.Literal("typed").Then(builder => builder.Argument("value", new ArgumentTypeOfThePlugin()).Redirect(root)));
        });

        Assert.Equal("stays", Assert.Single(root.Children).Name);
    }

    [Fact]
    public void SubcommandsAreRemovedFromCommandsThatStay()
    {
        var root = UnloadPlugin((commands, root) =>
        {
            RegisterCommandOfTheProxy(commands);
            commands.Register(builder => builder.Literal("stays").Then(builder => builder.Literal("more").Executes(_ => 0)));
        });

        Assert.Equal("layers", Assert.Single(root.GetChild("stays").Children).Name);
    }

    [Fact]
    public void RedirectsToCommandsThatStayAreKept()
    {
        var root = UnloadPlugin((commands, root) =>
        {
            RegisterCommandOfTheProxy(commands);
            commands.Register(builder => builder.Literal("alias").Redirect(root.GetChild("stays")));
            commands.Register(builder => builder.Literal("run").Redirect(root));
        });

        Assert.Equal(["stays", "alias", "run"], root.Children.Select(child => child.Name));
        Assert.Same(root.GetChild("stays"), root.GetChild("alias").RedirectTarget);
    }

    [Fact]
    public void CommandsThatOnlyARedirectLeadsToAreCleared()
    {
        // Such as a subcommand that another plugin added to a command that was removed
        var paint = LiteralArgumentBuilder.Create("paint").Executes(ExecutorOfTheProxy).Then(LiteralArgumentBuilder.Create("more").Executes(_ => 0)).Build();

        var root = UnloadPlugin((commands, root) =>
        {
            commands.Register(builder => builder.Literal("alias").Redirect(paint));
            commands.Register(builder => builder.Literal("dye").Redirect(LiteralArgumentBuilder.Create("color").Executes(_ => 0).Build()));
        });

        Assert.Same(paint, Assert.Single(root.Children).RedirectTarget);
        Assert.Empty(paint.Children);
    }

    [Fact]
    public void RedirectsToRemovedCommandsAreTakenFromCommandsThatStay()
    {
        var root = UnloadPlugin((commands, root) =>
        {
            commands.Register(builder => builder.Literal("paint").Requires((_, _) => ValueTask.FromResult(true)).Executes(_ => 0));
            commands.Register(builder => builder.Literal("stays").Executes(ExecutorOfTheProxy).Redirect(root.GetChild("paint")));
        });

        // The command still has its own handler, so it stays. Its redirect would keep the removed command, and with it the plugin.
        Assert.Null(root.GetChild("stays").RedirectTarget);
        Assert.Single(root.Children);
    }

    [Fact]
    public void RedirectToACommandThatOnlyLostItsHandlerIsTaken()
    {
        var root = UnloadPlugin((commands, root) =>
        {
            commands.Register(builder => builder.Literal("paint").Executes(_ => 0));
            commands.Register(builder => builder.Literal("stays").Executes(ExecutorOfTheProxy).Redirect(root.GetChild("paint")));
        });

        // Nothing of the plugin is left on the removed command, but it can't run any more
        Assert.Null(root.GetChild("stays").RedirectTarget);
        Assert.Single(root.Children);
    }

    [Fact]
    public void RedirectIsTakenFromACommandThatStaysForItsSubcommand()
    {
        var root = UnloadPlugin((commands, root) =>
        {
            commands.Register(builder => builder.Literal("paint").Requires((_, _) => ValueTask.FromResult(true)).Executes(_ => 0));

            var stays = new LiteralCommandNode("stays", null, null, root.GetChild("paint"), null, false);
            stays.AddChild(LiteralArgumentBuilder.Create("more").Executes(ExecutorOfTheProxy).Build());
            root.AddChild(stays);
        });

        Assert.Null(root.GetChild("stays").RedirectTarget);
        Assert.Equal("more", Assert.Single(root.GetChild("stays").Children).Name);
    }

    [Fact]
    public void RedirectIsTakenFromASubcommand()
    {
        var root = UnloadPlugin((commands, root) =>
        {
            commands.Register(builder => builder.Literal("paint").Requires((_, _) => ValueTask.FromResult(true)).Executes(_ => 0));
            commands.Register(builder => builder.Literal("stays").Then(builder => builder.Literal("sub").Executes(ExecutorOfTheProxy).Redirect(root.GetChild("paint"))));
        });

        Assert.Null(root.GetChild("stays").GetChild("sub").RedirectTarget);
    }

    /// <summary>Reads the commands again and again, while the redirect of one of them is set and taken away as by a plugin that unloads.</summary>
    private static async Task ReadWhileARedirectIsTakenAwayAsync(int times, Func<CommandDispatcher, ValueTask> readAsync)
    {
        var paint = LiteralArgumentBuilder.Create("paint").Then(LiteralArgumentBuilder.Create("fast").Executes(ExecutorOfTheProxy)).Build();
        var dye = LiteralArgumentBuilder.Create("dye").Build();
        var dispatcher = new CommandDispatcher();
        dispatcher.Root.AddChild(dye);

        using var changing = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var change = Task.Run(() =>
        {
            while (!changing.IsCancellationRequested)
            {
                dye.RedirectTarget = paint;
                dye.RedirectTarget = null;
            }
        }, TestContext.Current.CancellationToken);

        try
        {
            for (var read = 0; read < times; read++)
                await readAsync(dispatcher);
        }
        finally
        {
            await changing.CancelAsync();
            await change;
        }
    }

    private static CommandService CreateCommand(CapturingLogger logger, SuggestionProvider suggestions)
    {
        var commands = new CommandService(logger, new EventService(NullLogger<EventService>.Instance, new Container()), StandIn.Create<IHostApplicationLifetime>((_, _) => null));
        ((CommandDispatcher)commands.Dispatcher).Root.AddChild(RequiredArgumentBuilder.Create("color", BoolArgumentType.Bool()).Suggests(suggestions).Build());

        return commands;
    }

    /// <summary>Unloads a plugin of this assembly after its commands were registered.</summary>
    private static RootCommandNode UnloadPlugin(Action<ICommandService, RootCommandNode> register)
    {
        var commands = new CommandService(NullLogger<ICommandService>.Instance, new EventService(NullLogger<EventService>.Instance, new Container()), StandIn.Create<IHostApplicationLifetime>((_, _) => null));
        var root = ((CommandDispatcher)commands.Dispatcher).Root;

        register(commands, root);
        commands.OnPluginUnloading(new PluginUnloadingEvent(new TestPlugin()));

        return root;
    }

    private static void RegisterCommandOfTheProxy(ICommandService commands)
    {
        commands.Register(builder => builder.Literal("stays").Then(builder => builder.Argument("layers", Arguments.Integer()).Executes(ExecutorOfTheProxy)));
    }

    private sealed class ArgumentTypeOfThePlugin : IArgumentType
    {
        public IEnumerable<string> Examples => [];

        public IArgumentValue Parse(StringReader reader) => throw new NotSupportedException();
    }

    private sealed class TestPlugin : IPlugin
    {
        public string Name => nameof(TestPlugin);
    }

    private sealed class CommandSource : ICommandSource
    {
        public ValueTask SendMessageAsync(string message, CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CapturingLogger : ILogger<ICommandService>
    {
        public ConcurrentQueue<string> Critical { get; } = new();

        public TaskCompletionSource<LogLevel> FirstLevel { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel is LogLevel.Critical)
                Critical.Enqueue(formatter(state, exception));

            FirstLevel.TrySetResult(logLevel);
        }
    }
}
