using System;
using System.IO;
using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;
using Xunit;

namespace Void.Unit.Tests.Network.Packets;

public class SignedChatCommandPacketTests
{
    // One version of each protocol plugin that reads the packet
    private static readonly ProtocolVersion[] ProtocolVersions = [ProtocolVersion.MINECRAFT_1_20, ProtocolVersion.MINECRAFT_1_21];

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public void ReadsBackACommandWithAsManySignaturesAsTheGameAllows(int argumentSignatures)
    {
        var sent = Write(argumentSignatures, argumentSignatures);

        foreach (var protocolVersion in ProtocolVersions)
        {
            var buffer = new MinecraftBuffer(new MemoryStream(sent));
            var output = new MemoryStream();
            var outputBuffer = new MinecraftBuffer(output);
            SignedChatCommandPacket.Decode(ref buffer, protocolVersion).Encode(ref outputBuffer, protocolVersion);
            Assert.Equal(sent, output.ToArray());
        }
    }

    [Theory]
    [InlineData(9)]
    [InlineData(20_000_000)]
    public void RefusesMoreSignaturesWithoutReservingMemoryForThem(int argumentSignatures)
    {
        var sent = Write(argumentSignatures, writtenSignatures: 0);
        var allocated = GC.GetAllocatedBytesForCurrentThread();

        foreach (var protocolVersion in ProtocolVersions)
            Assert.Contains("Too many argument signatures", Assert.ThrowsAny<Exception>(() => Decode(sent, protocolVersion)).Message);

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - allocated, 0, 1024 * 1024);
    }

    private static void Decode(byte[] data, ProtocolVersion protocolVersion)
    {
        var buffer = new MinecraftBuffer(new MemoryStream(data));
        SignedChatCommandPacket.Decode(ref buffer, protocolVersion);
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
