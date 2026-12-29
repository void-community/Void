using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Messages.Packets;
using Void.Minecraft.Players;
using Void.Minecraft.Profiles;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Encryption;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Network.Streams.Manual.Network;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Servers;
using Void.Proxy.Api.Settings;
using Void.Proxy.Crypto;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Crypto;
using Void.Proxy.Plugins.Common.Network.Streams.Encryption;
using Void.Proxy.Plugins.Common.Network.Streams.Transparent;
using Void.Proxy.Plugins.Dependencies;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Channels;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Encryption;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Clientbound;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Serverbound;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Services.Encryption;

/// <summary>
/// A player logs in at a server that logs it in itself, through a proxy that a listener gives the server's private key. Players of 26.4
/// or later agree on their keys with the server, and older ones send it a secret.
/// </summary>
public class ForwardedKeyExchangeTests
{
    private const long Salt = 42;
    // Not the name a server goes by when it has none of its own
    private const string ServerName = "lobby";
    private const string Username = "Steve";

    // The key pairs of RFC 7748 section 6.1, the server being Alice and the player Bob.
    private static readonly byte[] ServerPrivateKey = Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
    private static readonly byte[] ClientPrivateKey = Convert.FromHexString("5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb");

    // What PKCS #8 writes before the 32 bytes of an X25519 private key
    private static readonly byte[] PrivateKeyInfoHeader = Convert.FromHexString("302e020100300506032b656e04220420");

    [Fact]
    public async Task ReadsWithTheKeyTheServerAgreedWith()
    {
        var login = new Login([.. PrivateKeyInfoHeader, .. ServerPrivateKey]);
        var keys = await login.ExchangeKeysAsync();

        // The server's next message and the player's answer to it aren't encrypted yet.
        Assert.Empty(login.Streams);

        await login.PassOnAsync(new OptionsAppliedPacket());

        // The proxy writes to the server as the player does, and to the player as the server does.
        Assert.Equal([1, 2, 3], await DecryptWrittenAsync(login.Streams[Side.Server], keys.ClientToServerKey, keys.ClientToServerIv));
        Assert.Equal([1, 2, 3], await DecryptWrittenAsync(login.Streams[Side.Client], keys.ServerToClientKey, keys.ServerToClientIv));
        Assert.Empty(login.Unread);
        Assert.Empty(login.Warnings);

        // The server's next message is encrypted, so the proxy has the cipher before it reads the server again.
        Assert.True(login.ServerReadAgainEncrypted);

        // The keys are for this once.
        await login.PassOnAsync(new OptionsAppliedPacket());
        Assert.Equal(2, login.Streams.Count);
    }

