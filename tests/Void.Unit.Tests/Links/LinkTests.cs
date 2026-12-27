using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api.Events.Links;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Servers;
using Void.Proxy.Links;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Links;

// The links fill the thread pool for a while. Tests running in parallel would become slow and pass their timeouts.
[CollectionDefinition(DisableParallelization = true)]
public class LinkTestsCollection;

[Collection(typeof(LinkTestsCollection))]
public class LinkTests
{
    [Fact]
    public async Task LinkWhosePlayerLeavesAsItStartsStops()
    {
        // A player that asked for a server's status leaves as soon as it has the answer. That can be before its link has finished starting,
        // while the server still waits for more. With many such links, some players leave before their link starts reading the server.
        // Only a few run at a time, so that a link doesn't wait for the others.
        await Parallel.ForAsync(0, 50000, TestContext.Current.CancellationToken, async (_, cancellationToken) =>
        {
            var stopped = new TaskCompletionSource();
            var events = StandIn.Create<IEventService>((_, arguments) =>
            {
                if (arguments is [LinkStoppedEvent, ..])
                    stopped.TrySetResult();

                return null;
            });

            var link = new Link(StandIn.Create<IPlayer>((_, _) => null), StandIn.Create<IServer>((_, _) => null), Channel(left: true), Channel(left: false),
                NullLogger.Instance, events, CancellationToken.None);

            await link.StartAsync(cancellationToken);
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        });
    }

    [Fact]
    public async Task LinkThatNeverStopsIsCollected()
    {
        var reference = await StartLinkThatNeverStopsAsync();

        // The link can be collected once both directions wait for a message. The reference also sees a link that waits for a finalizer.
        var collected = SpinWait.SpinUntil(() =>
        {
            GC.Collect();
            return !reference.IsAlive;
        }, TimeSpan.FromSeconds(10));

        // A link that a finalizer waits for would keep the test process from exiting
        if (reference.Target is Link link)
            await link.StopAsync(CancellationToken.None);

        Assert.True(collected);

        static async Task<WeakReference> StartLinkThatNeverStopsAsync()
        {
            var link = new Link(StandIn.Create<IPlayer>((_, _) => null), StandIn.Create<IServer>((_, _) => null), Channel(left: false), Channel(left: false),
                NullLogger.Instance, StandIn.Create<IEventService>((_, _) => null), CancellationToken.None);

            await link.StartAsync(CancellationToken.None);
            return new WeakReference(link, trackResurrection: true);
        }
    }

    [Fact]
    public async Task ServerMessageAfterListenerFoundServerClosedIsStillRead()
    {
        // A server that kicks a player sends the reason and closes. A listener may still be answering something the server sent earlier,
        // such as a keep-alive that SlowJoin answers for the player. The answer finds the server closed. The kick that follows must still be
        // read from the connection.
        var keepAlive = StandIn.Create<INetworkMessage>((_, _) => null);
        var kick = StandIn.Create<INetworkMessage>((_, _) => null);
        var serverMessages = new Queue<INetworkMessage>([keepAlive, kick]);
        var written = new List<INetworkMessage>();
        var stopped = new TaskCompletionSource();

        var events = StandIn.Create<IEventService>((_, arguments) => arguments switch
        {
            [MessageReceivedEvent { Message: var message }, ..] when message == keepAlive => ValueTask.FromException<bool>(new StreamClosedException()),
            [LinkStoppedEvent, ..] => Stopped(),
            _ => null
        });

        var serverChannel = StandIn.Create<INetworkChannel>((method, _) => method.Name switch
        {
            "get_CanRead" or "get_CanWrite" => true,
            nameof(INetworkChannel.ReadMessageAsync) => serverMessages.TryDequeue(out var message) ? ValueTask.FromResult(message) : ValueTask.FromException<INetworkMessage>(new StreamClosedException()),
            _ => null
        });

        var playerChannel = StandIn.Create<INetworkChannel>((method, arguments) => method.Name switch
        {
            "get_CanRead" or "get_CanWrite" => true,
            nameof(INetworkChannel.ReadMessageAsync) => WaitForCancellationAsync(arguments.OfType<CancellationToken>().ToArray()),
            nameof(INetworkChannel.WriteMessageAsync) when arguments is [INetworkMessage message, ..] => Write(message),
            _ => null
        });

        var link = new Link(StandIn.Create<IPlayer>((_, _) => null), StandIn.Create<IServer>((_, _) => null), playerChannel, serverChannel, NullLogger.Instance, events,
            CancellationToken.None);

        await link.StartAsync(TestContext.Current.CancellationToken);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal([kick], written);

        ValueTask Write(INetworkMessage message)
        {
            lock (written)
                written.Add(message);

            return ValueTask.CompletedTask;
        }

        object? Stopped()
        {
            stopped.TrySetResult();
            return null;
        }
    }

