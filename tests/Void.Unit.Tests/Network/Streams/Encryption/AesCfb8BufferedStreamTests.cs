using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Void.Proxy.Api.Network.Streams.Manual.Network;
using Void.Proxy.Plugins.Common.Network.Streams.Encryption;
using Void.Proxy.Plugins.Common.Network.Streams.Network;
using Void.Unit.Tests.Network.Streams.Network;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Network.Streams.Encryption;

public class AesCfb8BufferedStreamTests
{
    // CFB8-AES128 and CFB8-AES256 examples of NIST SP 800-38A
    private static readonly byte[] ReadKey = Convert.FromHexString("2B7E151628AED2A6ABF7158809CF4F3C");
    private static readonly byte[] WriteKey = Convert.FromHexString("603DEB1015CA71BE2B73AEF0857D77811F352C073B6108D72D9810A30914DFF4");
    private static readonly byte[] Iv = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");
    private static readonly byte[] Data = Convert.FromHexString("6BC1BEE22E409F96E93D7E117393172AAE2D");
    private static readonly byte[] ReceivedData = Convert.FromHexString("3B79424C9C0DD436BACE9E0ED4586A4F32B9");
    private static readonly byte[] SentData = Convert.FromHexString("DC1F1A8520A64DB55FCC8AC554844E889700");

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    public async Task DataIsReadAndWrittenInPiecesOfAnyLength(int pieceLength)
    {
        var received = new MemoryStream(ReceivedData);
        var sent = new MemoryStream();
        var network = StandIn.Create<INetworkStream>((_, arguments) => arguments switch
        {
            [Memory<byte> memory, CancellationToken cancellationToken] => received.ReadExactlyAsync(memory, cancellationToken),
            [ReadOnlyMemory<byte> memory, CancellationToken cancellationToken] => sent.WriteAsync(memory, cancellationToken),
            _ => null
        });

        await using var stream = new AesCfb8BufferedStream(ReadKey, Iv, WriteKey, Iv) { BaseStream = network };
        var read = new byte[Data.Length];

        for (var offset = 0; offset < Data.Length; offset += pieceLength)
        {
            var piece = offset..Math.Min(offset + pieceLength, Data.Length);

            await stream.ReadExactlyAsync(read.AsMemory(piece), TestContext.Current.CancellationToken);
            await stream.WriteAsync(Data.AsMemory(piece), TestContext.Current.CancellationToken);
        }

        Assert.Equal(Data, read);
        Assert.Equal(SentData, sent.ToArray());
    }

    [Fact]
    public async Task DataThatArrivesInPiecesIsRead()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (client, server) = await SimpleNetworkStreamTests.CreateConnectedClientsAsync(cancellationToken);
        using var clientScope = client;
        server.Dispose(); // a read that waits for more than has arrived fails instead of hanging

        var network = new SimpleNetworkStream(client.GetStream());
        await using var stream = new AesCfb8BufferedStream(ReadKey, Iv, WriteKey, Iv) { BaseStream = network };
        var buffer = new byte[64];

        // A read returns what has arrived, which is often less than there is space for
        network.PrependBuffer(ReceivedData[..5]);
        Assert.Equal(Data[..5], buffer[..stream.Read(buffer)]);

        network.PrependBuffer(ReceivedData[5..8]);
        Assert.Equal(Data[5..8], buffer[..await stream.ReadAsync(buffer, cancellationToken)]);

        network.PrependBuffer(ReceivedData[8..13]);
        using var first = stream.ReadAsMessage(size: 4);
        Assert.Equal(Data[8..12], first.Stream.ToArray());
        using var second = stream.ReadAsMessage();
        Assert.Equal(Data[12..13], second.Stream.ToArray());

        network.PrependBuffer(ReceivedData[13..]);
        using var third = await stream.ReadAsMessageAsync(size: 4, cancellationToken);
        Assert.Equal(Data[13..17], third.Stream.ToArray());
        using var fourth = await stream.ReadAsMessageAsync(cancellationToken: cancellationToken);
        Assert.Equal(Data[17..], fourth.Stream.ToArray());
    }
}
