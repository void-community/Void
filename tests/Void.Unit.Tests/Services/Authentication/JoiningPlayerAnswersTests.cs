using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Events;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Servers;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Events;
using Void.Proxy.Plugins.Common.Network.Messages.Binary;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;
using Void.Proxy.Plugins.Dependencies;
using Void.Unit.Tests.Network.Packets;
using Void.Unit.Tests.Services.Lifecycle;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;
using AuthenticationService = Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1.Authentication.AuthenticationService;

namespace Void.Unit.Tests.Services.Authentication;

/// <summary>What the proxy answers servers for a player while it joins them.</summary>
public class JoiningPlayerAnswersTests
{
    public static TheoryData<int, int, int> AnswerIds => new()
    {
        { ProtocolVersion.MINECRAFT_1_18_2.Value, 0x0A, 0x1D },
        { ProtocolVersion.MINECRAFT_1_19.Value, 0x0C, 0x1F },
        { ProtocolVersion.MINECRAFT_1_19_1.Value, 0x0D, 0x20 },
        { ProtocolVersion.MINECRAFT_1_19_3.Value, 0x0C, 0x1F },
        { ProtocolVersion.MINECRAFT_1_20.Value, 0x0D, 0x20 }
    };

    [Fact]
    public async Task AnswersALoginQueryNoPluginHandlesAsNotUnderstood()
    {
        using var join = new Join(ProtocolVersion.MINECRAFT_1_20);

        // Fabric API sends it to every player, and waits for the answer.
        await join.ReceiveLoginQueryAsync("fabric-networking-api-v1:early_registration");

        var response = Assert.IsType<LoginPluginResponsePacket>(Assert.Single(join.SentToServer));
        Assert.Equal(7, response.MessageId);
        Assert.False(response.Successful);
        Assert.Empty(response.Data);
    }

    [Fact]
    public async Task DoesNotAnswerALoginQueryAPluginNeedsNoAnswerFor()
    {
        using var join = new Join(ProtocolVersion.MINECRAFT_1_20);
        join.Events.RegisterListeners(new SilentListener());

        await join.ReceiveLoginQueryAsync("examplemod:notice");

        Assert.Empty(join.SentToServer);
    }

    [Theory]
    [MemberData(nameof(AnswerIds))]
    public async Task SendsThePlayersAnswersToAServerThatWaitsForThemBeforeJoinGame(int protocol, int pluginMessageId, int pongId)
    {
        using var join = new Join(ProtocolVersion.Get(protocol));

        // The movement packet belongs to the world the player leaves.
        var joinGame = await join.ReceiveJoinGameAsync(playerMessages: [Message(id: 0x15), Message(pluginMessageId), Message(pongId)], awaitedId: pongId).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.NotNull(joinGame);
        Assert.Equal([pluginMessageId, pongId], join.SentToServer.Cast<MinecraftBinaryPacket>().Select(message => message.Id));
    }

    [Fact]
    public async Task SendsOnlyPluginMessagesWhereTheGameHasNoPong()
    {
        // The game has a pong since 1.17. Packet 0x00 confirms a teleport in the world the player leaves.
        using var join = new Join(ProtocolVersion.MINECRAFT_1_16_4);
        await join.ReceiveJoinGameAsync(playerMessages: [Message(id: 0x00), Message(id: 0x0B)], awaitedId: 0x0B).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal([0x0B], join.SentToServer.Cast<MinecraftBinaryPacket>().Select(message => message.Id));
    }

    [Fact]
    public async Task DropsWhatThePlayerAnsweredBeforeTheServerAsked()
    {
        using var join = new Join(ProtocolVersion.MINECRAFT_1_20);

        // The pong answers the server the player leaves.
        await join.ReceiveJoinGameAsync(earlyPlayerMessages: [Message(id: 0x20)], playerMessages: [Message(id: 0x0D)], awaitedId: 0x0D).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal([0x0D], join.SentToServer.Cast<MinecraftBinaryPacket>().Select(message => message.Id));
    }

