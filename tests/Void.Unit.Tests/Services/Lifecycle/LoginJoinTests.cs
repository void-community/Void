using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Minecraft.Players.Extensions;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Crypto;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Authentication;
using Void.Proxy.Api.Events.Links;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Servers;
using Void.Proxy.Api.Settings;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Void.Proxy.Plugins.Dependencies;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;
using Latest = Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest;
using Middle = Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1;
using Oldest = Void.Proxy.Plugins.ProtocolSupport.Java.v1_7_2_to_1_12_2;

namespace Void.Unit.Tests.Services.Lifecycle;

public class LoginJoinTests
{
    /// <summary>The protocol plugins, each with its newest version.</summary>
    private static readonly Dictionary<Type, ProtocolVersion> Plugins = new()
    {
        [typeof(Oldest.Plugin)] = Oldest.Plugin.SupportedVersions.Last(),
        [typeof(Middle.Plugin)] = Middle.Plugin.SupportedVersions.Last(),
        [typeof(Latest.Plugin)] = Latest.Plugin.SupportedVersions.Last()
    };

    [Theory]
    [InlineData(AuthenticationSide.Proxy)]
    [InlineData(AuthenticationSide.Server)]
    public async Task PlayerJoinsOnceItHasLoggedInWhoeverLogsItIn(AuthenticationSide side)
    {
        foreach (var protocolVersion in Plugins.Values)
        {
            using var proxy = await JoinTest.StartAsync([.. Plugins.Keys]);
            var player = proxy.Connect(protocolVersion, Phase.Login);

            // Up to 1.20.1, the proxy logs the player in before the link starts. Otherwise, the server does it through the link.
            var isLoggedInFirst = side is AuthenticationSide.Proxy && protocolVersion < ProtocolVersion.MINECRAFT_1_20_2;

            if (isLoggedInFirst)
                await proxy.LogInAsync(player, Side.Proxy);

            Assert.Empty(proxy.Joins);
            await proxy.StartLinkAsync(player, isFirstLink: true);

            if (!isLoggedInFirst)
                await proxy.LogInAsync(player, Side.Server);

            Assert.Equal([(player, Phase.Play, false)], proxy.Joins);
        }
    }

    [Fact]
    public async Task PlayerThatMovesIsRedirectedWhateverOthersDo()
    {
        foreach (var (plugin, protocolVersion) in Plugins)
        {
            using var proxy = await JoinTest.StartAsync(plugin);
            var player = proxy.Connect(protocolVersion, Phase.Login);
            var other = proxy.Connect(protocolVersion, Phase.Login);

            await proxy.StartLinkAsync(player, isFirstLink: false);
            await proxy.StartLinkAsync(other, isFirstLink: true);
            await proxy.LogInAsync(player, Side.Server);
            await proxy.LogInAsync(other, Side.Server);

            // The player's server moves it on
            await proxy.LogInAsync(player, Side.Server);

            Assert.Equal([(player, Phase.Play, true), (other, Phase.Play, false), (player, Phase.Play, true)], proxy.Joins);
        }
    }

    [Fact]
    public async Task PlayerThatMovesIsRedirectedAlthoughOtherPluginsUnload()
    {
        foreach (var (plugin, protocolVersion) in Plugins)
        {
            Type[] others = [.. Plugins.Keys.Where(other => other != plugin)];
            using var proxy = await JoinTest.StartAsync([.. others, plugin]);
            var player = proxy.Connect(protocolVersion, Phase.Login);

            await proxy.StartLinkAsync(player, isFirstLink: false);

            foreach (var other in others)
                await proxy.UnloadAsync(other);

            await proxy.LogInAsync(player, Side.Server);

            Assert.Equal([(player, Phase.Play, true)], proxy.Joins);
        }
    }

    [Fact]
    public async Task PlayerThatWasKickedWhileItJoinedDoesNotJoin()
    {
        foreach (var protocolVersion in Plugins.Values)
        {
            using var proxy = await JoinTest.StartAsync([.. Plugins.Keys]);
            var player = proxy.Connect(protocolVersion, Phase.Play);
            await proxy.DisconnectAsync(player);

            // An exception here would leave the link behind
            await proxy.StartLinkAsync(player, isFirstLink: true);
            await proxy.LogInAsync(player, Side.Server);

            Assert.Empty(proxy.Joins);
        }
    }

    [Fact]
    public async Task PlayerThatOnlyAsksForTheStatusDoesNotJoin()
    {
        foreach (var protocolVersion in Plugins.Values)
        {
            using var proxy = await JoinTest.StartAsync([.. Plugins.Keys]);
            await proxy.StartLinkAsync(proxy.Connect(protocolVersion, Phase.Status), isFirstLink: true);

            Assert.Empty(proxy.Joins);
        }
    }

    /// <summary>A proxy whose links forward nothing by themselves.</summary>
    private class JoinTest : IEventListener, IDisposable
    {
        private readonly Container _container = new();
        private readonly EventService _events;
        private readonly DependencyService _dependencies;
        private readonly List<IPlugin> _plugins = [];
        private readonly List<TcpClient> _clients = [];
        private readonly HashSet<IPlayer> _left = [];

