using System;
using System.IO;
using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Profiles;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1.Packets.Serverbound;
using Xunit;

namespace Void.Unit.Tests.Network.Packets;

public class KeyedChatCommandPacketTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(8, 3)]
    [InlineData(1, 1)]
    [InlineData(0, 5)]
    public void ReadsBackACommandWithAnyNumberOfSignaturesAndPreviousMessages(int argumentSignatures, int previousMessages)
    {
        AssertReadsBack(ProtocolVersion.MINECRAFT_1_19_1, argumentSignatures, previousMessages);
    }

    [Fact]
    public void ReadsBackACommandWithALastMessage()
    {
        AssertReadsBack(ProtocolVersion.MINECRAFT_1_19_1, argumentSignatures: 1, previousMessages: 1, hasLastMessage: true);
    }

    [Fact]
    public void RefusesMorePreviousMessagesThanTheGameSends()
    {
        Assert.Throws<Exception>(() =>
        {
            var buffer = new MinecraftBuffer(new MemoryStream(Write(ProtocolVersion.MINECRAFT_1_19_1, salt: 42, argumentSignatures: 0, previousMessages: 6)));
            KeyedChatCommandPacket.Decode(ref buffer, ProtocolVersion.MINECRAFT_1_19_1);
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void ReadsBackACommandWithoutPreviousMessagesOnMinecraft1_19(int argumentSignatures)
    {
        AssertReadsBack(ProtocolVersion.MINECRAFT_1_19, argumentSignatures, previousMessages: 0);
    }

    [Theory]
    [InlineData(0L, 0, 0, false)]
    [InlineData(1L, 0, 0, true)]
    [InlineData(0L, 1, 0, true)]
    [InlineData(0L, 0, 1, true)]
    public void IsSignedWithASaltASignatureOrAPreviousMessage(long salt, int argumentSignatures, int previousMessages, bool isSigned)
    {
        var buffer = new MinecraftBuffer(new MemoryStream(Write(ProtocolVersion.MINECRAFT_1_19_1, salt, argumentSignatures, previousMessages)));

        Assert.Equal(isSigned, KeyedChatCommandPacket.Decode(ref buffer, ProtocolVersion.MINECRAFT_1_19_1).IsSigned);
    }

    private static void AssertReadsBack(ProtocolVersion protocolVersion, int argumentSignatures, int previousMessages, bool hasLastMessage = false)
    {
        var sent = Write(protocolVersion, salt: 42, argumentSignatures, previousMessages, hasLastMessage);
        var buffer = new MinecraftBuffer(new MemoryStream(sent));
        var packet = KeyedChatCommandPacket.Decode(ref buffer, protocolVersion);

        Assert.False(buffer.HasData);
        Assert.Equal(argumentSignatures, packet.Arguments.Count);
        Assert.Equal(previousMessages, packet.PreviousMessages.Length);
        Assert.Equal(hasLastMessage, packet.LastMessage.Value is not null);

        var stream = new MemoryStream();
        var output = new MinecraftBuffer(stream);
        packet.Encode(ref output, protocolVersion);

        Assert.Equal(sent, stream.ToArray());
    }

    private static byte[] Write(ProtocolVersion protocolVersion, long salt, int argumentSignatures, int previousMessages, bool hasLastMessage = false)
    {
        var stream = new MemoryStream();
        var buffer = new MinecraftBuffer(stream);

        buffer.WriteString("msg Steve hello");
        buffer.WriteLong(1_671_000_000_000);
        buffer.WriteLong(salt);
        buffer.WriteVarInt(argumentSignatures);

        for (var i = 0; i < argumentSignatures; i++)
        {
            buffer.WriteString($"argument{i}");
            buffer.WriteVarInt(2);
            buffer.Write([1, (byte)i]);
        }

        buffer.WriteBoolean(false);

        if (protocolVersion < ProtocolVersion.MINECRAFT_1_19_1)
            return stream.ToArray();

        buffer.WriteVarInt(previousMessages);

        for (var i = 0; i < previousMessages; i++)
        {
            buffer.WriteUuid(Uuid.CreateOfflinePlayer($"Player{i}"));
            buffer.WriteVarInt(2);
            buffer.Write([2, (byte)i]);
        }

        buffer.WriteBoolean(hasLastMessage);

        if (hasLastMessage)
        {
            buffer.WriteUuid(Uuid.CreateOfflinePlayer("Alex"));
            buffer.WriteVarInt(2);
            buffer.Write([3, 3]);
        }

        return stream.ToArray();
    }
}
