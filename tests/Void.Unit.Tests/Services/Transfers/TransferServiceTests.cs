using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Registries;
using Void.Minecraft.Network.Registries.PacketId;
using Void.Minecraft.Network.Streams.Packet;
using Void.Minecraft.Players;
using Void.Minecraft.Profiles;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Authentication;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Servers;
using Void.Proxy.Api.Settings;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Events;
using Void.Proxy.Plugins.Common.Network.Messages.Binary;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Dependencies;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Clientbound;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Serverbound;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Transfers;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Services.Transfers;

/// <summary>
/// A player that has logged in moves to a server that logs players in itself. The proxy transfers its game to the address it connected to
/// the proxy with, and sends the game that comes back to that server.
/// </summary>
public class TransferServiceTests
{
    private const string Host = "play.example.org";
    private const int Port = 25577;

    // The ID a game's channel reads a Login Start by, which is another one here to tell it from an empty byte
    private const int LoginStartId = 0x2A;

    [Theory]
    [InlineData(766, Host)]
    // A mod loader's marker
    [InlineData(767, Host + "\0FORGE")]
    // The properties a 26.4 game adds
    [InlineData(778, Host + "?key=value")]
    public async Task TransfersAPlayerThatMovesToAServerThatLogsPlayersInItself(int protocol, string connectedWith)
    {
        var proxy = new Proxy();
        using var game = proxy.Connect(ProtocolVersion.Get(protocol), connectedWith);

        // The game still sends packets of the server it leaves, and then follows the transfer.
        MemoryStream[] sent = [new([4, 0]), new([4, 1])];

        foreach (var stream in sent)
            game.Sends(new MinecraftBinaryPacket(id: 0x04, stream));

        await Assert.ThrowsAsync<StreamClosedException>(() => proxy.MoveAsync(game));

        Assert.Equal(2, game.Got.Count);
        var cookie = Assert.IsType<StoreCookiePacket>(game.Got[0]);
        var transfer = Assert.IsType<TransferPacket>(game.Got[1]);

        Assert.Equal("void:transfer", cookie.Key);
        Assert.Equal(16, cookie.Payload.Length);
        Assert.Equal(Host, transfer.Host);
        Assert.Equal(Port, transfer.Port);
        Assert.Empty(transfer.Properties);
        Assert.True(game.IsClosed);

        // Closing a connection with something unread on it resets it, and the game may then miss its transfer.
        Assert.Empty(game.Unread);

        // Nothing reads those packets, so the proxy lets go of each.
        Assert.All(sent, stream => Assert.False(stream.CanRead));
    }

    [Fact]
    public async Task ClosesAGameThatDoesNotFollowItsTransfer()
    {
        var proxy = new Proxy();
        using var game = proxy.Connect();
        game.StaysAfterItsTransfer = true;

        await Assert.ThrowsAsync<StreamClosedException>(() => proxy.MoveAsync(game));

        Assert.True(game.IsClosed);
    }

    [Fact]
    public async Task LetsAProxyThatStopsEndTheMoveItself()
    {
        var proxy = new Proxy();
        using var game = proxy.Connect();
        game.StaysAfterItsTransfer = true;

        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();

        // Only a game that didn't follow its transfer in time has left the connection by itself.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => proxy.MoveAsync(game, cancellationToken: stopping.Token));

        Assert.IsType<TransferPacket>(game.Got[^1]);
        Assert.True(game.IsClosed);
    }

    [Fact]
    public async Task TransfersAPlayerBeforeAnotherListenerLogsItIn()
    {
        var proxy = new Proxy();
        using var game = proxy.Connect();
        await proxy.SearchServerAsync(game);
        game.IsConfiguring = true;

        // It is registered first, so only its order puts the transfer before it.
        var listener = new OtherListener();
        proxy.Events.RegisterListeners(listener, proxy.Transfers);

        await Assert.ThrowsAsync<StreamClosedException>(async () => await proxy.Events.ThrowAsync(new AuthenticationStartedEvent(game.Link, game.Player, AuthenticationSide.Server), TestContext.Current.CancellationToken));

        Assert.Empty(listener.Told);
    }

