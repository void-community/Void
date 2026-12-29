using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Commands.Brigadier;
using Void.Minecraft.Commands.Brigadier.ArgumentTypes;
using Void.Minecraft.Commands.Brigadier.Builder;
using Void.Minecraft.Commands.Brigadier.Extensions;
using Void.Minecraft.Commands.Brigadier.Suggestion;
using Void.Minecraft.Commands.Brigadier.Tree.Nodes;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Commands;
using Void.Proxy.Events;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Commands;

public class CommandServiceTests
{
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
    public async Task SuggestsWhatACommandSuggests()
    {
        var commands = CreateCommand(new CapturingLogger(), (context, builder, cancellationToken) => ValueTask.FromResult(builder.Suggest("red", new LiteralMessage("A color")).Build()));

        var suggestion = Assert.Single(await commands.SuggestAsync("", new CommandSource(), TestContext.Current.CancellationToken));

        Assert.Equal((0, "red", "A color"), (suggestion.Start, suggestion.Text, suggestion.Tooltip));
    }

    [Fact]
    public async Task SuggestsATextOnceThatACommandSuggestsTwice()
    {
        var commands = CreateCommand(new CapturingLogger(), (context, builder, cancellationToken) => ValueTask.FromResult(builder.Suggest("red", new LiteralMessage("A color")).Suggest("red", new LiteralMessage("A team")).Suggest("blue").Build()));

        var suggestions = await commands.SuggestAsync("", new CommandSource(), TestContext.Current.CancellationToken);

        Assert.Equal(["blue", "red"], suggestions.Select(suggestion => suggestion.Text));
        Assert.True(suggestions.Single(suggestion => suggestion.Text is "red").Tooltip is "A color" or "A team");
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

    private static CommandService CreateCommand(CapturingLogger logger, SuggestionProvider suggestions)
    {
        var commands = new CommandService(logger, new EventService(NullLogger<EventService>.Instance, new Container()), StandIn.Create<IHostApplicationLifetime>((_, _) => null));
        ((CommandDispatcher)commands.Dispatcher).Root.AddChild(RequiredArgumentBuilder.Create("color", BoolArgumentType.Bool()).Suggests(suggestions).Build());

        return commands;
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
