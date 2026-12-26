using System;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Network.Streams.Manual.Network;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Settings;
using Void.Proxy.Crypto;
using Void.Proxy.Plugins.Common.Crypto;
using Void.Proxy.Plugins.Common.Events;
using Void.Proxy.Plugins.Common.Network.Streams.Encryption;
using Void.Proxy.Plugins.Common.Services.Encryption;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Services.Encryption;

public class EncryptionServiceTests
{
    // More than a thread's stack holds
    private const int OversizedLength = 64 * 1024 * 1024;

    [Fact]
    public async Task PlayerThatProvesItsKeysIsVerified()
    {
        var sharedSecret = RandomNumberGenerator.GetBytes(16);
        var tokens = new SimpleTokenHolder();

        await using var stream = await VerifyAsync((rsa, verifyToken) => new EncryptionResponse(Encrypt(rsa, sharedSecret), Encrypt(rsa, verifyToken)), tokens);

        Assert.NotNull(stream);
        Assert.Equal(sharedSecret, tokens.Get(TokenType.SharedSecret).ToArray());

        // The player reads what the proxy sends with the secret it chose
        var sent = new MemoryStream();
        stream.BaseStream = StandIn.Create<INetworkStream>((_, arguments) => arguments is [ReadOnlyMemory<byte> memory, CancellationToken cancellationToken] ? sent.WriteAsync(memory, cancellationToken) : null);
        await stream.WriteAsync(new byte[] { 1, 2, 3 }, TestContext.Current.CancellationToken);

        using var aes = Aes.Create();
        aes.Key = sharedSecret;
        Assert.Equal([1, 2, 3], aes.DecryptCfb(sent.ToArray(), sharedSecret, PaddingMode.None));
    }

    [Fact]
    public async Task PlayerWithAnotherTokenIsNotVerified()
    {
        Assert.Null(await VerifyAsync((rsa, _) => new EncryptionResponse(Encrypt(rsa, new byte[16]), Encrypt(rsa, [1, 2, 3, 4]))));
        Assert.Null(await VerifyAsync((rsa, verifyToken) => new EncryptionResponse(Encrypt(rsa, new byte[16]), Encrypt(rsa, [.. verifyToken, 0]))));
    }

    [Fact]
    public async Task OversizedTokenIsRefused()
    {
        Assert.Null(await VerifyAsync((rsa, _) => new EncryptionResponse(Encrypt(rsa, new byte[16]), new byte[OversizedLength])));
    }

    [Fact]
    public async Task OversizedSharedSecretIsRefused()
    {
        Assert.Null(await VerifyAsync((rsa, verifyToken) => new EncryptionResponse(new byte[OversizedLength], Encrypt(rsa, verifyToken))));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(32)]
    public async Task SharedSecretThatIsNoKeyIsRefused(int length)
    {
        Assert.Null(await VerifyAsync((rsa, verifyToken) => new EncryptionResponse(Encrypt(rsa, new byte[length]), Encrypt(rsa, verifyToken))));
    }

    private static byte[] Encrypt(RSA rsa, byte[] data)
    {
        return rsa.Encrypt(data, RSAEncryptionPadding.Pkcs1);
    }

    private static async Task<AesCfb8BufferedStream?> VerifyAsync(Func<RSA, byte[], EncryptionResponse> respond, SimpleTokenHolder? tokens = null)
    {
        tokens ??= new SimpleTokenHolder();
        var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] is Type type && type == typeof(ITokenHolder) ? tokens : null);
        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Services" ? services : null);
        var player = new MinecraftPlayer(new TcpClient(), context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.Latest);
        AesCfb8BufferedStream? stream = null;

        var channel = StandIn.Create<INetworkChannel>((_, arguments) =>
        {
            stream ??= arguments is [AesCfb8BufferedStream added] ? added : null;
            return null;
        });

        var link = StandIn.Create<ILink>((method, _) => method.Name is "get_PlayerChannel" ? channel : null);

        var @event = new PlayerVerifyingEncryptionEvent(player, link);
        await new RespondingEncryptionService(respond).OnPlayerVerifyingEncryption(@event, TestContext.Current.CancellationToken);

        Assert.Equal(@event.Result, stream is not null);
        return stream;
    }

    private class RespondingEncryptionService(Func<RSA, byte[], EncryptionResponse> respond) : AbstractEncryptionService(StandIn.Create<IEventService>((_, _) => null), new RsaCryptoService(), StandIn.Create<ISettings>((_, _) => null))
    {
        private EncryptionResponse? _response;

        protected override ValueTask SendEncryptionRequestAsync(ILink link, EncryptionRequest request, CancellationToken cancellationToken)
        {
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(request.PublicKey, out _);

            _response = respond(rsa, request.VerifyToken);
            return ValueTask.CompletedTask;
        }

        protected override ValueTask<EncryptionResponse> ReceiveEncryptionResponseAsync(ILink link, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(_response ?? throw new InvalidOperationException("No encryption was requested"));
        }

        protected override bool IsEncryptionResponsePacket(INetworkMessage message, out byte[] sharedSecret)
        {
            sharedSecret = [];
            return false;
        }

        protected override bool IsSupportedVersion(ProtocolVersion version)
        {
            return true;
        }
    }
}
