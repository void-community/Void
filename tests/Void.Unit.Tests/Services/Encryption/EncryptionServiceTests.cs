using System;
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

        Assert.True(await VerifyAsync((rsa, verifyToken) => new EncryptionResponse(Encrypt(rsa, sharedSecret), Encrypt(rsa, verifyToken)), tokens));
        Assert.Equal(sharedSecret, tokens.Get(TokenType.SharedSecret).ToArray());
    }

    [Fact]
    public async Task PlayerWithAnotherTokenIsNotVerified()
    {
        Assert.False(await VerifyAsync((rsa, _) => new EncryptionResponse(Encrypt(rsa, new byte[16]), Encrypt(rsa, [1, 2, 3, 4]))));
    }

    [Fact]
    public async Task OversizedTokenIsRefused()
    {
        Assert.False(await VerifyAsync((rsa, _) => new EncryptionResponse(Encrypt(rsa, new byte[16]), new byte[OversizedLength])));
    }

    [Fact]
    public async Task OversizedSharedSecretIsRefused()
    {
        Assert.False(await VerifyAsync((rsa, verifyToken) => new EncryptionResponse(new byte[OversizedLength], Encrypt(rsa, verifyToken))));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(32)]
    public async Task SharedSecretThatIsNoKeyIsRefused(int length)
    {
        Assert.False(await VerifyAsync((rsa, verifyToken) => new EncryptionResponse(Encrypt(rsa, new byte[length]), Encrypt(rsa, verifyToken))));
    }

    private static byte[] Encrypt(RSA rsa, byte[] data)
    {
        return rsa.Encrypt(data, RSAEncryptionPadding.Pkcs1);
    }

    private static async Task<bool> VerifyAsync(Func<RSA, byte[], EncryptionResponse> respond, SimpleTokenHolder? tokens = null)
    {
        tokens ??= new SimpleTokenHolder();
        var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] is Type type && type == typeof(ITokenHolder) ? tokens : null);
        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Services" ? services : null);
        var player = new MinecraftPlayer(new TcpClient(), context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.Latest);
        var isEncrypted = false;

        var channel = StandIn.Create<INetworkChannel>((_, arguments) =>
        {
            isEncrypted |= arguments is [AesCfb8BufferedStream];
            return null;
        });

        var link = StandIn.Create<ILink>((method, _) => method.Name is "get_PlayerChannel" ? channel : null);

        var @event = new PlayerVerifyingEncryptionEvent(player, link);
        await new RespondingEncryptionService(respond).OnPlayerVerifyingEncryption(@event, TestContext.Current.CancellationToken);

        Assert.Equal(@event.Result, isEncrypted);
        return @event.Result;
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