        private JoinTest()
        {
            _events = new EventService(NullLogger<EventService>.Instance, _container);
            _dependencies = new DependencyService(NullLogger<DependencyService>.Instance, _container);

            _container.RegisterInstance<IEventService>(_events);
            _container.RegisterInstance<IDependencyService>(_dependencies);
            _container.RegisterInstance<ILoggerFactory>(NullLoggerFactory.Instance);
            _container.Register(typeof(ILogger<>), typeof(NullLogger<>), made: Made.Of(FactoryMethod.ConstructorWithResolvableArguments));
            _container.RegisterInstance(StandIn.Create<IPlayerService>((method, _) => method.Name is "get_All" ? Array.Empty<IPlayer>() : null));
            _container.RegisterInstance(StandIn.Create<ILinkService>((_, _) => false));
            _container.RegisterInstance(StandIn.Create<IServerService>((_, _) => null));
            _container.RegisterInstance(StandIn.Create<IConsoleService>((_, _) => null));
            _container.RegisterInstance(StandIn.Create<ICommandService>((_, _) => null));
            _container.RegisterInstance(StandIn.Create<ICryptoService>((_, _) => null));
            _container.RegisterInstance(StandIn.Create<ISettings>((_, _) => null));
            _events.RegisterListeners(this);
        }

        /// <summary>The player of each join that was reported, its phase at that moment, and whether it was redirected.</summary>
        public List<(IPlayer Player, Phase Phase, bool IsRedirected)> Joins { get; } = [];

        public static async Task<JoinTest> StartAsync(params Type[] plugins)
        {
            var test = new JoinTest();

            foreach (var type in plugins)
            {
                var plugin = await test._dependencies.CreateInstanceAsync<IPlugin>(type, TestContext.Current.CancellationToken);
                test._plugins.Add(plugin);
                await test._events.ThrowAsync(new PluginLoadingEvent(plugin), TestContext.Current.CancellationToken);
            }

            return test;
        }

        public async Task UnloadAsync(Type type)
        {
            var plugin = _plugins.Single(plugin => plugin.GetType() == type);
            await _events.ThrowAsync(new PluginUnloadingEvent(plugin), TestContext.Current.CancellationToken);
            await _dependencies.OnPluginUnloaded(new PluginUnloadedEvent(plugin), TestContext.Current.CancellationToken);
        }

        public MinecraftPlayer Connect(ProtocolVersion protocolVersion, Phase phase)
        {
            MinecraftPlayer? player = null;
            var context = StandIn.Create<IPlayerContext>((method, _) => method.Name switch
            {
                "get_Player" => player,
                "get_IsDisposed" => player is not null && _left.Contains(player),
                "get_Services" => player is null ? null : _dependencies.GetEntryPoint(player),
                _ => null
            });

            var client = new TcpClient();
            _clients.Add(client);

            player = new MinecraftPlayer(client, context, remoteEndPoint: $"127.0.0.1:{_clients.Count}", DateTimeOffset.UtcNow, protocolVersion) { Phase = phase };
            _dependencies.ActivatePlayerScope(context);
            return player;
        }

        public async Task DisconnectAsync(IPlayer player)
        {
            _left.Add(player);
            await _dependencies.DisposePlayerScopeAsync(player.Context, TestContext.Current.CancellationToken);
        }

        public async Task StartLinkAsync(IPlayer player, bool isFirstLink)
        {
            await _events.ThrowAsync(new LinkStartedEvent(CreateLink(player), player, isFirstLink, IsAnonymous: false), TestContext.Current.CancellationToken);
        }

        public async Task LogInAsync(MinecraftPlayer player, Side origin)
        {
            var count = Joins.Count;
            await SendAsync(StandIn.Create<INetworkMessage>((_, _) => null));
            Assert.Equal(count, Joins.Count);

            player.Phase = Phase.Play;
            await SendAsync((JoinGamePacket)RuntimeHelpers.GetUninitializedObject(typeof(JoinGamePacket)));

            async Task SendAsync(INetworkMessage message)
            {
                await _events.ThrowAsync(new MessageSentEvent(origin, Side.Proxy, Side.Client, Direction.Clientbound, message, CreateLink(player), player), TestContext.Current.CancellationToken);
            }
        }

        [Subscribe]
        public void OnPlayerJoinedServer(PlayerJoinedServerEvent @event)
        {
            Joins.Add((@event.Player, @event.Player.Phase, @event.IsRedirected));
        }

        public void Dispose()
        {
            _clients.ForEach(client => client.Dispose());
            _container.Dispose();
        }

        private static ILink CreateLink(IPlayer player)
        {
            var stream = new MinecraftPacketMessageStream();
            var channel = StandIn.Create<INetworkChannel>((_, arguments) =>
            {
                arguments[0] = stream;
                return true;
            });

            return StandIn.Create<ILink>((method, _) => method.Name switch
            {
                "get_Player" => player,
                "get_PlayerChannel" or "get_ServerChannel" => channel,
                _ => null
            });
        }
    }
}
