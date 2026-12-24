using System;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Components.Text;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy;
using Void.Proxy.Api;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Logging;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Players.Extensions;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Settings;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Services.Lifecycle;
using Void.Proxy.Plugins.ModsSupport.Forge;
using Void.Proxy.Plugins.ModsSupport.Forge.Packets;
using Void.Proxy.Plugins.ModsSupport.Forge.Services;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Players;

/// <summary>Kicks wait for the player to leave, so a player that doesn't must not hold up the kicks of others.</summary>
public class IndependentKickTests
{
    private readonly TaskCompletionSource _allKicked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IPlayerService _players;
    private readonly IPlayer[] _online;
    private IPlayer[] _others = [];
    private int _kicks;
    private int _endedKicks;

    public IndependentKickTests()
    {
        // Each kick ends only when both players are being kicked. Nobody kicks the others.
        _players = StandIn.Create<IPlayerService>((method, _) => method.Name switch
        {
            "get_All" => (IPlayer[])[.. _online, .. _others],
            nameof(IPlayerService.KickPlayerAsync) => KickAsync(),
            _ => null
        });

        _online = [CreatePlayer(), CreatePlayer()];
    }

    [Fact]
    public async Task PlayersAreKickedAtTheSameTime()
    {
        var kicks = Task.WhenAll(_online.Select(player => player.KickAsync("Kicked", TestContext.Current.CancellationToken).AsTask()));

        await Assert.ThrowsAsync<StreamClosedException>(() => WaitAsync(kicks));
    }

    [Fact]
    public async Task ProxyThatStopsKicksPlayersAtTheSameTime()
    {
        var platform = new Platform(
            NullLogger<Platform>.Instance,
            StandIn.Create<ILogLevelSwitch>((_, _) => null),
            StandIn.Create<IRunOptions>((_, _) => null),
            StandIn.Create<IConsoleService>((_, _) => null),
            StandIn.Create<IPluginService>((_, _) => null),
            StandIn.Create<IEventService>((_, _) => null),
            _players,
            StandIn.Create<ISettings>((_, _) => null),
            StandIn.Create<IHostApplicationLifetime>((_, _) => null));

        await WaitAsync(platform.StopAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProtocolPluginThatUnloadsKicksItsPlayersAtTheSameTime()
    {
        _others = [CreatePlayer(ProtocolVersion.MINECRAFT_1_8)];

        await WaitAsync(new LifecycleService(_players).OnPluginUnloading(new PluginUnloadingEvent(new ProtocolPlugin()), TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task ForgePluginThatUnloadsKicksItsPlayersAtTheSameTime()
    {
        var container = new Container();
        container.RegisterInstance(StandIn.Create<IDependencyService>((_, _) => null));

        var events = new EventService(NullLogger<EventService>.Instance, container);

        // Each player has a handshake service of its own. The other one plays without Forge.
        _others = [CreatePlayer()];
        var handshakes = _online.Concat(_others).Select(player => new HandshakeService(StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Player" ? player : null))).ToArray();
        events.RegisterListeners(handshakes);

        var link = StandIn.Create<ILink>((_, _) => null);
        var forgeHandshake = new ModdedHandshakePacket { ProtocolVersion = 767, ServerAddress = "localhost\0FORGE", ServerPort = 25565, NextState = 2 };

        foreach (var (handshake, player) in handshakes.Zip(_online))
            handshake.OnMessageReceived(new MessageReceivedEvent(Side.Client, Side.Client, Side.Proxy, Direction.Serverbound, forgeHandshake, link, player));

        await events.ThrowAsync(new PluginUnloadingEvent(new ProtocolPlugin()), TestContext.Current.CancellationToken);
        Assert.Equal(0, _kicks);

        await WaitAsync(events.ThrowAsync(new PluginUnloadingEvent(new Plugin(StandIn.Create<IDependencyService>((_, _) => null))), TestContext.Current.CancellationToken).AsTask());
    }

    private async Task WaitAsync(Task kicks)
    {
        await kicks.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(_online.Length, _endedKicks);
    }

    private async ValueTask KickAsync()
    {
        if (Interlocked.Increment(ref _kicks) == _online.Length)
            _allKicked.SetResult();

        await _allKicked.Task;

        // Whoever doesn't wait for the kicks goes on before they end.
        await Task.Delay(100);
        Interlocked.Increment(ref _endedKicks);

        // Both players left before they got the reason
        throw new StreamClosedException();
    }

    private MinecraftPlayer CreatePlayer(ProtocolVersion? protocolVersion = null)
    {
        var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] is Type type && type == typeof(IPlayerService) ? _players : null);
        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Services" ? services : null);

        return new MinecraftPlayer(new TcpClient(), context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, protocolVersion ?? ProtocolVersion.MINECRAFT_1_21) { Phase = Phase.Play };
    }

    private class ProtocolPlugin : IPlugin
    {
        public string Name => nameof(ProtocolPlugin);
    }

    private class LifecycleService(IPlayerService players) : AbstractLifecycleService(NullLogger.Instance, StandIn.Create<IEventService>((_, _) => null), players)
    {
        protected override ValueTask EnableCompressionAsync(ILink link, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        protected override ValueTask<bool> KickPlayerAsync(IPlayer player, Component reason, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(true);
        }

        protected override ValueTask<bool> SendChatMessageAsync(IPlayer player, Component text, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(true);
        }

        protected override bool IsSupportedVersion(ProtocolVersion version)
        {
            return version == ProtocolVersion.MINECRAFT_1_21;
        }
    }
}
