using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Network.Messages.Packets;
using Void.Minecraft.Profiles;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;
using Void.Proxy.Plugins.Dependencies;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;
using Latest = Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest;
using Middle = Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1;
using Oldest = Void.Proxy.Plugins.ProtocolSupport.Java.v1_7_2_to_1_12_2;

namespace Void.Unit.Tests.Services.Channels;

public class ChannelServiceTests
{
    private static readonly GameProfile Profile = new("Steve");

    /// <summary>The logins through a server that authenticates the player itself, one for each way a protocol encrypts.</summary>
    private static readonly INetworkMessage[][] Logins =
    [
        [
            new Oldest.Packets.Serverbound.LoginStartPacket { Profile = Profile },
            new Oldest.Packets.Clientbound.EncryptionRequestPacket { ServerId = "", PublicKey = [], VerifyToken = [] },
            new Oldest.Packets.Serverbound.EncryptionResponsePacket { SharedSecret = [], VerifyToken = [] },
            new Oldest.Packets.Clientbound.SetCompressionPacket { Threshold = 256 },
            new Oldest.Packets.Clientbound.LoginSuccessPacket { GameProfile = Profile }
        ],
        [
            new Middle.Packets.Serverbound.LoginStartPacket { Profile = Profile, Key = null },
            new Middle.Packets.Clientbound.EncryptionRequestPacket { ServerId = "", PublicKey = [], VerifyToken = [] },
            new Middle.Packets.Serverbound.EncryptionResponsePacket { SharedSecret = [], VerifyToken = [], Salt = 0 },
            new LoginPluginRequestPacket { MessageId = 1, Channel = "test", Data = [] },
            new LoginPluginResponsePacket { MessageId = 1, Successful = false, Data = [] },
            new Middle.Packets.Clientbound.SetCompressionPacket { Threshold = 256 },
            new LoginPluginRequestPacket { MessageId = 2, Channel = "test", Data = [] },
            new LoginPluginResponsePacket { MessageId = 2, Successful = false, Data = [] },
            new Middle.Packets.Clientbound.LoginSuccessPacket { GameProfile = Profile }
        ],
        [
            new Latest.Packets.Serverbound.LoginStartPacket { Profile = Profile },
            new Latest.Packets.Clientbound.EncryptionRequestPacket { ServerId = "", PublicKey = [], VerifyToken = [] },
            new Latest.Packets.Serverbound.EncryptionResponsePacket { SharedSecret = [], VerifyToken = [] },
            new LoginPluginRequestPacket { MessageId = 1, Channel = "test", Data = [] },
            new LoginPluginResponsePacket { MessageId = 1, Successful = false, Data = [] },
            new Latest.Packets.Clientbound.SetCompressionPacket { Threshold = 256 },
            new LoginPluginRequestPacket { MessageId = 2, Channel = "test", Data = [] },
            new LoginPluginResponsePacket { MessageId = 2, Successful = false, Data = [] },
            new Latest.Packets.Clientbound.LoginSuccessPacket { GameProfile = Profile, StrictErrorHandling = null, SessionId = null },
            new Latest.Packets.Serverbound.LoginAcknowledgedPacket()
        ],
        [
            new Latest.Packets.Serverbound.LoginStartPacket { Profile = Profile },
            new Latest.Packets.Clientbound.LoginKeyRequestPacket { Salt = 0, ServerId = "", PublicKey = [], ShouldAuthenticate = true },
            new Latest.Packets.Serverbound.LoginKeyResponsePacket { PublicKey = [], Signature = [] },
            new Latest.Packets.Clientbound.ApplyOptionsPacket { Options = Latest.Packets.ConnectionOptions.Encryption },
            new Latest.Packets.Serverbound.OptionsAppliedPacket(),
            new Latest.Packets.Clientbound.SetCompressionPacket { Threshold = 256 },
            new Latest.Packets.Clientbound.LoginSuccessPacket { GameProfile = Profile, StrictErrorHandling = null, SessionId = null },
            new Latest.Packets.Serverbound.LoginAcknowledgedPacket()
        ]
    ];

    [Fact]
    public void LoginEndsWhenEverybodyAnswersAtOnce()
    {
        Assert.All(Logins, messages =>
        {
            var login = new Login(messages);
            login.Read(Side.Client);

            Assert.Empty(login.Errors);
            Assert.Empty(login.Messages);
            Assert.Empty(login.Waiting);
        });
    }

    [Fact]
    public void NobodyWaitsWhenTheMessageIsNotPassedOn()
    {
        Assert.All(Logins.SelectMany(messages => messages), message =>
        {
            var login = new Login([message], new CancelingListener());
            login.Receive(message);

            Assert.Empty(login.Waiting);
        });
    }

    [Fact]
    public void NobodyWaitsWhileTheProxyLogsThePlayerInItself()
    {
        Assert.All(Logins.SelectMany(messages => messages), message =>
        {
            var login = new Login([message]) { IsLinkAlive = false };
            login.Receive(message);

            Assert.Empty(login.Waiting);
        });
    }