    [Fact]
    public async Task ReadsWhenAnAnswerComesBeforeWhatItAnswersIsSaidToBeSent()
    {
        var login = new Login([.. PrivateKeyInfoHeader, .. ServerPrivateKey]);

        // A link passes on each direction by itself, so an answer can be through before what it answers is said to be sent.
        await login.ReceiveAsync(login.Start, Side.Client);
        await login.ReceiveAsync(login.Request, Side.Server);
        await login.SendAsync(login.Start, Side.Client);
        await login.PassOnAsync(login.Response);
        await login.SendAsync(login.Request, Side.Server);
        await login.PassOnAsync(new OptionsAppliedPacket());

        Assert.Equal(2, login.Streams.Count);
        Assert.Empty(login.Unread);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PassesOnUnreadWithoutTheKeyTheServerAgreedWith(bool otherKey)
    {
        var login = new Login(otherKey ? [.. PrivateKeyInfoHeader, .. ClientPrivateKey] : null);
        await login.ExchangeKeysAsync();

        Assert.Equal([Side.Server, Side.Client], login.Unread);

        // Only a key that was given says that the proxy was meant to read.
        Assert.Equal(otherKey ? 1 : 0, login.Warnings.Count);

        await login.PassOnAsync(new OptionsAppliedPacket());

        Assert.Empty(login.Streams);
    }

    [Fact]
    public async Task PassesOnUnreadWithAKeyOfAnotherKind()
    {
        // Servers before 26.4 have an RSA key, which is no key to agree with a 26.4 player on.
        using var rsa = RSA.Create();
        var login = new Login(rsa.ExportPkcs8PrivateKey());
        await login.ExchangeKeysAsync();

        Assert.Equal([Side.Server, Side.Client], login.Unread);
        Assert.Single(login.Warnings);
    }

    [Theory]
    // Zero is a point of small order, which leaves the secret all zeros.
    [InlineData(false)]
    // What is no key at all leaves no secret either.
    [InlineData(true)]
    public async Task PassesOnUnreadWhenThePlayersKeySharesNoSecret(bool malformed)
    {
        var login = new Login([.. PrivateKeyInfoHeader, .. ServerPrivateKey]);
        await login.PassOnAsync(login.Start);
        await login.PassOnAsync(login.Request, Side.Server);
        await login.PassOnAsync(new LoginKeyResponsePacket { PublicKey = malformed ? [1, 2, 3] : X25519.ExportSubjectPublicKeyInfo(new byte[X25519.KeyLength]), Signature = login.Response.Signature });

        Assert.Equal([Side.Server, Side.Client], login.Unread);
        Assert.Single(login.Warnings);
    }

    [Fact]
    public async Task PassesOnUnreadWhenTheServerAskedForNoKey()
    {
        var login = new Login([.. PrivateKeyInfoHeader, .. ServerPrivateKey]);
        await login.PassOnAsync(login.Start);
        await login.PassOnAsync(login.Response);

        Assert.Equal([Side.Server, Side.Client], login.Unread);
        Assert.Empty(login.Warnings);

        await login.PassOnAsync(new OptionsAppliedPacket());

        Assert.Empty(login.Streams);
    }

    [Fact]
    public async Task ReadsAnOlderPlayerWithTheServersKey()
    {
        using var rsa = RSA.Create();
        var secret = RandomNumberGenerator.GetBytes(16);
        var login = new Login(rsa.ExportPkcs8PrivateKey(), ProtocolVersion.MINECRAFT_1_21_4);

        await login.PassOnAsync(new EncryptionResponsePacket { SharedSecret = rsa.Encrypt(secret, RSAEncryptionPadding.Pkcs1), VerifyToken = [] });

        // The secret is the key and the initialization vector of both directions.
        Assert.Equal([1, 2, 3], await DecryptWrittenAsync(login.Streams[Side.Server], secret, secret));
        Assert.Equal([1, 2, 3], await DecryptWrittenAsync(login.Streams[Side.Client], secret, secret));
        Assert.Empty(login.Unread);
        Assert.True(login.ServerReadAgainEncrypted);
    }

    [Fact]
    public async Task PassesAnOlderPlayerOnUnreadWithoutTheServersKey()
    {
        var login = new Login(privateKeyInfo: null, ProtocolVersion.MINECRAFT_1_21_4);

        await login.PassOnAsync(new EncryptionResponsePacket { SharedSecret = [1], VerifyToken = [] });

        Assert.Equal([Side.Server, Side.Client], login.Unread);
        Assert.Empty(login.Streams);
    }

    [Fact]
    public async Task LeavesTheProxysOwnExchangeAlone()
    {
        var login = new Login([.. PrivateKeyInfoHeader, .. ServerPrivateKey]);

        // The proxy reads what the player sends and passes none of it on, and what the player gets is the proxy's own.
        await login.ReceiveAsync(login.Start, Side.Client);
        await login.SendAsync(login.Request, Side.Proxy);
        await login.ReceiveAsync(login.Response, Side.Client);
        await login.SendAsync(new ApplyOptionsPacket { Options = ConnectionOptions.Encryption }, Side.Proxy);
        await login.ReceiveAsync(new OptionsAppliedPacket(), Side.Client);

        Assert.Empty(login.Streams);
        Assert.Empty(login.Unread);
    }

    private static async Task<byte[]> DecryptWrittenAsync(AesCfb8BufferedStream stream, byte[] key, byte[] initializationVector)
    {
        var sent = new MemoryStream();
        stream.BaseStream = StandIn.Create<INetworkStream>((_, arguments) => arguments is [ReadOnlyMemory<byte> memory, CancellationToken cancellationToken] ? sent.WriteAsync(memory, cancellationToken) : null);
        await stream.WriteAsync(new byte[] { 1, 2, 3 }, TestContext.Current.CancellationToken);

        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCfb(sent.ToArray(), initializationVector, PaddingMode.None);
    }

    /// <summary>The messages of a login as the proxy has passed them on, with the channels it passes them on over.</summary>
    private sealed class Login
    {
        private readonly EventService _events;
        private readonly ILink _link;
        private readonly MinecraftPlayer _player;
        private readonly HashSet<Side> _withoutPackets = [];

        public Login(byte[]? privateKeyInfo, ProtocolVersion? protocolVersion = null)
        {
            var playerChannel = CreateChannel(Side.Client);
            var serverChannel = CreateChannel(Side.Server);
            var server = StandIn.Create<IServer>((_, _) => null);

            _link = StandIn.Create<ILink>((method, _) => method.Name switch
            {
                "get_PlayerChannel" => playerChannel,
                "get_ServerChannel" => serverChannel,
                "get_Server" => server,
                _ => null
            });

            // The proxy warns through the player's logger when the key isn't the one the server agreed with.
            var warnings = new WarningCollector(Warnings);
            var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] is Type type && type == typeof(ILoggerFactory) ? warnings : null);
            var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Services" ? services : null);
            _player = new MinecraftPlayer(new TcpClient(), context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, protocolVersion ?? ProtocolVersion.Latest);

            var container = new Container();
            _events = new EventService(NullLogger<EventService>.Instance, container);
            container.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, container));

            // The plugin's two services that follow a login, in the order the plugin makes them
            _events.RegisterListeners(new ChannelService(), new EncryptionService(_events, new RsaCryptoService(), StandIn.Create<ISettings>((_, _) => null)), new KeyListener(privateKeyInfo));

            var serverPublicKeyInfo = X25519.ExportSubjectPublicKeyInfo(X25519.GetPublicKey(ServerPrivateKey));
            var clientPublicKeyInfo = X25519.ExportSubjectPublicKeyInfo(X25519.GetPublicKey(ClientPrivateKey));

            Keys = SessionKeyExchange.Derive(ClientPrivateKey, X25519.GetPublicKey(ServerPrivateKey), serverPublicKeyInfo, clientPublicKeyInfo, ServerName, Username, ProtocolVersion.Latest.Value, Salt, authenticationRequested: true);
            Request = new LoginKeyRequestPacket { Salt = Salt, ServerId = ServerName, PublicKey = serverPublicKeyInfo, ShouldAuthenticate = true };
            Response = new LoginKeyResponsePacket { PublicKey = clientPublicKeyInfo, Signature = Keys.IntegrityDigest };
        }

        /// <summary>The keys the player derives.</summary>
        public SessionKeys Keys { get; }

        public LoginStartPacket Start { get; } = new() { Profile = new GameProfile(Username) };

        public LoginKeyRequestPacket Request { get; }

        public LoginKeyResponsePacket Response { get; }

        /// <summary>The streams the proxy encrypts with, by the side whose channel got one.</summary>
        public Dictionary<Side, AesCfb8BufferedStream> Streams { get; } = [];

        /// <summary>The sides whose channel passes on what it gets without reading it.</summary>
        public List<Side> Unread { get; } = [];

        /// <summary>What the proxy warned of.</summary>
        public List<string> Warnings { get; } = [];

        /// <summary>Whether the server's channel had its cipher when the proxy last went on reading it.</summary>
        public bool ServerReadAgainEncrypted { get; private set; }

        /// <summary>Passes on what the two send until they have agreed on their keys, and answers the keys the player derived.</summary>
        public async Task<SessionKeys> ExchangeKeysAsync()
        {
            await PassOnAsync(Start);
            await PassOnAsync(Request, Side.Server);
            await PassOnAsync(Response);

            return Keys;
        }

        /// <summary>Tells of a message as a link does: when it got it, and again when it has sent it on.</summary>
        public async Task PassOnAsync(INetworkMessage message, Side origin = Side.Client)
        {
            await ReceiveAsync(message, origin);
            await SendAsync(message, origin);
        }

        public async Task ReceiveAsync(INetworkMessage message, Side origin)
        {
            await _events.ThrowAsync(new MessageReceivedEvent(origin, origin, Side.Proxy, origin is Side.Server ? Direction.Clientbound : Direction.Serverbound, message, _link, _player), TestContext.Current.CancellationToken);
        }

        /// <summary>Tells of a message that was sent, which is all a link tells of the proxy's own messages.</summary>
        public async Task SendAsync(INetworkMessage message, Side origin)
        {
            var (to, direction) = message is IMinecraftClientboundPacket ? (Side.Client, Direction.Clientbound) : (Side.Server, Direction.Serverbound);
            await _events.ThrowAsync(new MessageSentEvent(origin, Side.Proxy, to, direction, message, _link, _player), TestContext.Current.CancellationToken);
        }

        private INetworkChannel CreateChannel(Side side) => StandIn.Create<INetworkChannel>((method, arguments) =>
        {
            if (arguments is [AesCfb8BufferedStream stream])
                Streams.Add(side, stream);

            if (method.Name is nameof(INetworkChannel.Resume) && side is Side.Server)
                ServerReadAgainEncrypted = Streams.ContainsKey(side);

            // A channel passes on unread once the stream that reads packets has made way for one that doesn't.
            if (method.Name is nameof(INetworkChannel.Remove) && method.GetGenericArguments() is [var removed] && removed == typeof(MinecraftPacketMessageStream))
                _withoutPackets.Add(side);

            if (method.Name is nameof(INetworkChannel.Add) && method.GetGenericArguments() is [var added] && added == typeof(TransparentMessageStream) && _withoutPackets.Contains(side))
                Unread.Add(side);

            return null;
        });
    }

    private sealed class WarningCollector(List<string> warnings) : ILoggerFactory, ILogger
    {
        public void AddProvider(ILoggerProvider provider)
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose()
        {
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel is LogLevel.Warning)
                warnings.Add(formatter(state, exception));
        }
    }

    private sealed class KeyListener(byte[]? privateKeyInfo) : IEventListener
    {
        [Subscribe]
        public void OnSearchServerPrivateKey(SearchServerPrivateKeyEvent @event)
        {
            @event.Result = privateKeyInfo;
        }
    }
}
