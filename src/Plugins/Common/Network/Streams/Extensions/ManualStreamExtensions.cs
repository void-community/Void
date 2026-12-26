using System.Buffers;
using System.Diagnostics;
using Microsoft.IO;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Network.Streams.Manual;

namespace Void.Proxy.Plugins.Common.Network.Streams.Extensions;

public static class ManualStreamExtensions
{
    private const int MaxChunkLength = 64 * 1024;

    // As long as a network stream waits for one read. No chunk is started after it, so a message takes at most twice as long.
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);

    // The other side only announces the length, so memory is reserved for one chunk at a time, as the data arrives.
    public static void ReadExactly(this IManualStream stream, RecyclableMemoryStream destination, int length)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(length, MaxChunkLength));

        while (length > 0)
        {
            var chunk = buffer.AsSpan(0, Math.Min(length, buffer.Length));

            stream.ReadExactly(chunk);
            destination.Write(chunk);
            length -= chunk.Length;
        }

        ArrayPool<byte>.Shared.Return(buffer);
    }

    public static async ValueTask ReadExactlyAsync(this IManualStream stream, RecyclableMemoryStream destination, int length, CancellationToken cancellationToken = default)
    {
        var timestamp = Stopwatch.GetTimestamp();
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(length, MaxChunkLength));

        while (length > 0)
        {
            if (Stopwatch.GetElapsedTime(timestamp) > ReadTimeout)
                throw new StreamTimeoutException(Operation.Read);

            var chunk = buffer.AsMemory(0, Math.Min(length, buffer.Length));

            await stream.ReadExactlyAsync(chunk, cancellationToken);
            destination.Write(chunk.Span);
            length -= chunk.Length;
        }

        ArrayPool<byte>.Shared.Return(buffer);
    }

    public static int ReadVarInt(this IManualStream stream)
    {
        var numRead = 0;
        var result = 0;
        byte read;
        Span<byte> buffer = stackalloc byte[1];

        do
        {
            stream.ReadExactly(buffer);

            read = buffer[0];
            var value = read & 0b01111111;
            result |= value << 7 * numRead;

            numRead++;
            if (numRead > 5)
                throw new InvalidOperationException("VarInt is too big");
        } while ((read & 0b10000000) != 0);

        return result;
    }

    public static async ValueTask<int> ReadVarIntAsync(this IManualStream stream, CancellationToken cancellationToken = default)
    {
        var numRead = 0;
        var result = 0;
        byte read;
        byte[] buffer = [0];

        do
        {
            await stream.ReadExactlyAsync(buffer, cancellationToken);

            read = buffer[0];
            var value = read & 0b01111111;
            result |= value << 7 * numRead;

            numRead++;
            if (numRead > 5)
                throw new InvalidOperationException("VarInt is too big");
        } while ((read & 0b10000000) != 0);

        return result;
    }

    public static void WriteVarInt(this IManualStream stream, int value)
    {
        var unsigned = (uint)value;
        Span<byte> buffer = stackalloc byte[5];
        var idx = 0;

        do
        {
            var temp = (byte)(unsigned & 127);

            unsigned >>= 7;

            if (unsigned != 0)
                temp |= 128;

            buffer[idx++] = temp;
        } while (unsigned != 0);

        stream.Write(buffer[..idx]);
    }

    public static async ValueTask WriteVarIntAsync(this IManualStream stream, int value, CancellationToken cancellationToken = default)
    {
        var unsigned = (uint)value;
        var buffer = ArrayPool<byte>.Shared.Rent(5);
        var idx = 0;

        do
        {
            var temp = (byte)(unsigned & 127);

            unsigned >>= 7;

            if (unsigned != 0)
                temp |= 128;

            buffer[idx++] = temp;
        } while (unsigned != 0);

        await stream.WriteAsync(buffer.AsMemory(0, idx), cancellationToken);
        ArrayPool<byte>.Shared.Return(buffer);
    }
}
