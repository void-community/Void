using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api.Events.Links;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Events.Proxy;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Servers;
using Void.Proxy.Api.Settings;
using Void.Proxy.Events;
using Void.Proxy.Players;
using Xunit;

namespace Void.Unit.Tests.Players;

public class PlayerServiceDisconnectTests
{
    [Fact]
    public async Task PlayerWhoLeavesWhileMovingIsDisconnectedOnce()
    {
        // Issue #1595: the backend stopped, and the player quit while the proxy moved it to another server.
        var test = await Proxy.JoinAsync();
        test.Reconnect = () =>
        {
            test.ChannelAlive = false;
            return ValueTask.FromException<ConnectionResult>(new StreamClosedException());
        };

        await test.Service.OnLinkStopped(test.LinkStopped(LinkStopReason.ServerDisconnected), CancellationToken.None);

        Assert.Same(test.Player, Assert.Single(test.Disconnections).Player);
        Assert.Empty(test.Service.All);
        Assert.Empty(test.Kicks);

        await test.Service.OnLinkStopped(test.LinkStopped(LinkStopReason.PlayerDisconnected), CancellationToken.None);
        Assert.Single(test.Disconnections);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlayerStillConnectedAfterAFailedMoveIsKicked(bool canceled)
    {
        var test = await Proxy.JoinAsync();
        test.Reconnect = () => ValueTask.FromException<ConnectionResult>(canceled ? new OperationCanceledException() : new InvalidOperationException("synthetic failure"));

        await test.Service.OnLinkStopped(test.LinkStopped(LinkStopReason.ServerDisconnected), CancellationToken.None);

        Assert.Single(test.Kicks);
        Assert.Same(test.Player, Assert.Single(test.Disconnections).Player);
        Assert.Empty(test.Service.All);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstConnectionThatFailsDoesNotKeepThePlayer(bool hasChannel)
    {
        var test = await Proxy.JoinAsync(hasChannel, () => ValueTask.FromException<ConnectionResult>(new StreamClosedException()), channelAlive: false);

        Assert.Same(test.Player, Assert.Single(test.Disconnections).Player);
        Assert.Empty(test.Service.All);
        Assert.Empty(test.Kicks);
    }

    [Fact]
    public async Task KickedPlayerThatIsStillJoiningIsReadUntilItLeaves()
    {
        // Closing a connection the player still sends to resets it, which the player may show instead of the reason it was kicked for.
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        using var game = new TcpClient();
        await game.ConnectAsync((IPEndPoint)listener.LocalEndpoint, cancellationToken);

        var test = await Proxy.JoinAsync(client: await listener.AcceptTcpClientAsync(cancellationToken));
        test.KickTimeout = 10_000;

        var kick = test.Service.KickPlayerAsync(test.Player, "Server is full", cancellationToken).AsTask();
        await game.GetStream().WriteAsync(new byte[64], cancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);

        Assert.False(kick.IsCompleted);

        game.Close();
        await kick.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        Assert.Same(test.Player, Assert.Single(test.Disconnections).Player);
    }

    [Fact]
    public async Task KickedPlayerThatSentNothingYetIsDisconnectedAtOnce()
    {
        var test = await Proxy.JoinAsync(hasChannel: false);

        await test.Service.KickPlayerAsync(test.Player, "Proxy is shutting down", TestContext.Current.CancellationToken);

        Assert.Same(test.Player, Assert.Single(test.Disconnections).Player);
        Assert.Empty(test.Kicks);
        Assert.Empty(test.Service.All);
        Assert.Null(test.Client.Client);
    }

    [Fact]
    public async Task KickedPlayerWhoseConnectionClosedStillRaisesTheKick()
    {
        var test = await Proxy.JoinAsync(channelAlive: false);

        await test.Service.KickPlayerAsync(test.Player, "Proxy is shutting down", TestContext.Current.CancellationToken);

        Assert.Single(test.Kicks);
        Assert.Same(test.Player, Assert.Single(test.Disconnections).Player);
    }

    [Fact]
    public async Task KickWaitsUntilTheServicesOfThePlayerAreDisposed()
    {
        var test = await Proxy.JoinAsync(hasChannel: false);
        var disposal = new TaskCompletionSource();
        test.ScopeDisposal = disposal.Task;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var kick = test.Service.KickPlayerAsync(test.Player, "Proxy is shutting down", cancellation.Token).AsTask();
        await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);

        Assert.False(kick.IsCompleted);

        // The player has left by now, so its services are disposed even if the kick is cancelled
        await cancellation.CancelAsync();

        disposal.SetResult();
        await kick.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ShutdownEndsTheMoveQuietly()
    {
        var test = await Proxy.JoinAsync();
        using var shutdown = new CancellationTokenSource();
        test.Reconnect = () =>
        {
            shutdown.Cancel();
            return ValueTask.FromException<ConnectionResult>(new OperationCanceledException(shutdown.Token));
        };

        await test.Service.OnLinkStopped(test.LinkStopped(LinkStopReason.ServerDisconnected), shutdown.Token);
        Assert.Empty(test.Disconnections);
    }

    [Fact]
    public async Task ShutdownDoesNotCancelTheDisconnectEvent()
    {
        var test = await Proxy.JoinAsync();

        await test.Service.OnLinkStopped(test.LinkStopped(LinkStopReason.PlayerDisconnected), new CancellationToken(canceled: true));

        Assert.Single(test.Disconnections);
        Assert.False(test.LastEventToken.IsCancellationRequested);
    }

    [Fact]
    public async Task ShutdownDoesNotCancelTheDisconnectEventOfAFailedMove()
    {
        var test = await Proxy.JoinAsync();
        test.Reconnect = () =>
        {
            test.ChannelAlive = false;
            return ValueTask.FromException<ConnectionResult>(new StreamClosedException());
        };

        await test.Service.OnLinkStopped(test.LinkStopped(LinkStopReason.ServerDisconnected), new CancellationToken(canceled: true));

        Assert.Single(test.Disconnections);
        Assert.False(test.LastEventToken.IsCancellationRequested);
    }

    [Fact]
    public async Task ShutdownDoesNotCancelTheDisconnectEventOfAFailedFirstConnection()
    {
        var test = await Proxy.JoinAsync(hasChannel: false);
        await test.Service.KickPlayerAsync(test.Player, "Bye", TestContext.Current.CancellationToken);

        using var next = new TcpClient();
        test.FirstConnection = () => ValueTask.FromException<ConnectionResult>(new StreamClosedException());
        await test.Service.AcceptPlayerAsync(next, new CancellationToken(canceled: true));

        Assert.Equal(2, test.Disconnections.Count());
        Assert.False(test.LastEventToken.IsCancellationRequested);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CanceledKickDoesNotCancelTheDisconnectEvent(bool hasChannel)
    {
        var test = await Proxy.JoinAsync(hasChannel);

        await test.Service.KickPlayerAsync(test.Player, "Bye", new CancellationToken(canceled: true));

        Assert.Single(test.Disconnections);
        Assert.False(test.LastEventToken.IsCancellationRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppedProxyWaitsUntilPluginsAreDoneWithItsPlayers(bool savesInAService)
    {
        var test = await Proxy.JoinAsync();
        test.KickTimeout = 30_000;
        var saving = new TaskCompletionSource();

        // A plugin saves a player when it hears that it left, or when its service for the player is disposed
        if (savesInAService)
            test.ScopeDisposal = saving.Task;
        else
            test.Saving = saving.Task;

        // The link of a kicked player can stop a moment after the proxy
        var stopped = test.StopAsync();
        var left = test.Service.OnLinkStopped(test.LinkStopped(LinkStopReason.PlayerDisconnected), TestContext.Current.CancellationToken).AsTask();
        await Task.WhenAny(stopped, Task.Delay(100, TestContext.Current.CancellationToken));
        Assert.False(stopped.IsCompleted);

        saving.SetResult();
        await left;
        await stopped.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(test.LastEventToken.IsCancellationRequested);
    }

    [Fact]
    public async Task StoppedProxyDoesNotWaitForeverForPlugins()
    {
        var test = await Proxy.JoinAsync();
        test.KickTimeout = 100;
        test.Saving = new TaskCompletionSource().Task;

        var left = test.Service.OnLinkStopped(test.LinkStopped(LinkStopReason.PlayerDisconnected), TestContext.Current.CancellationToken).AsTask();
        await test.StopAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.False(left.IsCompleted);
        Assert.True(test.LastEventToken.IsCancellationRequested);
    }

    [Fact]
    public async Task CanceledStopDoesNotWaitForPlugins()
    {
        var test = await Proxy.JoinAsync();
        test.KickTimeout = 30_000;
        test.Saving = new TaskCompletionSource().Task;

        var left = test.Service.OnLinkStopped(test.LinkStopped(LinkStopReason.PlayerDisconnected), TestContext.Current.CancellationToken).AsTask();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => test.Service.OnProxyStopped(new ProxyStoppedEvent(), new CancellationToken(canceled: true)).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.False(left.IsCompleted);
        Assert.True(test.LastEventToken.IsCancellationRequested);
    }

    [Fact]
    public async Task StoppedProxyDoesNotWaitForAPluginThatFailed()
    {
        var test = await Proxy.JoinAsync();
        test.KickTimeout = 30_000;
        test.Saving = Task.FromException(new InvalidOperationException("synthetic failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Service.OnLinkStopped(test.LinkStopped(LinkStopReason.PlayerDisconnected), TestContext.Current.CancellationToken).AsTask());

        await test.StopAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StoppedProxyDoesNotWaitForAPlayerThatConnectedAfterTheKicks()
    {
        var test = await Proxy.JoinAsync(hasChannel: false);
        test.KickTimeout = 30_000;
        await test.Service.KickPlayerAsync(test.Player, "Proxy is shutting down", TestContext.Current.CancellationToken);

        using var late = new TcpClient();
        test.FirstConnection = () => ValueTask.FromCanceled<ConnectionResult>(new CancellationToken(canceled: true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => test.Service.AcceptPlayerAsync(late, new CancellationToken(canceled: true)).AsTask());

        await test.StopAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Empty(test.Service.All);
    }

    [Fact]
    public async Task PlayerThatIsStillJoiningIsLeftToTheKickOfTheStop()
    {
        // The stop tells the player why it is kicked
        var test = await Proxy.JoinAsync();
        test.FirstConnection = () => ValueTask.FromCanceled<ConnectionResult>(new CancellationToken(canceled: true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => test.Service.AcceptPlayerAsync(test.Client, new CancellationToken(canceled: true)).AsTask());

        Assert.Empty(test.Kicks);
    }

    /// <summary>
    /// A player service with stand-ins for everything around it, and one player that has joined through it.
    /// </summary>
    private sealed class Proxy
    {
        private readonly List<object> _events = [];
        private INetworkChannel? _channel;

        private Proxy()
        {
            Player = StandIn.Create<IPlayer>(
                (method, _) => method.Name switch
                {
                    "get_Client" => Client,
                    "get_Context" => Context,
                    "get_Name" => "Steve",
                    _ => null
                }
            );

            Context = StandIn.Create<IPlayerContext>(
                (method, arguments) =>
                {
                    if (method.Name is "set_Channel")
                        _channel = (INetworkChannel?)arguments[0];

                    return method.Name switch
                    {
                        "get_Channel" => _channel,
                        "get_Player" => Player,
                        "get_Logger" => NullLogger.Instance,
                        _ => null
                    };
                }
            );

            var links = StandIn.Create<ILinkService>(
                (method, arguments) => method.Name is "ConnectAnywhereAsync"
                    ? arguments.Length is 2 ? FirstConnection() : Reconnect()
                    : null
            );

            var events = StandIn.Create<IEventService>(
                (method, arguments) =>
                {
                    switch (arguments[0])
                    {
                        case PlayerConnectingEvent:
                            return Activator.CreateInstance(method.ReturnType, Player);
                        case PlayerKickEvent kick:
                            // The player is told why it was kicked
                            _events.Add(kick);
                            return ValueTask.FromResult(true);
                        default:
                            _events.Add(arguments[0]!);
                            LastEventToken = arguments[1] is CancellationToken cancellationToken ? cancellationToken : default;
                            return new ValueTask(Saving);
                    }
                }
            );

            var settings = StandIn.Create<ISettings>((method, _) => method.Name is "get_KickTimeout" ? KickTimeout : null);
            var dependencies = StandIn.Create<IDependencyService>((method, arguments) => method.Name is nameof(IDependencyService.DisposePlayerScopeAsync) ? new ValueTask(ScopeDisposal.WaitAsync((CancellationToken)arguments![1]!)) : null);
            Service = new PlayerService(NullLogger<PlayerService>.Instance, dependencies, links, events, settings);
        }

        public PlayerService Service { get; }

        public IPlayer Player { get; }

        public IPlayerContext Context { get; }

        public TcpClient Client { get; private init; } = new();

        public int KickTimeout { get; set; }

        public Task ScopeDisposal { get; set; } = Task.CompletedTask;

        public bool ChannelAlive { get; set; } = true;

        public Func<ValueTask<ConnectionResult>> FirstConnection { get; set; } = () => ValueTask.FromResult(ConnectionResult.Connected);

        public Func<ValueTask<ConnectionResult>> Reconnect { get; set; } = () => ValueTask.FromResult(ConnectionResult.Connected);

        public IEnumerable<PlayerDisconnectedEvent> Disconnections => _events.OfType<PlayerDisconnectedEvent>();

        public IEnumerable<PlayerKickEvent> Kicks => _events.OfType<PlayerKickEvent>();

        public CancellationToken LastEventToken { get; private set; }

        /// <summary>
        /// What a plugin does for a player that left.
        /// </summary>
        public Task Saving { get; set; } = Task.CompletedTask;

        public static async Task<Proxy> JoinAsync(bool hasChannel = true, Func<ValueTask<ConnectionResult>>? firstConnection = null, bool channelAlive = true, TcpClient? client = null)
        {
            var proxy = new Proxy { ChannelAlive = channelAlive, Client = client ?? new TcpClient() };
            proxy.FirstConnection = firstConnection ?? proxy.FirstConnection;

            if (hasChannel)
                proxy.Context.Channel = proxy.CreateChannel();

            await proxy.Service.AcceptPlayerAsync(proxy.Client, TestContext.Current.CancellationToken);
            return proxy;
        }

        /// <summary>
        /// Raises the event of a stopped proxy, as the platform does before it unloads the plugins.
        /// </summary>
        public Task StopAsync()
        {
            var container = new Container();
            container.RegisterInstance(StandIn.Create<IDependencyService>((_, _) => null));

            var events = new EventService(NullLogger<EventService>.Instance, container);
            events.RegisterListeners(Service);

            return events.ThrowAsync<ProxyStoppedEvent>().AsTask();
        }

        public LinkStoppedEvent LinkStopped(LinkStopReason reason)
        {
            var server = StandIn.Create<IServer>((_, _) => null);
            var link = StandIn.Create<ILink>(
                (method, _) => method.Name switch
                {
                    "get_PlayerChannel" => _channel,
                    "get_Server" => server,
                    _ => null
                }
            );

            return new LinkStoppedEvent(link, Player, reason);
        }

        private INetworkChannel CreateChannel()
        {
            return StandIn.Create<INetworkChannel>(
                (method, _) =>
                {
                    if (method.Name is "Close")
                        ChannelAlive = false;

                    return method.Name is "get_IsAlive" ? ChannelAlive : null;
                }
            );
        }
    }

    /// <summary>
    /// Implements an interface by handing each call to a function, and answers default values for everything that function leaves out.
    /// </summary>
    public class StandIn : DispatchProxy
    {
        private Func<MethodInfo, object?[], object?> _handle = (_, _) => null;

        public static T Create<T>(Func<MethodInfo, object?[], object?> handle) where T : class
        {
            var standIn = DispatchProxy.Create<T, StandIn>();
            ((StandIn)(object)standIn)._handle = handle;
            return standIn;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);

            if (targetMethod.Name is nameof(Equals) && args is [var other])
                return ReferenceEquals(this, other);

            var returnType = targetMethod.ReturnType;
            return _handle(targetMethod, args ?? []) ?? (returnType.IsValueType && returnType != typeof(void) ? Activator.CreateInstance(returnType) : null);
        }
    }
}