    [Fact]
    public async Task DoesNotSendAnAnswerAPluginCancels()
    {
        using var join = new Join(ProtocolVersion.MINECRAFT_1_20);
        join.Events.RegisterListeners(new CancelingListener(id: 0x20));

        await join.ReceiveJoinGameAsync(playerMessages: [Message(id: 0x20), Message(id: 0x0D)], awaitedId: 0x0D).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal([0x0D], join.SentToServer.Cast<MinecraftBinaryPacket>().Select(message => message.Id));
    }

    [Fact]
    public async Task ServerThatKicksAJoiningPlayerRaisesItsKick()
    {
        using var join = new Join(ProtocolVersion.MINECRAFT_1_20) { KickReason = "&cThe server is full" };
        var listener = new KickListener();
        join.Events.RegisterListeners(listener, new ServerKickTests.LifecycleService(join.Events, ProtocolVersion.MINECRAFT_1_20));

        Assert.Null(await join.ReceiveJoinGameAsync(playerMessages: [Message(id: 0x0D)], awaitedId: 0x0D).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.Equal(["&cThe server is full"], listener.Reasons);
    }

    private static MinecraftBinaryPacket Message(int id)
    {
        return new MinecraftBinaryPacket(id, new MemoryStream([(byte)id, 0, 0, 0, 0]));
    }

    private class SilentListener : IEventListener
    {
        [Subscribe]
        public void OnLoginPluginMessage(LoginPluginMessageEvent @event)
        {
            @event.Result = false;
        }
    }

    private class KickListener : IEventListener
    {
        public List<string> Reasons { get; } = [];

        [Subscribe]
        public void OnPlayerKickedFromServer(PlayerKickedFromServerEvent @event)
        {
            Reasons.Add(@event.Reason.SerializeLegacy());
        }
    }

    private class CancelingListener(int id) : IEventListener
    {
        [Subscribe]
        public void OnMessageReceived(MessageReceivedEvent @event)
        {
            if (@event.Message is MinecraftBinaryPacket packet && packet.Id == id)
                @event.Cancel();
        }
    }

    /// <summary>A player that joins a server, with the messages the proxy sends that server.</summary>
    private sealed class Join : IDisposable
    {
        private readonly TcpClient _client = new();
        private readonly ExposedAuthenticationService _authentication;
        private readonly ProtocolVersion _protocolVersion;
        private readonly TaskCompletionSource _answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _readEarlyMessages = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Queue<INetworkMessage> _earlyPlayerMessages = [];
        private readonly Queue<INetworkMessage> _playerMessages = [];
        private readonly ILink _link;
        private bool _hasAsked;
        private int _awaitedId;

        public EventService Events { get; }
        public string? KickReason { get; init; }
        public List<INetworkMessage> SentToServer { get; } = [];

        public Join(ProtocolVersion protocolVersion)
        {
            _protocolVersion = protocolVersion;

            var services = new Container();
            Events = new EventService(NullLogger<EventService>.Instance, services);
            _authentication = new ExposedAuthenticationService(Events);

            services.RegisterInstance<IEventService>(Events);
            services.RegisterInstance<ILoggerFactory>(NullLoggerFactory.Instance);
            services.RegisterInstance(StandIn.Create<IPlayerService>((_, _) => null));
            services.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, services));

            var context = StandIn.Create<IPlayerContext>((method, _) => method.Name switch
            {
                "get_Services" => services,
                "get_Logger" => NullLogger.Instance,
                _ => null
            });

            var player = new MinecraftPlayer(_client, context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, protocolVersion);
            var playerChannel = StandIn.Create<INetworkChannel>((method, arguments) => method.Name switch
            {
                nameof(INetworkChannel.ReadMessageAsync) when arguments is [CancellationToken cancellationToken, ..] => ReadPlayerMessageAsync(cancellationToken),
                nameof(INetworkChannel.WriteMessageAsync) => OnSentToPlayer(),
                _ => null
            });

            var serverChannel = StandIn.Create<INetworkChannel>((method, arguments) => method.Name switch
            {
                nameof(INetworkChannel.ReadMessageAsync) when arguments is [CancellationToken cancellationToken, ..] => ReadServerMessageAsync(cancellationToken),
                nameof(INetworkChannel.WriteMessageAsync) when arguments is [INetworkMessage message, ..] => OnSentToServer(message),
                _ => null
            });

            _link = StandIn.Create<ILink>((method, _) => method.Name switch
            {
                "get_Player" => player,
                "get_PlayerChannel" => playerChannel,
                "get_ServerChannel" => serverChannel,
                _ => null
            });
        }

