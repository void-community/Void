using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api.Events.Links;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Servers;
using Void.Proxy.Api.Settings;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KickedPlayerIsReadUntilItLeaves(bool linked)
    {
        // Closing a connection the player still sends to resets it, which the player may show instead of the reason it was kicked for.
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        using var game = new TcpClient();
        await game.ConnectAsync((IPEndPoint)listener.LocalEndpoint, cancellationToken);

        var test = await Proxy.JoinAsync(client: await listener.AcceptTcpClientAsync(cancellationToken));
        test.KickTimeout = 10_000;
        test.Link = linked ? StandIn.Create<ILink>((method, _) => method.Name is "get_IsAlive" ? true : null) : null;

        var kick = test.Service.KickPlayerAsync(test.Player, "Server is full", cancellationToken).AsTask();
        await game.GetStream().WriteAsync(new byte[64], cancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);

        Assert.False(kick.IsCompleted);

        game.Close();
        await kick.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        // The link only goes on when the player is closed, so it passes on no message that begins to arrive after the kick
        Assert.Equal(["TryPause", "FlushAsync", "Close", "TryResume"], test.ChannelCalls);

        Assert.Same(test.Player, Assert.Single(test.Disconnections).Player);
    }

    [Fact]
    public async Task KickWaitsForThePluginsThatHandleTheDisconnect()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var test = await Proxy.JoinAsync();
        var handled = new TaskCompletionSource();
        test.DisconnectHandling = handled.Task;

        // The kick comes from an event of the link, so its token ends with the link
        using var link = new CancellationTokenSource();
        var linkStopped = Task.CompletedTask;
        test.Resumed = () => linkStopped = StopLinkAsync();

        var kick = test.Service.KickPlayerAsync(test.Player, "Server is full", link.Token).AsTask();
        await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);

        Assert.False(kick.IsCompleted);
        Assert.True(link.IsCancellationRequested);

        handled.SetResult();
        await kick.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        await linkStopped.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        Assert.Same(test.Player, Assert.Single(test.Disconnections).Player);

        async Task StopLinkAsync()
        {
            await link.CancelAsync();
            await test.Service.OnLinkStopped(test.LinkStopped(LinkStopReason.PlayerDisconnected), cancellationToken);
        }
    }

    [Theory]
    [InlineData(true, 100)]
    [InlineData(false, 10_000)]
    public async Task KickedPlayerThatStaysIsDisconnected(bool told, int kickTimeout)
    {
        // The player gets the KickTimeout to leave. Without a reason to read, it is closed at once.
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        using var game = new TcpClient();
        await game.ConnectAsync((IPEndPoint)listener.LocalEndpoint, cancellationToken);

        var test = await Proxy.JoinAsync(client: await listener.AcceptTcpClientAsync(cancellationToken));
        test.KickTimeout = kickTimeout;
        test.KickHandled = told;

        await test.Service.KickPlayerAsync(test.Player, "Server is full", cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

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
    public async Task PlayerKickedTwiceAtOnceIsDisconnectedOnce()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        using var game = new TcpClient();
        await game.ConnectAsync((IPEndPoint)listener.LocalEndpoint, cancellationToken);

        var test = await Proxy.JoinAsync(client: await listener.AcceptTcpClientAsync(cancellationToken));
        test.KickTimeout = 10_000;

        var kicks = Task.WhenAll(test.Service.KickPlayerAsync(test.Player, "First", cancellationToken).AsTask(), test.Service.KickPlayerAsync(test.Player, "Second", cancellationToken).AsTask());
        game.Close();
        await kicks.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        Assert.Same(test.Player, Assert.Single(test.Disconnections).Player);
        Assert.Empty(test.Service.All);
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
                (method, arguments) =>
                {
                    if (method.Name is "TryGetLink")
                        arguments[1] = Link;

                    return method.Name switch
                    {
                        "TryGetLink" => Link is not null,
                        "ConnectAnywhereAsync" => arguments.Length is 2 ? FirstConnection() : Reconnect(),
                        _ => null
                    };
                }
            );

            var events = StandIn.Create<IEventService>(
                (method, arguments) =>
                {
                    switch (arguments[0])
                    {
                        case PlayerConnectingEvent:
                            return Activator.CreateInstance(method.ReturnType, Player);
                        case PlayerKickEvent kick:
                            _events.Add(kick);
                            return ValueTask.FromResult(KickHandled);
                        case PlayerDisconnectedEvent disconnected when arguments[1] is CancellationToken token:
                            _events.Add(disconnected);
                            return new ValueTask(DisconnectHandling.WaitAsync(token));
                        default:
                            _events.Add(arguments[0]!);
                            return null;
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

        /// <summary>Gets or sets whether a plugin told the player why it was kicked.</summary>
        public bool KickHandled { get; set; } = true;

        public bool ChannelAlive { get; set; } = true;

        public ILink? Link { get; set; }

        public List<string> ChannelCalls { get; } = [];

        public Action? Resumed { get; set; }

        /// <summary>Gets or sets what plugins do when a player has left.</summary>
        public Task DisconnectHandling { get; set; } = Task.CompletedTask;

        public Func<ValueTask<ConnectionResult>> FirstConnection { get; set; } = () => ValueTask.FromResult(ConnectionResult.Connected);

        public Func<ValueTask<ConnectionResult>> Reconnect { get; set; } = () => ValueTask.FromResult(ConnectionResult.Connected);

        public IEnumerable<PlayerDisconnectedEvent> Disconnections => _events.OfType<PlayerDisconnectedEvent>();

        public IEnumerable<PlayerKickEvent> Kicks => _events.OfType<PlayerKickEvent>();

        public static async Task<Proxy> JoinAsync(bool hasChannel = true, Func<ValueTask<ConnectionResult>>? firstConnection = null, bool channelAlive = true, TcpClient? client = null)
        {
            var proxy = new Proxy { ChannelAlive = channelAlive, Client = client ?? new TcpClient() };
            proxy.FirstConnection = firstConnection ?? proxy.FirstConnection;

            if (hasChannel)
                proxy.Context.Channel = proxy.CreateChannel();

            await proxy.Service.AcceptPlayerAsync(proxy.Client, TestContext.Current.CancellationToken);
            return proxy;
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

                    if (!method.IsSpecialName)
                        ChannelCalls.Add(method.Name);

                    if (method.Name is "TryResume")
                        Resumed?.Invoke();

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