    [Fact]
    public async Task SendsAPlayerThatComesBackToItsServerBeforeAnotherListenerSearchesOne()
    {
        var proxy = new Proxy();
        var cookie = await proxy.TransferAsync();

        using var game = proxy.Connect();
        game.Sends(new LoginStartPacket { Profile = new GameProfile("Steve") });
        game.Sends(new CookieResponsePacket { Key = "void:transfer", Payload = cookie });

        var listener = new OtherListener();
        proxy.Events.RegisterListeners(listener, proxy.Transfers);

        await proxy.Events.ThrowAsync(new PlayerSearchServerEvent(game.Player, ConnectedWith: null), TestContext.Current.CancellationToken);

        Assert.Same(proxy.Server, Assert.Single(listener.Told));
    }

    [Theory]
    [InlineData(false)]
    // A game sends its Login Start by itself, and its answer once it has read the question, so the answer may come first
    [InlineData(true)]
    public async Task SendsAPlayerThatComesBackToTheServerItWasTransferredTo(bool answersFirst)
    {
        var proxy = new Proxy();
        var cookie = await proxy.TransferAsync();

        using var game = proxy.Connect();
        var loginStart = new LoginStartPacket { Profile = new GameProfile("Steve") };
        var answer = new CookieResponsePacket { Key = "void:transfer", Payload = cookie };

        foreach (var message in answersFirst ? new INetworkMessage[] { answer, loginStart } : [loginStart, answer])
            game.Sends(message);

        Assert.Same(proxy.Server, await proxy.SearchServerAsync(game));
        Assert.Equal("void:transfer", Assert.IsType<CookieRequestPacket>(Assert.Single(game.Got)).Key);

        // Whoever logs the player in reads the Login Start next, whichever of the two the game sent first.
        Assert.Equal("Steve", Assert.IsType<LoginStartPacket>(await game.ReadAsync(TestContext.Current.CancellationToken)).Profile.Username);
        Assert.Empty(game.Unread);
    }

    [Theory]
    [InlineData(29, true)]
    [InlineData(30, false)]
    public async Task WaitsThirtySecondsForAPlayerToComeBack(int seconds, bool isSent)
    {
        var proxy = new Proxy();
        var cookie = await proxy.TransferAsync();

        proxy.Clock.Now += TimeSpan.FromSeconds(seconds);

        using var game = proxy.Connect();
        game.Sends(new LoginStartPacket { Profile = new GameProfile("Steve") });
        game.Sends(new CookieResponsePacket { Key = "void:transfer", Payload = cookie });

        // A game that comes later joins the server a new player joins, and it isn't even asked once nobody else is transferred.
        Assert.Same(isSent ? proxy.Server : null, await proxy.SearchServerAsync(game));
        Assert.Equal(isSent, game.Got.Count is 1);
    }

    [Fact]
    public async Task HandsWhatListenersKeepOfAPlayerOverToThePlayerItsGameComesBackAs()
    {
        var proxy = new Proxy();
        var listener = new KeepingListener();
        proxy.Events.RegisterListeners(listener);

        var first = await proxy.TransferAsync();
        var second = await proxy.TransferAsync();

        Assert.Equal(2, listener.Left.Count);
        Assert.Empty(listener.CameBack);

        // The games come back in the other order, and each player gets what was kept of the one it was before.
        foreach (var (cookie, kept) in new[] { (second, "kept of player 2"), (first, "kept of player 1") })
        {
            using var game = proxy.Connect();
            game.Sends(new LoginStartPacket { Profile = new GameProfile("Steve") });
            game.Sends(new CookieResponsePacket { Key = "void:transfer", Payload = cookie });

            Assert.Same(proxy.Server, await proxy.SearchServerAsync(game));

            var cameBack = listener.CameBack[^1];
            Assert.Same(game.Player, cameBack.Player);
            Assert.Equal([kept], cameBack.State);
            Assert.DoesNotContain(game.Player, listener.Left);
        }

        Assert.Equal(2, listener.CameBack.Count);
    }

