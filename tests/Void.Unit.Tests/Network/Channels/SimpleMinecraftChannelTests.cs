using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.IO;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Network.Streams;
using Void.Proxy.Api.Network.Streams.Manual;
using Void.Proxy.Plugins.Common.Network.Channels;
using Void.Proxy.Plugins.Common.Network.Messages.Binary;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Streams.Compression;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Network.Channels;

public class SimpleMinecraftChannelTests
{
    [Fact]
    public async Task MessageWhoseWriteIsCancelledHalfwayIsWrittenWhole()
    {
        // A message is sent in several writes, its lengths first. If one write is cut short, the other side reads the rest of the
        // connection starting in the middle of a message.
        var written = new List<byte>();
        var stall = new TaskCompletionSource();
        var writes = 0;

        var network = StandIn.Create<IStallingStream>((method, arguments) => method.Name switch
        {
            "get_CanWrite" => true,
            nameof(IManualStream.WriteAsync) when arguments is [ReadOnlyMemory<byte> memory, CancellationToken cancellationToken] => WriteAsync(memory.ToArray(), cancellationToken),
            _ => null
        });

        var channel = new SimpleMinecraftChannel(new IonicZlibCompressionMessageStream { BaseStream = network });
        using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var write = channel.WriteMessageAsync(new CompleteBinaryMessage(new RecyclableMemoryStreamManager().GetStream([1, 2, 3])), cancellationTokenSource.Token).AsTask();

        while (Volatile.Read(ref writes) < 2)
            await Task.Delay(10, TestContext.Current.CancellationToken);

        await cancellationTokenSource.CancelAsync();
        stall.SetResult();
        await write;

        Assert.Equal([4, 0, 1, 2, 3], written);

        async ValueTask WriteAsync(byte[] bytes, CancellationToken cancellationToken)
        {
            // The network accepts the first write at once and blocks on the next one, like a socket whose buffer is full.
            if (Interlocked.Increment(ref writes) > 1)
                await stall.Task.WaitAsync(cancellationToken);

            lock (written)
                written.AddRange(bytes);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PacketNoLongerRegisteredIsUnregisteredOnlyWhileChannelIsOpen(bool open)
    {
        // A player that is kicked because its protocol unloads is closed before the protocol removes its packets. A plugin may still send
        // it a packet in that time.
        var network = StandIn.Create<IStallingStream>((method, _) => method.Name is "get_CanWrite" ? open : null);
        var channel = new SimpleMinecraftChannel(new MinecraftPacketMessageStream { BaseStream = network });

        var write = channel.WriteMessageAsync(new KeepAliveRequestPacket { Id = 1 }, TestContext.Current.CancellationToken).AsTask();

        if (open)
            await Assert.ThrowsAsync<InvalidOperationException>(() => write);
        else
            await Assert.ThrowsAsync<StreamClosedException>(() => write);
    }

    public interface IStallingStream : IManualStream, IMessageStreamBase;
}
