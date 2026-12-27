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
using Void.Minecraft.Commands.Brigadier.Extensions;
using Void.Minecraft.Commands.Brigadier.Tree.Nodes;
using Void.Proxy.Api.Commands;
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

    [Fact]
    public async Task CompletionThatFailsSuggestsNothing()
    {
        var logger = new CapturingLogger();
        var commands = new CommandService(logger, new EventService(NullLogger<EventService>.Instance, new Container()), StandIn.Create<IHostApplicationLifetime>((_, _) => null));

        commands.Register(builder => builder.Literal("fail").Then(builder => builder.Argument("value", Arguments.String()).Suggests((_, _) => throw new InvalidOperationException()).Executes(_ => 0)));

        Assert.Empty(await commands.SuggestAsync("fail ", new CommandSource(), TestContext.Current.CancellationToken));
        Assert.Equal(LogLevel.Error, await logger.FirstLevel.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        // Whoever cancels it hears of that
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await commands.SuggestAsync("fail ", new CommandSource(), new CancellationToken(canceled: true)));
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
