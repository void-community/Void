using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Void.Proxy.Api.Events.Authentication;
using Void.Proxy.Api.Events.Links;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Servers;
using Void.Proxy.Links;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Links;

public class LinkServiceShutdownTests
{
    private readonly List<Exception> _loggedExceptions = [];

    // The shutdown kicks every player and tells it that the proxy stops, so a join it cancels must not kick the player for another reason.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProxyThatStopsLeavesTheKickOfAJoiningPlayerToItsShutdown(bool isConnected)
    {
        using var stopping = new CancellationTokenSource();
        var kicks = 0;

        var connection = ConnectAsync(isConnected, stopping, () => kicks++, () =>
        {
            stopping.Cancel();
            return new OperationCanceledException(stopping.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection);

        Assert.True(stopping.IsCancellationRequested);
        Assert.Equal(0, kicks);
    }

    // Such as a login packet that a plugin canceled
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlayerWhoseJoinIsCanceledByAnythingElseIsKicked(bool isConnected)
    {
        using var stopping = new CancellationTokenSource();
        var kicks = 0;

        Assert.Equal(ConnectionResult.NotConnected, await ConnectAsync(isConnected, stopping, () => kicks++, () => new OperationCanceledException()));
        Assert.NotEqual(0, kicks);
    }

    // Only a canceled join is left to the shutdown, so any other failure is still logged.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JoinThatFailsWhileTheProxyStopsIsReported(bool isConnected)
    {
        using var stopping = new CancellationTokenSource();
        var failure = new InvalidOperationException();

        Assert.Equal(ConnectionResult.NotConnected, await ConnectAsync(isConnected, stopping, () => { }, () =>
        {
            stopping.Cancel();
            return failure;
        }));

        Assert.Same(failure, Assert.Single(_loggedExceptions));
    }

    private async Task<ConnectionResult> ConnectAsync(bool isConnected, CancellationTokenSource stopping, Action onKick, Func<Exception> fail)
    {
        IPlayer? player = null;
        LinkService? links = null;

        var channel = StandIn.Create<INetworkChannel>((method, _) => method.Name is "get_IsAlive" ? true : null);
        var channelBuilder = StandIn.Create<IChannelBuilderService>((method, _) => method.Name is not nameof(IChannelBuilderService.BuildServerChannelAsync) ? null
            : isConnected ? ValueTask.FromResult(channel) : ValueTask.FromException<INetworkChannel>(fail()));

        var events = StandIn.Create<IEventService>((_, arguments) => arguments[0] switch
        {
            CreateLinkEvent => ValueTask.FromResult<ILink?>(StandIn.Create<ILink>((method, _) => method.Name is "get_Player" ? player : null)),
            AuthenticationStartingEvent => ValueTask.FromResult(AuthenticationSide.Server),
            AuthenticationStartedEvent => ValueTask.FromException<AuthenticationResult?>(fail()),
            _ => null
        });

        var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] switch
        {
            Type type when type == typeof(IChannelBuilderService) => channelBuilder,
            Type type when type == typeof(IEventService) => events,
            Type type when type == typeof(ILinkService) => links,
            Type type when type == typeof(IPlayerService) => StandIn.Create<IPlayerService>((method, _) =>
            {
                if (method.Name is nameof(IPlayerService.KickPlayerAsync))
                    onKick();

                return null;
            }),
            _ => null
        });

        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name switch
        {
            "get_Channel" => channel,
            "get_Services" => services,
            _ => null
        });

        player = StandIn.Create<IPlayer>((method, _) => method.Name is "get_Context" ? context : null);

        var logger = StandIn.Create<ILogger<LinkService>>((_, arguments) =>
        {
            _loggedExceptions.AddRange(arguments.OfType<Exception>());
            return null;
        });

        var lifetime = StandIn.Create<IHostApplicationLifetime>((method, _) => method.Name is "get_ApplicationStopping" ? stopping.Token : null);
        links = new LinkService(logger, StandIn.Create<IServerService>((_, _) => null), events, lifetime);

        return await links.ConnectAsync(player, StandIn.Create<IServer>((_, _) => null), TestContext.Current.CancellationToken);
    }
}
