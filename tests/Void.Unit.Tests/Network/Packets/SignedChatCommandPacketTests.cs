using System;
using System.IO;
using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Xunit;
using LatestPacket = Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Serverbound.SignedChatCommandPacket;
using OlderPacket = Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1.Packets.Serverbound.SignedChatCommandPacket;

namespace Void.Unit.Tests.Network.Packets;

public class SignedChatCommandPacketTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public void ReadsBackACommandWithAsManySignaturesAsTheGameAllows(int argumentSignatures)
    {
        var sent = Write(argumentSignatures, argumentSignatures);

        var olderBuffer = new MinecraftBuffer(new MemoryStream(sent));
        var olderOutput = new MemoryStream();
        var olderOutputBuffer = new MinecraftBuffer(olderOutput);
        OlderPacket.Decode(ref olderBuffer, ProtocolVersion.MINECRAFT_1_20).Encode(ref olderOutputBuffer, ProtocolVersion.MINECRAFT_1_20);
        Assert.Equal(sent, olderOutput.ToArray());

        var latestBuffer = new MinecraftBuffer(new MemoryStream(sent));
        var latestOutput = new MemoryStream();
        var latestOutputBuffer = new MinecraftBuffer(latestOutput);
        LatestPacket.Decode(ref latestBuffer, ProtocolVersion.MINECRAFT_1_21).Encode(ref latestOutputBuffer, ProtocolVersion.MINECRAFT_1_21);
        Assert.Equal(sent, latestOutput.ToArray());
    }

    [Theory]
    [InlineData(9)]
    [InlineData(20_000_000)]
    public void RefusesMoreSignaturesWithoutReservingMemoryForThem(int argumentSignatures)
    {
        var sent = Write(argumentSignatures, writtenSignatures: 0);
        var allocated = GC.GetAllocatedBytesForCurrentThread();

        Assert.Contains("Too many argument signatures", Assert.ThrowsAny<Exception>(() => DecodeOlder(sent)).Message);
        Assert.Contains("Too many argument signatures", Assert.ThrowsAny<Exception>(() => DecodeLatest(sent)).Message);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - allocated, 0, 1024 * 1024);
    }

    private static void DecodeOlder(byte[] data)
    {
        var buffer = new MinecraftBuffer(new MemoryStream(data));
        OlderPacket.Decode(ref buffer, ProtocolVersion.MINECRAFT_1_20);
    }

    private static void DecodeLatest(byte[] data)
    {
        var buffer = new MinecraftBuffer(new MemoryStream(data));
        LatestPacket.Decode(ref buffer, ProtocolVersion.MINECRAFT_1_21);
    }

    private static byte[] Write(int argumentSignatures, int writtenSignatures)
    {
        var stream = new MemoryStream();
        var buffer = new MinecraftBuffer(stream);

        buffer.WriteString("msg Steve hello");
        buffer.WriteLong(1_671_000_000_000);
        buffer.WriteLong(42);
        buffer.WriteVarInt(argumentSignatures);

        for (var i = 0; i < writtenSignatures; i++)
        {
            buffer.WriteString($"argument{i}");
            buffer.Write(new byte[256]);
        }

        buffer.WriteVarInt(1);
        buffer.Write([1, 2, 3]);

        return stream.ToArray();
    }
}
