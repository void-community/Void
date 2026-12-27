using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Components.Text;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy.Api.Events.Links;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Plugins.Common.Services.Lifecycle;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Services.Lifecycle;

public class LifecycleServiceTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)] // The player only asks for the server's status
    public async Task PlayerJoinsTheServerOfItsLinkUnlessItIsAnonymous(bool isAnonymous, bool hasJoined)
    {
        using var client = new TcpClient();
        var player = new MinecraftPlayer(client, StandIn.Create<IPlayerContext>((_, _) => null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_20);
        var link = StandIn.Create<ILink>((method, _) => method.Name is "get_Player" ? player : null);
        var joined = false;
        var events = StandIn.Create<IEventService>((_, arguments) =>
        {
            joined |= arguments is [PlayerJoinedServerEvent, ..];
            return null;
        });

        await new LifecycleService(events).OnLinkStarted(new LinkStartedEvent(link, player, IsFirstLink: true, isAnonymous), TestContext.Current.CancellationToken);

        Assert.Equal(hasJoined, joined);
    }

    private class LifecycleService(IEventService events) : AbstractLifecycleService(NullLogger.Instance, events, StandIn.Create<IPlayerService>((_, _) => null))
    {
        protected override bool IsSupportedVersion(ProtocolVersion version) => true;

        protected override ValueTask EnableCompressionAsync(ILink link, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        protected override ValueTask<bool> KickPlayerAsync(IPlayer player, Component reason, CancellationToken cancellationToken) => ValueTask.FromResult(false);

        protected override ValueTask<bool> SendChatMessageAsync(IPlayer player, Component text, CancellationToken cancellationToken) => ValueTask.FromResult(false);
    }
}
