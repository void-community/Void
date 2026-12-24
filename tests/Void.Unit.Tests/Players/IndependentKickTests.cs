using System;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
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
    private IPlayer[] _late = [];
    private int _kicks;
    private int _endedKicks;

    public IndependentKickTests()
    {
        _online = [CreatePlayer(), CreatePlayer()];

        // Each kick ends only when both players are being kicked. Nobody kicks the others. The late ones join during the kicks.
        _players = StandIn.Create<IPlayerService>((method, arguments) => method.Name switch
        {
            "get_All" => (IPlayer[])[.. _online, .. _others, .. _kicks is 0 ? [] : _late],
            nameof(IPlayerService.KickPlayerAsync) when arguments is [.., CancellationToken cancellationToken] => KickAsync(cancellationToken),
            _ => null
        });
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
        // One of the others plays without Forge, and one has already left
        _others = [CreatePlayer(), CreatePlayer(isOnline: false)];
        _late = [CreatePlayer()];

        var plugin = new Plugin(StandIn.Create<IDependencyService>((_, _) => null), _players);
        var link = StandIn.Create<ILink>((_, _) => null);
        var forgeHandshake = new ModdedHandshakePacket { ProtocolVersion = 767, ServerAddress = "localhost\0FORGE", ServerPort = 25565, NextState = 2 };

        foreach (var player in _online.Concat(_late))
            player.Context.Services.GetRequiredService<HandshakeService>().OnMessageReceived(new MessageReceivedEvent(Side.Client, Side.Client, Side.Proxy, Direction.Serverbound, forgeHandshake, link, player));

        await plugin.OnPluginUnloading(new PluginUnloadingEvent(new ProtocolPlugin()), TestContext.Current.CancellationToken);
        Assert.Equal(0, _kicks);

        await WaitAsync(plugin.OnPluginUnloading(new PluginUnloadingEvent(plugin), TestContext.Current.CancellationToken).AsTask());
    }

    private async Task WaitAsync(Task kicks)
    {
        await kicks.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(_online.Length + _late.Length, _endedKicks);
    }

    private async ValueTask KickAsync(CancellationToken cancellationToken)
    {
        Assert.Equal(TestContext.Current.CancellationToken, cancellationToken);
        var number = Interlocked.Increment(ref _kicks);

        if (number == _online.Length)
            _allKicked.SetResult();

        await _allKicked.Task.WaitAsync(cancellationToken);

        // The kicks end one after the other. Whoever doesn't wait for all of them goes on before that.
        await Task.Delay(100 * number, cancellationToken);
        Interlocked.Increment(ref _endedKicks);

        // Both players left before they got the reason
        throw new StreamClosedException();
    }

    private MinecraftPlayer CreatePlayer(ProtocolVersion? protocolVersion = null, bool isOnline = true)
    {
        MinecraftPlayer? player = null;
        HandshakeService? handshake = null;

        var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] switch
        {
            _ when !isOnline => throw new ObjectDisposedException(nameof(IPlayerContext)),
            Type type when type == typeof(IPlayerService) => _players,
            Type type when type == typeof(HandshakeService) => handshake,
            _ => null
        });

        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name switch
        {
            "get_Services" => services,
            "get_Player" => player,
            "get_IsDisposed" => !isOnline,
            _ => null
        });

        handshake = new HandshakeService(context);
        player = new MinecraftPlayer(new TcpClient(), context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, protocolVersion ?? ProtocolVersion.MINECRAFT_1_21) { Phase = Phase.Play };

        return player;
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