        public async Task ReceiveLoginQueryAsync(string channel)
        {
            await _authentication.HandleAsync(_link, new LoginPluginRequestPacket { MessageId = 7, Channel = channel, Data = [1, 2, 3] });
        }

        /// <summary>Joins a server that sends a ping, and sends Join Game only once it got the awaited answer.</summary>
        public async Task<JoinGamePacket?> ReceiveJoinGameAsync(INetworkMessage[] playerMessages, int awaitedId, params INetworkMessage[] earlyPlayerMessages)
        {
            _awaitedId = awaitedId;

            foreach (var message in earlyPlayerMessages)
                _earlyPlayerMessages.Enqueue(message);

            foreach (var message in playerMessages)
                _playerMessages.Enqueue(message);

            return await _authentication.ReceiveJoinGameAsync(_link);
        }

        public void Dispose()
        {
            _client.Dispose();
        }

        private async ValueTask<INetworkMessage> ReadServerMessageAsync(CancellationToken cancellationToken)
        {
            if (!_hasAsked)
            {
                _hasAsked = true;
                await _readEarlyMessages.Task.WaitAsync(cancellationToken);
                return Message(id: 0x30);
            }

            await _answered.Task.WaitAsync(cancellationToken);
            return KickReason is null ? JoinGamePacketTests.CreatePacket(_protocolVersion) : new JsonDisconnectPacket { Reason = KickReason };
        }

        private async ValueTask<INetworkMessage> ReadPlayerMessageAsync(CancellationToken cancellationToken)
        {
            if (_earlyPlayerMessages.TryDequeue(out var earlyMessage))
                return earlyMessage;

            _readEarlyMessages.TrySetResult();
            await _asked.Task.WaitAsync(cancellationToken);

            if (_playerMessages.TryDequeue(out var message))
                return message;

            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("The player sends nothing more.");
        }

        private ValueTask OnSentToPlayer()
        {
            _asked.TrySetResult();
            return ValueTask.CompletedTask;
        }

        private ValueTask OnSentToServer(INetworkMessage message)
        {
            SentToServer.Add(message);

            if (message is MinecraftBinaryPacket { Id: var id } && id == _awaitedId)
                _answered.TrySetResult();

            return ValueTask.CompletedTask;
        }
    }

    private class ExposedAuthenticationService(IEventService events) : AuthenticationService(NullLogger<AuthenticationService>.Instance, events, StandIn.Create<IPlayerService>((_, _) => null), StandIn.Create<IServerService>((_, _) => null), StandIn.Create<IConsoleService>((_, _) => null), StandIn.Create<IDependencyService>((_, _) => null))
    {
        public async Task HandleAsync(ILink link, LoginPluginRequestPacket packet)
        {
            await HandleServerPacketAsync(link, packet, TestContext.Current.CancellationToken);
        }

        public async Task<JoinGamePacket?> ReceiveJoinGameAsync(ILink link)
        {
            return await ReceiveJoinGameAsync(link, TestContext.Current.CancellationToken);
        }
    }
}
