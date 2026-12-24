using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Void.Minecraft.Buffers;
using Void.Minecraft.Network.Messages.Packets;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Network.Streams;
using Void.Proxy.Api.Network.Streams.Manual;
using Void.Proxy.Api.Network.Streams.Manual.Binary;
using Void.Proxy.Plugins.Common.Network.Messages.Binary;
using Void.Proxy.Plugins.Common.Network.Streams.Compression;
using Void.Proxy.Plugins.Common.Network.Streams.Extensions;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Network.Streams;

public class AnnouncedLengthTests
{
    // Longer than any length the game accepts, and not a multiple of the length that is read at once
    private const int LongLength = 3_000_001;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PacketReservesMemoryOnlyAsItsDataArrives(bool synchronously)
    {
        var stream = new MinecraftPacketMessageStream { BaseStream = new ReceivedStream([.. VarInt(800_000_000), 1]) };

        await AssertEndsWithoutReservingMemoryAsync(async () => _ = synchronously ? stream.ReadPacket() : await stream.ReadPacketAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, false, 1_000_000)]
    [InlineData(false, true, 0)]
    [InlineData(false, true, 1_000_000)]
    [InlineData(true, false, 0)]
    [InlineData(true, false, 1_000_000)]
    [InlineData(true, true, 0)]
    [InlineData(true, true, 1_000_000)]
    public async Task CompressedMessageReservesMemoryOnlyAsItsDataArrives(bool ionic, bool synchronously, int dataLength)
    {
        var stream = CreateCompressionStream(ionic, new ReceivedStream([.. VarInt(800_000_000), .. VarInt(dataLength), 1]));

        await AssertEndsWithoutReservingMemoryAsync(async () => _ = synchronously ? stream.ReadMessage() : await stream.ReadMessageAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 64 * 1024)]
    [InlineData(false, LongLength)]
    [InlineData(true, 0)]
    [InlineData(true, 64 * 1024)]
    [InlineData(true, LongLength)]
    public async Task PacketIsReadWhole(bool synchronously, int dataLength)
    {
        var data = CreateData(dataLength);
        var stream = new MinecraftPacketMessageStream { BaseStream = new ReceivedStream([.. VarInt(data.Length + 1), 0x1A, .. data]) };

        var packet = Assert.IsType<MinecraftBinaryPacket>(synchronously ? stream.ReadPacket() : await stream.ReadPacketAsync(TestContext.Current.CancellationToken));

        Assert.Equal(0x1A, packet.Id);
        Assert.True(packet.Stream.ToArray()[1..].AsSpan().SequenceEqual(data));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task LongCompressedMessageIsReadWhole(bool ionic, bool synchronously, bool compressed)
    {
        var data = CreateData(LongLength);
        var network = new ReceivedStream([]);
        var stream = CreateCompressionStream(ionic, network, compressionThreshold: compressed ? 256 : int.MaxValue);

        await stream.WriteMessageAsync(new CompleteBinaryMessage(MinecraftPacketMessageStream.RecyclableMemoryStreamManager.GetStream(data)), TestContext.Current.CancellationToken);
        network.Rewind();

        var message = synchronously ? stream.ReadMessage() : await stream.ReadMessageAsync(TestContext.Current.CancellationToken);
        Assert.True(message.Stream.ToArray().AsSpan().SequenceEqual(data));
    }

    [Fact]
    public async Task NegativeLengthIsRefused()
    {
        using var destination = MinecraftPacketMessageStream.RecyclableMemoryStreamManager.GetStream();

        Assert.Throws<ArgumentOutOfRangeException>(() => new ReceivedStream([1]).ReadExactly(destination, length: -1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await new ReceivedStream([1]).ReadExactlyAsync(destination, length: -1, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PacketCanBeCanceledWhileItsDataArrives()
    {
        var network = new ReceivedStream([.. VarInt(100), .. new byte[100]]);
        var stream = new MinecraftPacketMessageStream { BaseStream = network };

        await AssertCanBeCanceledAsync(network, async cancellationToken => await stream.ReadPacketAsync(cancellationToken));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1_000_000)]
    [InlineData(true, 0)]
    [InlineData(true, 1_000_000)]
    public async Task CompressedMessageCanBeCanceledWhileItsDataArrives(bool ionic, int dataLength)
    {
        var network = new ReceivedStream([.. VarInt(100), .. VarInt(dataLength), .. new byte[100]]);
        var stream = CreateCompressionStream(ionic, network);

        await AssertCanBeCanceledAsync(network, async cancellationToken => await stream.ReadMessageAsync(cancellationToken));
    }

    [Fact]
    public async Task PacketWhoseDataKeepsArrivingIsNotWaitedForForever()
    {
        using var destination = MinecraftPacketMessageStream.RecyclableMemoryStreamManager.GetStream();
        var network = StandIn.Create<IManualStream>((_, _) => new ValueTask(Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken)));

        // Each part arrives in time, but all of them would take 1,000 seconds
        var timestamp = Stopwatch.GetTimestamp();
        var read = network.ReadExactlyAsync(destination, length: 1_000 * 64 * 1024, TestContext.Current.CancellationToken).AsTask();
        await Assert.ThrowsAsync<StreamTimeoutException>(() => read.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        // Slow connections still get the time to send a large packet
        Assert.True(Stopwatch.GetElapsedTime(timestamp) >= TimeSpan.FromSeconds(15));
    }

    private static async Task AssertCanBeCanceledAsync(ReceivedStream network, Func<CancellationToken, Task> readAsync)
    {
        using var cancellation = new CancellationTokenSource();
        network.DataRequested = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => readAsync(cancellation.Token));
    }

    private static async Task AssertEndsWithoutReservingMemoryAsync(Func<Task> readAsync)
    {
        // The data is already there, so everything runs on this thread.
        var before = GC.GetAllocatedBytesForCurrentThread();
        await Assert.ThrowsAsync<EndOfStreamException>(readAsync);

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 4 * 1024 * 1024);
    }

    private static ICompleteMessageStream CreateCompressionStream(bool ionic, ReceivedStream network, int compressionThreshold = 256)
    {
        return ionic
            ? new IonicZlibCompressionMessageStream { BaseStream = network, CompressionThreshold = compressionThreshold }
            : new SharpZipLibCompressionMessageStream { BaseStream = network, CompressionThreshold = compressionThreshold };
    }

    private static byte[] CreateData(int length)
    {
        var data = new byte[length];
        new Random(1).NextBytes(data);
        return data;
    }

    private static byte[] VarInt(int value)
    {
        var stream = new MemoryStream();
        new MinecraftBuffer(stream).WriteVarInt(value);
        return stream.ToArray();
    }

    private class ReceivedStream : IManualStream, IMessageStreamBase
    {
        private readonly MemoryStream _data = new();

        public ReceivedStream(byte[] data)
        {
            _data.Write(data);
            Rewind();
        }

        public bool CanRead => true;
        public bool CanWrite => true;
        public bool IsAlive => true;
        public Action? DataRequested { get; set; }

        public void Rewind()
        {
            _data.Position = 0;
        }

        public int Read(Span<byte> span)
        {
            return _data.Read(span);
        }

        public ValueTask<int> ReadAsync(Memory<byte> memory, CancellationToken cancellationToken = default)
        {
            return _data.ReadAsync(memory, cancellationToken);
        }

        public void ReadExactly(Span<byte> span)
        {
            _data.ReadExactly(span);
        }

        public ValueTask ReadExactlyAsync(Memory<byte> memory, CancellationToken cancellationToken = default)
        {
            // Lengths are read byte by byte
            if (memory.Length > 1)
                DataRequested?.Invoke();

            return _data.ReadExactlyAsync(memory, cancellationToken);
        }

        public void Write(ReadOnlySpan<byte> span)
        {
            _data.Write(span);
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> memory, CancellationToken cancellationToken = default)
        {
            return _data.WriteAsync(memory, cancellationToken);
        }

        public void Flush() { }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public void Close() { }

        public void Dispose() { }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