    [Theory]
    [InlineData(false, typeof(StreamException), typeof(TaskCanceledException))]
    [InlineData(false, typeof(StreamException), typeof(InvalidOperationException))]
    [InlineData(false, typeof(InvalidDataException), typeof(TaskCanceledException))]
    [InlineData(false, typeof(InvalidDataException), typeof(InvalidOperationException))]
    [InlineData(false, null, typeof(TaskCanceledException))]
    [InlineData(false, null, typeof(InvalidOperationException))]
    [InlineData(true, null, typeof(TaskCanceledException))]
    [InlineData(true, null, typeof(InvalidOperationException))]
    public async Task LinkWhoseKickFailsStops(bool isPlayerReadable, Type? serverFailure, Type kickFailure)
    {
        // The player sent something that can't be read, or can't be written to the server, and left. The kick waits for the player until the
        // link cancels it, or fails by itself.
        var serverRead = new TaskCompletionSource();
        var kicked = new TaskCompletionSource();
        var stopped = new TaskCompletionSource();
        var raised = new ConcurrentQueue<Type>();
        var logged = new ConcurrentQueue<string>();

        var logger = StandIn.Create<ILogger>((_, arguments) =>
        {
            if (arguments is [LogLevel.Error, _, { } state, ..] && $"{state}".StartsWith("Kick of", StringComparison.Ordinal))
                logged.Enqueue($"{state}");

            return null;
        });

        var events = StandIn.Create<IEventService>((_, arguments) =>
        {
            if (arguments is [(LinkStoppingEvent or LinkStoppedEvent) and var @event, ..])
                raised.Enqueue(@event.GetType());

            if (arguments is [LinkStoppedEvent, ..])
                stopped.TrySetResult();

            return null;
        });

        var players = StandIn.Create<IPlayerService>((_, _) =>
        {
            kicked.TrySetResult();
            return ValueTask.FromException(CreateException(kickFailure));
        });

        var services = StandIn.Create<IServiceProvider>((_, _) => players);
        var context = StandIn.Create<IPlayerContext>((_, _) => services);
        var playerChannel = StandIn.Create<INetworkChannel>((method, _) => method.Name switch
        {
            "get_CanRead" or "get_CanWrite" => true,
            nameof(INetworkChannel.ReadMessageAsync) when isPlayerReadable => ValueTask.FromResult(StandIn.Create<INetworkMessage>((_, _) => null)),
            nameof(INetworkChannel.ReadMessageAsync) => FailAfter(serverRead.Task, typeof(InvalidDataException)),
            _ => null
        });

        // Once the player is being kicked, the server closes the connection, sends something unreadable too, or stays silent
        var serverChannel = StandIn.Create<INetworkChannel>((method, arguments) => method.Name switch
        {
            "get_CanRead" or "get_CanWrite" => true,
            nameof(INetworkChannel.ReadMessageAsync) => ReadServerAsync(arguments),
            nameof(INetworkChannel.WriteMessageAsync) => ValueTask.FromException(new InvalidDataException()),
            _ => null
        });

        var link = new Link(StandIn.Create<IPlayer>((_, _) => context), StandIn.Create<IServer>((_, _) => null), playerChannel, serverChannel, logger, events, CancellationToken.None);
        await link.StartAsync(TestContext.Current.CancellationToken);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal([typeof(LinkStoppingEvent), typeof(LinkStoppedEvent)], raised);
        Assert.Equal(serverFailure == typeof(InvalidDataException) ? 2 : 1, logged.Count);
        Assert.All(logged, message => Assert.Contains(kickFailure.Name, message));

        ValueTask<INetworkMessage> ReadServerAsync(object?[] arguments)
        {
            serverRead.TrySetResult();
            return serverFailure is null ? WaitForCancellationAsync(arguments.OfType<CancellationToken>().ToArray()) : FailAfter(kicked.Task, serverFailure);
        }

        static ValueTask<INetworkMessage> FailAfter(Task task, Type failure) => new(task.ContinueWith<INetworkMessage>(_ => throw CreateException(failure), TaskScheduler.Default));

        static Exception CreateException(Type type) => (Exception?)Activator.CreateInstance(type) ?? throw new ArgumentException(type.Name, nameof(type));
    }

    private static INetworkChannel Channel(bool left)
    {
        return StandIn.Create<INetworkChannel>((method, arguments) => method.Name switch
        {
            "get_CanRead" or "get_CanWrite" => true,
            nameof(INetworkChannel.ReadMessageAsync) when left => ValueTask.FromException<INetworkMessage>(new StreamException()),
            nameof(INetworkChannel.ReadMessageAsync) => WaitForCancellationAsync(arguments.OfType<CancellationToken>().ToArray()),
            _ => null
        });
    }

    private static ValueTask<INetworkMessage> WaitForCancellationAsync(CancellationToken[] cancellationTokens)
    {
        var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationTokens);
        return new ValueTask<INetworkMessage>(Task.Delay(Timeout.Infinite, cancellationTokenSource.Token).ContinueWith<INetworkMessage>(_ => throw new OperationCanceledException(), TaskScheduler.Default));
    }
}