    [Fact]
    public void ReadingGoesOnOnlyAfterOtherListenersHandledTheMessage()
    {
        Assert.All(Logins, messages =>
        {
            var listener = new SentListener();
            var login = new Login(messages, listener);
            var tooEarly = new List<INetworkMessage>();

            listener.OnSent = message =>
            {
                Side? waiting = message.GetType().Name switch
                {
                    "SetCompressionPacket" or "LoginSuccessPacket" => Side.Client,
                    "EncryptionResponsePacket" or "LoginKeyResponsePacket" or "OptionsAppliedPacket" or "LoginAcknowledgedPacket" => Side.Server,
                    _ => null
                };

                if (waiting is { } side && !login.Waiting.Contains(side))
                    tooEarly.Add(message);
            };

            login.Read(Side.Client);

            Assert.Empty(login.Messages);
            Assert.Empty(tooEarly);
        });
    }

    [Fact]
    public void MessageOfTheProxyItselfDoesNotEndTheWait()
    {
        Assert.All(Logins, messages =>
        {
            var login = new Login([]);

            foreach (var message in messages)
                login.Receive(message);

            var waiting = login.Waiting.ToArray();

            foreach (var message in messages)
                login.Send(Side.Proxy, message);

            Assert.Equal([Side.Server, Side.Client], waiting.Order());
            Assert.Equal(waiting, login.Waiting);
        });
    }

    /// <summary>A login whose next message is read as soon as its sender doesn't wait, even before the proxy has handled that the last one was sent.</summary>
    private class Login
    {
        private readonly IEventService _events;
        private readonly ILink _link;

        public Login(IEnumerable<INetworkMessage> messages, params IEventListener[] listeners)
        {
            var playerChannel = CreateChannel(Side.Client);
            var serverChannel = CreateChannel(Side.Server);

            _link = StandIn.Create<ILink>((method, _) => method.Name switch
            {
                "get_IsAlive" => IsLinkAlive,
                "get_PlayerChannel" => playerChannel,
                "get_ServerChannel" => serverChannel,
                _ => null
            });

            var container = new Container();
            _events = new EventService(NullLogger<EventService>.Instance, container);
            container.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, container));
            _events.RegisterListeners([new Oldest.Channels.ChannelService(), new Middle.Channels.ChannelService(), new Latest.Channels.ChannelService(), .. listeners]);

            Messages = new Queue<INetworkMessage>(messages);
        }

        public Queue<INetworkMessage> Messages { get; }

        public HashSet<Side> Waiting { get; } = [];

        public List<string> Errors { get; } = [];

        public bool IsLinkAlive { get; init; } = true;

        private static Side GetSender(INetworkMessage message)
        {
            return message is IMinecraftServerboundPacket ? Side.Client : Side.Server;
        }

        public void Read(Side side)
        {
            while (!Waiting.Contains(side) && Messages.TryPeek(out var message) && GetSender(message) == side)
            {
                Messages.Dequeue();
                Receive(message);

                var other = side is Side.Client ? Side.Server : Side.Client;
                Read(other);

                Send(side, message);
            }
        }

        public void Send(Side origin, INetworkMessage message)
        {
            var (to, direction) = GetSender(message) is Side.Client ? (Side.Server, Direction.Serverbound) : (Side.Client, Direction.Clientbound);
            Throw(new MessageSentEvent(origin, Side.Proxy, to, direction, message, _link, StandIn.Create<IPlayer>((_, _) => null)));
        }

        public void Receive(INetworkMessage message)
        {
            var side = GetSender(message);
            Throw(new MessageReceivedEvent(side, side, Side.Proxy, side is Side.Client ? Direction.Serverbound : Direction.Clientbound, message, _link, StandIn.Create<IPlayer>((_, _) => null)));
        }

        private void Throw<T>(T @event) where T : IEvent
        {
            _events.ThrowAsync(@event).AsTask().GetAwaiter().GetResult();
        }

        private INetworkChannel CreateChannel(Side side) => StandIn.Create<INetworkChannel>((method, _) =>
        {
            switch (method.Name)
            {
                case nameof(INetworkChannel.Pause):
                    if (!Waiting.Add(side))
                        Errors.Add($"{side} waits already");

                    return null;
                case nameof(INetworkChannel.TryPause):
                    return Waiting.Add(side);
                case nameof(INetworkChannel.TryResume):
                    if (!Waiting.Remove(side))
                        return false;

                    Read(side);
                    return true;
                case nameof(INetworkChannel.Resume):
                    if (Waiting.Remove(side))
                        Read(side);
                    else
                        Errors.Add($"{side} doesn't wait");

                    return null;
                default:
                    return null;
            }
        });
    }

    private class SentListener : IEventListener
    {
        public Action<INetworkMessage>? OnSent { get; set; }

        [Subscribe]
        public void OnMessageSent(MessageSentEvent @event)
        {
            OnSent?.Invoke(@event.Message);
        }
    }

    private class CancelingListener : IEventListener
    {
        [Subscribe(PostOrder.Last)]
        public void OnMessageReceived(MessageReceivedEvent @event)
        {
            @event.Cancel();
        }
    }
}
