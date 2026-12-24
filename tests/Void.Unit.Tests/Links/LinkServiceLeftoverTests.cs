using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Authentication;
using Void.Proxy.Api.Events.Links;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Servers;
using Void.Proxy.Links;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Links;

public class LinkServiceLeftoverTests
{
    [Fact]
    public async Task LinkThatDoesNotStartIsNotListed()
    {
        var serverClosed = false;
        var test = new Proxy(new OperationCanceledException(), () => serverClosed = true);

        await test.Links.ConnectAsync(test.CreatePlayer(), test.Server, TestContext.Current.CancellationToken);

        // Plugins can look up the player's link while the player is kicked
        Assert.Equal(0, test.LinksDuringKick);
        Assert.Empty(test.Links.All);
        Assert.True(serverClosed);
    }

    [Fact]
    public async Task LinkThatAPluginFailsOnIsNotListed()
    {
        var test = new Proxy(startFailure: null, onServerClosed: () => { }, startedFailure: new InvalidOperationException());
        var player = test.CreatePlayer();

        Assert.Equal(ConnectionResult.NotConnected, await test.Links.ConnectAsync(player, test.Server, TestContext.Current.CancellationToken));
        Assert.Equal(0, test.LinksDuringKick);
        Assert.Empty(test.Links.All);
        Assert.False(test.Links.TryGetWeakLink(player, out _));
    }

    [Fact]
    public async Task PlayerJoinsOnceMoreWhenTheServerClosesWhileTheLinkStarts()
    {
        var serverClosed = 0;
        var test = new Proxy(startFailure: null, () => serverClosed++, startedFailure: new StreamClosedException());

        Assert.Equal(ConnectionResult.Connected, await test.Links.ConnectAsync(test.CreatePlayer(), test.Server, TestContext.Current.CancellationToken));
        Assert.Equal(1, serverClosed);
        Assert.Null(test.LinksDuringKick);
        Assert.Single(test.Links.All);
    }

    [Fact]
    public async Task LinksThatStopWithTheProxyAreNotListed()
    {
        const int count = 2_000;
        var test = new Proxy(startFailure: null, onServerClosed: () => { });

        for (var i = 0; i < count; i++)
            await test.Links.ConnectAsync(test.CreatePlayer(), test.Server, TestContext.Current.CancellationToken);

        var links = test.Links.All.ToArray();
        Assert.Equal(count, links.Length);

        // The proxy stops, which cancels the token, and all links stop at once
        var stops = links.Select(link => Task.Run(() => test.Links.OnLinkStopped(new LinkStoppedEvent(link, link.Player, LinkStopReason.Requested), new CancellationToken(canceled: true)).AsTask()));
        await Task.WhenAll(stops);

        Assert.Empty(test.Links.All);
        Assert.DoesNotContain(links, link => test.Links.TryGetWeakLink(link.Player, out _));
    }

    /// <summary>
    /// A link service with stand-ins around it, whose links start, or fail to.
    /// </summary>
    private sealed class Proxy
    {
        private readonly IEventService _events;

        public Proxy(Exception? startFailure, Action onServerClosed, Exception? startedFailure = null)
        {
            _events = StandIn.Create<IEventService>((_, arguments) => arguments[0] switch
            {
                CreateLinkEvent @event => ValueTask.FromResult<ILink?>(StandIn.Create<ILink>((method, _) => method.Name switch
                {
                    "get_Player" => @event.Player,
                    "get_PlayerChannel" => @event.PlayerChannel,
                    "get_ServerChannel" => @event.ServerChannel,
                    nameof(ILink.StartAsync) when startFailure is not null => ValueTask.FromException(startFailure),
                    _ => null
                })),
                // Only the first link fails
                LinkStartedEvent when Interlocked.Exchange(ref startedFailure, null) is { } failure => ValueTask.FromException(failure),
                AuthenticationStartingEvent => ValueTask.FromResult(AuthenticationSide.Server),
                AuthenticationStartedEvent => ValueTask.FromResult<AuthenticationResult?>(AuthenticationResult.Authenticated),
                _ => null
            });

            ChannelBuilder = StandIn.Create<IChannelBuilderService>((method, _) => method.Name is nameof(IChannelBuilderService.BuildServerChannelAsync)
                ? ValueTask.FromResult(StandIn.Create<INetworkChannel>((channelMethod, _) =>
                {
                    if (channelMethod.Name is nameof(INetworkChannel.Close))
                        onServerClosed();

                    return null;
                }))
                : null);

            Links = new LinkService(NullLogger<LinkService>.Instance, StandIn.Create<IServerService>((_, _) => null), _events, StandIn.Create<IHostApplicationLifetime>((_, _) => null));
        }

        public LinkService Links { get; }

        public int? LinksDuringKick { get; private set; }

        public IServer Server { get; } = StandIn.Create<IServer>((_, _) => null);

        private IChannelBuilderService ChannelBuilder { get; }

        public IPlayer CreatePlayer()
        {
            var players = StandIn.Create<IPlayerService>((method, _) =>
            {
                if (method.Name is nameof(IPlayerService.KickPlayerAsync))
                    LinksDuringKick ??= Links.All.Count;

                return null;
            });

            var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] switch
            {
                Type type when type == typeof(IChannelBuilderService) => ChannelBuilder,
                Type type when type == typeof(IEventService) => _events,
                Type type when type == typeof(IPlayerService) => players,
                Type type when type == typeof(ILinkService) => Links,
                _ => null
            });

            var channel = StandIn.Create<INetworkChannel>((method, _) => method.Name is "get_IsAlive" ? true : null);
            var context = StandIn.Create<IPlayerContext>((method, _) => method.Name switch
            {
                "get_Channel" => channel,
                "get_Services" => services,
                _ => null
            });

            return StandIn.Create<IPlayer>((method, _) => method.Name is "get_Context" ? context : null);
        }
    }
}