    [Fact]
    public async Task TellsListenersOfATransferBeforeTheGameIsSentOff()
    {
        var proxy = new Proxy();
        using var game = proxy.Connect();

        var gotWhenTold = -1;
        var listener = new KeepingListener { Leaving = () => gotWhenTold = game.Got.Count };
        proxy.Events.RegisterListeners(listener);

        await Assert.ThrowsAsync<StreamClosedException>(() => proxy.MoveAsync(game));

        Assert.Same(game.Player, Assert.Single(listener.Left));
        Assert.Equal(0, gotWhenTold);
        Assert.Equal(2, game.Got.Count);
    }

    [Fact]
    public async Task HandsNothingOverToAPlayerThatWasNotTransferred()
    {
        var proxy = new Proxy();
        var listener = new KeepingListener();
        proxy.Events.RegisterListeners(listener);

        var cookie = await proxy.TransferAsync();

        // One game brings a cookie that nobody got, and the other comes when its transfer has ended.
        using var stranger = proxy.Connect();
        stranger.Sends(new LoginStartPacket { Profile = new GameProfile("Alex") });
        stranger.Sends(new CookieResponsePacket { Key = "void:transfer", Payload = new byte[16] });
        Assert.Null(await proxy.SearchServerAsync(stranger));

        proxy.Clock.Now += TimeSpan.FromSeconds(30);

        using var late = proxy.Connect();
        late.Sends(new LoginStartPacket { Profile = new GameProfile("Steve") });
        late.Sends(new CookieResponsePacket { Key = "void:transfer", Payload = cookie });
        Assert.Null(await proxy.SearchServerAsync(late));

        Assert.Empty(listener.CameBack);
    }

    [Fact]
    public async Task GivesEachPlayerACookieOfItsOwn()
    {
        var proxy = new Proxy();

        Assert.NotEqual(await proxy.TransferAsync(), await proxy.TransferAsync());
    }

    [Fact]
    public async Task TakesACookieOnce()
    {
        var proxy = new Proxy();
        var cookie = await proxy.TransferAsync();

        // Each of the two transfers is one that a player may still come back from.
        await proxy.TransferAsync();

        using var game = proxy.Connect();
        game.Sends(new LoginStartPacket { Profile = new GameProfile("Steve") });
        game.Sends(new CookieResponsePacket { Key = "void:transfer", Payload = cookie });
        Assert.Same(proxy.Server, await proxy.SearchServerAsync(game));

        using var other = proxy.Connect();
        other.Sends(new LoginStartPacket { Profile = new GameProfile("Alex") });
        other.Sends(new CookieResponsePacket { Key = "void:transfer", Payload = cookie });
        Assert.Null(await proxy.SearchServerAsync(other));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(new byte[] { 1, 2, 3 })]
    [InlineData(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 })]
    public async Task LeavesAPlayerWithoutTheCookieWhereItGoesAnyway(byte[]? payload)
    {
        var proxy = new Proxy();
        await proxy.TransferAsync();

        using var game = proxy.Connect();
        game.Sends(new LoginStartPacket { Profile = new GameProfile("Steve") });
        game.Sends(new CookieResponsePacket { Key = "void:transfer", Payload = payload });

        Assert.Null(await proxy.SearchServerAsync(game));

        // The player logs in as every other, with the Login Start that the proxy read to get to the answer.
        Assert.IsType<LoginStartPacket>(await game.ReadAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AsksNoPlayerForACookieWhileNobodyIsTransferred()
    {
        var proxy = new Proxy();
        using var game = proxy.Connect();
        var loginStart = game.Sends(new LoginStartPacket { Profile = new GameProfile("Steve") });

        Assert.Null(await proxy.SearchServerAsync(game));
        Assert.Empty(game.Got);
        Assert.Same(loginStart, Assert.Single(game.Unread));
    }

    [Theory]
    // Games before 1.20.5 keep no cookies
    [InlineData(765, Phase.Login)]
    // A game that only asks for the server's status logs in nowhere
    [InlineData(766, Phase.Status)]
    public async Task AsksNoGameForACookieThatBringsNone(int protocol, Phase phase)
    {
        var proxy = new Proxy();
        await proxy.TransferAsync();

        using var game = proxy.Connect(ProtocolVersion.Get(protocol));
        game.Player.Phase = phase;

        Assert.Null(await proxy.SearchServerAsync(game));
        Assert.Empty(game.Got);
    }

    [Fact]
    public async Task LeavesAPlayerOfAnotherGameAlone()
    {
        var proxy = new Proxy();
        await proxy.TransferAsync();

        var search = new PlayerSearchServerEvent(StandIn.Create<IPlayer>((_, _) => null), ConnectedWith: null);
        await proxy.Transfers.OnPlayerSearchServer(search, TestContext.Current.CancellationToken);

        Assert.Null(search.Result);
    }

    [Theory]
    // Games before 1.20.5 know no transfer
    [InlineData(765, true, AuthenticationSide.Server)]
    // A game that has just connected logs in over the link
    [InlineData(766, false, AuthenticationSide.Server)]
    // The proxy logs the player in at the server itself, over the connection the player has
    [InlineData(766, true, AuthenticationSide.Proxy)]
    public async Task LeavesEveryOtherPlayerOnItsConnection(int protocol, bool isConfiguring, AuthenticationSide side)
    {
        var proxy = new Proxy();
        var listener = new KeepingListener();
        proxy.Events.RegisterListeners(listener);
        using var game = proxy.Connect(ProtocolVersion.Get(protocol));

        await proxy.MoveAsync(game, isConfiguring, side);

        Assert.Empty(game.Got);
        Assert.False(game.IsClosed);

        // A listener that was told would give away what it keeps of a player that stays.
        Assert.Empty(listener.Left);

        // Nobody was transferred, so the next player isn't asked for a cookie.
        using var next = proxy.Connect();
        Assert.Null(await proxy.SearchServerAsync(next));
        Assert.Empty(next.Got);
    }

    /// <summary>A clock that stands until a test turns it.</summary>
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow()
        {
            return Now;
        }
    }

    /// <summary>A listener of another plugin, which notes the server of every player it is told of.</summary>
    private sealed class OtherListener : IEventListener
    {
        public List<IServer?> Told { get; } = [];

        [Subscribe]
        public void OnAuthenticationStarted(AuthenticationStartedEvent @event)
        {
            Told.Add(@event.Link.Server);
        }

        [Subscribe]
        public void OnPlayerSearchServer(PlayerSearchServerEvent @event)
        {
            Told.Add(@event.Result);
        }
    }

    /// <summary>A listener of another plugin, which keeps something about every player that is transferred, and notes who comes back with what.</summary>
    private sealed class KeepingListener : IEventListener
    {
        public List<IPlayer> Left { get; } = [];

        public List<PlayerTransferredEvent> CameBack { get; } = [];

        /// <summary>What a test looks at while a player is told that it is transferred.</summary>
        public Action? Leaving { get; init; }

        [Subscribe]
        public void OnPlayerTransferring(PlayerTransferringEvent @event)
        {
            Leaving?.Invoke();
            Left.Add(@event.Player);
            @event.State.Add($"kept of player {Left.Count}");
        }

        [Subscribe]
        public void OnPlayerTransferred(PlayerTransferredEvent @event)
        {
            CameBack.Add(@event);
        }
    }

    /// <summary>The transfers of a proxy, with the games that connect to it.</summary>
    private sealed class Proxy
    {
        public Proxy()
        {
            var container = new Container();
            Events = new EventService(NullLogger<EventService>.Instance, container);
            container.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, container));

            // How long the proxy waits for a transferred game to leave, in milliseconds
            Transfers = new TransferService(StandIn.Create<ISettings>((method, _) => method.Name is "get_KickTimeout" ? 100 : null), Clock, Events);
        }

        public Clock Clock { get; } = new();

        public EventService Events { get; }

        public TransferService Transfers { get; }

        /// <summary>The server that logs players in itself.</summary>
        public IServer Server { get; } = StandIn.Create<IServer>((_, _) => null);

        public Game Connect(ProtocolVersion? protocolVersion = null, string connectedWith = Host)
        {
            return new Game(Events, Server, protocolVersion ?? ProtocolVersion.MINECRAFT_1_20_5, connectedWith);
        }

        /// <summary>Searches the server of a game that has just connected, as the proxy does once it has read the game's handshake.</summary>
        public async Task<IServer?> SearchServerAsync(Game game)
        {
            var search = new PlayerSearchServerEvent(game.Player, StandIn.Create<IServer>((method, _) => method.Name switch
            {
                "get_Host" => game.ConnectedWith,
                "get_Port" => Port,
                _ => null
            }));

            await Transfers.OnPlayerSearchServer(search, TestContext.Current.CancellationToken);
            return search.Result;
        }

        /// <summary>Moves a game that has connected to the server, as a player's command does.</summary>
        public async Task MoveAsync(Game game, bool isConfiguring = true, AuthenticationSide side = AuthenticationSide.Server, CancellationToken? cancellationToken = null)
        {
            await SearchServerAsync(game);
            game.IsConfiguring = isConfiguring;

            await Transfers.OnAuthenticationStarted(new AuthenticationStartedEvent(game.Link, game.Player, side), cancellationToken ?? TestContext.Current.CancellationToken);
        }

        /// <summary>Transfers a game of its own, and answers the cookie that game got.</summary>
        public async Task<byte[]> TransferAsync()
        {
            using var game = Connect();

            // What the game answers when it is asked for a cookie as it connects, while another game is transferred
            game.Sends(new LoginStartPacket { Profile = new GameProfile("Herobrine") });
            game.Sends(new CookieResponsePacket { Key = "void:transfer", Payload = null });

            await Assert.ThrowsAsync<StreamClosedException>(() => MoveAsync(game));

            return Assert.Single(game.Got.OfType<StoreCookiePacket>()).Payload;
        }
    }

    /// <summary>A game's connection to the proxy: what the game sends in its order, and what it and its server got.</summary>
    private sealed class Game : IDisposable
    {
        private readonly TcpClient _client = new();
        private readonly Queue<INetworkMessage> _sends = [];

        // What the proxy gave back to the connection, which is read from it again before anything the game sends next
        private byte[]? _givenBack;

        public Game(IEventService events, IServer server, ProtocolVersion protocolVersion, string connectedWith)
        {
            ConnectedWith = connectedWith;

            var reads = StandIn.Create<IMinecraftPacketIdRegistry>((method, arguments) =>
            {
                if (method.Name is not nameof(IMinecraftPacketIdRegistry.TryGetPacketId) || arguments[0] is not LoginStartPacket)
                    return false;

                arguments[1] = LoginStartId;
                return true;
            });

            var packets = StandIn.Create<IMinecraftPacketIdSystemRegistry>((method, _) => method.Name switch
            {
                "get_Read" => reads,
                nameof(IMinecraftPacketIdSystemRegistry.Contains) => method.GetGenericArguments() is [var packet] && (packet != typeof(FinishConfigurationPacket) || IsConfiguring),
                _ => null
            });
            var registries = StandIn.Create<IRegistryHolder>((method, _) => method.Name switch
            {
                "get_PacketIdSystem" => packets,
                "get_ProtocolVersion" => protocolVersion,
                _ => null
            });
            var stream = StandIn.Create<IMinecraftPacketMessageStream>((method, _) => method.Name is "get_Registries" ? registries : null);

            var channel = StandIn.Create<INetworkChannel>((method, arguments) =>
            {
                switch (method.Name)
                {
                    case "get_IsAlive":
                        return !IsClosed;
                    case nameof(INetworkChannel.Close):
                        IsClosed = true;
                        return null;
                    case nameof(INetworkChannel.Get):
                        return stream;
                    case nameof(INetworkChannel.TryGet):
                        arguments[0] = stream;
                        return true;
                    case nameof(INetworkChannel.WriteMessageAsync) when arguments is [INetworkMessage message, ..]:
                        Got.Add(message);
                        return null;
                    case nameof(INetworkChannel.PrependBuffer) when arguments is [Memory<byte> memory]:
                        _givenBack = memory.ToArray();
                        return null;
                    case nameof(INetworkChannel.ReadMessageAsync) when arguments is [CancellationToken cancellationToken, ..]:
                        return ReadAsync(cancellationToken);
                    default:
                        return null;
                }
            });

            var serverChannel = StandIn.Create<INetworkChannel>((method, arguments) =>
            {
                if (method.Name is nameof(INetworkChannel.WriteMessageAsync) && arguments is [INetworkMessage message, ..])
                    ServerGot.Add(message);

                return null;
            });

            var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] is Type type && type == typeof(IEventService) ? events : null);
            var context = StandIn.Create<IPlayerContext>((method, _) => method.Name switch
            {
                "get_Services" => services,
                "get_Channel" => channel,
                _ => null
            });

            Player = new MinecraftPlayer(_client, context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, protocolVersion) { Phase = Phase.Login };
            Link = StandIn.Create<ILink>((method, _) => method.Name switch
            {
                "get_Player" => Player,
                "get_PlayerChannel" => channel,
                "get_ServerChannel" => serverChannel,
                "get_Server" => server,
                _ => null
            });
        }

        /// <summary>The host name the game says it connected to the proxy with.</summary>
        public string ConnectedWith { get; }

        public MinecraftPlayer Player { get; }

        public ILink Link { get; }

        public List<INetworkMessage> Got { get; } = [];

        public List<INetworkMessage> ServerGot { get; } = [];

        /// <summary>Whether the game has logged in already, and is told of the server it joins next.</summary>
        public bool IsConfiguring { get; set; }

        /// <summary>Whether the game keeps its connection open when it is transferred, which no game of Mojang does.</summary>
        public bool StaysAfterItsTransfer { get; set; }

        public bool IsClosed { get; private set; }

        /// <summary>What the game sent that the proxy hasn't read.</summary>
        public IReadOnlyCollection<INetworkMessage> Unread => _sends;

        public T Sends<T>(T message) where T : INetworkMessage
        {
            _sends.Enqueue(message);
            return message;
        }

        public void Dispose()
        {
            _client.Dispose();
        }

        /// <summary>Reads what comes next on the connection, as the proxy and whoever logs the player in do.</summary>
        public async ValueTask<INetworkMessage> ReadAsync(CancellationToken cancellationToken)
        {
            if (_givenBack is { } givenBack)
            {
                _givenBack = null;
                return ReadLoginStart(givenBack);
            }

            if (_sends.TryDequeue(out var message))
                return message;

            if (StaysAfterItsTransfer)
                await Task.Delay(Timeout.Infinite, cancellationToken);

            // The game has closed its connection.
            IsClosed = true;
            throw new StreamClosedException();
        }

        // A Login Start is read as its game sends it, before anything compresses or encrypts the connection: its length, its ID and its fields.
        private LoginStartPacket ReadLoginStart(byte[] frame)
        {
            var buffer = new MinecraftBuffer(frame.AsSpan());
            Assert.Equal(frame.Length - 1, buffer.ReadVarInt());
            Assert.Equal(LoginStartId, buffer.ReadVarInt());

            var loginStart = LoginStartPacket.Decode(ref buffer, Player.ProtocolVersion);
            Assert.False(buffer.HasData);

            return loginStart;
        }
    }
}
