using System;
using System.IO;
using System.Linq;
using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Definitions;
using Void.Minecraft.Network.Registries.PacketId.Mappings;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Clientbound;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets.Serverbound;
using Xunit;

namespace Void.Unit.Tests.Network.Packets;

/// <summary>The packets a game is transferred with, and its cookies, as games of each version read and write them.</summary>
public class TransferPacketTests
{
    private delegate void Writer(ref MinecraftBuffer buffer);

    // The first version with these packets, the last one before their identifiers moved, and the two since
    public static TheoryData<int, int, int> ConfigurationIds => new()
    {
        { ProtocolVersion.MINECRAFT_1_20_5.Value, 0x0A, 0x0B },
        { ProtocolVersion.MINECRAFT_26_2.Value, 0x0A, 0x0B },
        { ProtocolVersion.MINECRAFT_26_3.Value, 0x0B, 0x0C },
        { ProtocolVersion.MINECRAFT_26_4.Value, 0x0B, 0x0C }
    };

    [Theory]
    [MemberData(nameof(ConfigurationIds))]
    public void HasTheIdentifiersOfEachVersion(int protocol, int storeCookieId, int transferId)
    {
        var protocolVersion = ProtocolVersion.Get(protocol);

        Assert.Equal(storeCookieId, PacketIdDefinitions.ClientboundConfigurationStoreCookie.Last(mapping => mapping.ProtocolVersion <= protocolVersion).Id);
        Assert.Equal(transferId, PacketIdDefinitions.ClientboundConfigurationTransfer.Last(mapping => mapping.ProtocolVersion <= protocolVersion).Id);
        Assert.Equal(0x05, PacketIdDefinitions.ClientboundLoginCookieRequest.Last(mapping => mapping.ProtocolVersion <= protocolVersion).Id);
        Assert.Equal(0x04, PacketIdDefinitions.ServerboundLoginCookieResponse.Last(mapping => mapping.ProtocolVersion <= protocolVersion).Id);
    }

    [Fact]
    public void HasNoIdentifiersBeforeGamesKnewThePackets()
    {
        Assert.All<MinecraftPacketIdMapping[]>([PacketIdDefinitions.ClientboundConfigurationStoreCookie, PacketIdDefinitions.ClientboundConfigurationTransfer, PacketIdDefinitions.ClientboundLoginCookieRequest, PacketIdDefinitions.ServerboundLoginCookieResponse], mappings => Assert.Equal(ProtocolVersion.MINECRAFT_1_20_5, mappings[0].ProtocolVersion));
    }

    [Fact]
    public void WritesATransferWithoutPropertiesBefore26_4()
    {
        var packet = new TransferPacket { Host = "a.b", Port = 25565, Properties = { ["key"] = "value" } };

        // The host name with its length, and the port as a number of variable length
        Assert.Equal([3, (byte)'a', (byte)'.', (byte)'b', 0xDD, 0xC7, 0x01], Write((ref MinecraftBuffer buffer) => packet.Encode(ref buffer, ProtocolVersion.MINECRAFT_26_3)));
    }

    [Fact]
    public void WritesATransferWithItsPropertiesSince26_4()
    {
        var packet = new TransferPacket { Host = "a.b", Port = 25565, Properties = { ["k"] = "v" } };

        Assert.Equal([3, (byte)'a', (byte)'.', (byte)'b', 0xDD, 0xC7, 0x01, 1, 1, (byte)'k', 1, (byte)'v'], Write((ref MinecraftBuffer buffer) => packet.Encode(ref buffer, ProtocolVersion.MINECRAFT_26_4)));
    }

    [Theory]
    [InlineData(766, 0)]
    [InlineData(778, 0)]
    [InlineData(778, 2)]
    public void ReadsBackATransferAServerSends(int protocol, int properties)
    {
        var protocolVersion = ProtocolVersion.Get(protocol);
        var sent = Write((ref MinecraftBuffer buffer) =>
        {
            buffer.WriteString("play.example.org");
            buffer.WriteVarInt(25577);

            if (protocolVersion < ProtocolVersion.MINECRAFT_26_4)
                return;

            buffer.WriteVarInt(properties);

            for (var index = 0; index < properties; index++)
            {
                buffer.WriteString($"key{index}");
                buffer.WriteString($"value{index}");
            }
        });

        var buffer = new MinecraftBuffer(new MemoryStream(sent));
        var packet = TransferPacket.Decode(ref buffer, protocolVersion);

        Assert.False(buffer.HasData);
        Assert.Equal("play.example.org", packet.Host);
        Assert.Equal(25577, packet.Port);
        Assert.Equal(properties, packet.Properties.Count);
        Assert.Equal(sent, Write((ref MinecraftBuffer buffer) => packet.Encode(ref buffer, protocolVersion)));
    }

    [Fact]
    public void WritesAQuestionForACookieAsItsKey()
    {
        var packet = new CookieRequestPacket { Key = "a:b" };
        var sent = Write((ref MinecraftBuffer buffer) => packet.Encode(ref buffer, ProtocolVersion.MINECRAFT_1_20_5));

        Assert.Equal([3, (byte)'a', (byte)':', (byte)'b'], sent);

        var buffer = new MinecraftBuffer(new MemoryStream(sent));
        Assert.Equal("a:b", CookieRequestPacket.Decode(ref buffer, ProtocolVersion.MINECRAFT_1_20_5).Key);
    }

    [Fact]
    public void WritesACookieToKeepWithItsLength()
    {
        var packet = new StoreCookiePacket { Key = "a:b", Payload = [7, 8] };
        var sent = Write((ref MinecraftBuffer buffer) => packet.Encode(ref buffer, ProtocolVersion.MINECRAFT_1_20_5));

        Assert.Equal([3, (byte)'a', (byte)':', (byte)'b', 2, 7, 8], sent);

        var buffer = new MinecraftBuffer(new MemoryStream(sent));
        var read = StoreCookiePacket.Decode(ref buffer, ProtocolVersion.MINECRAFT_1_20_5);

        Assert.False(buffer.HasData);
        Assert.Equal("a:b", read.Key);
        Assert.Equal([7, 8], read.Payload);
    }

    [Theory]
    [InlineData(null, new byte[] { 3, (byte)'a', (byte)':', (byte)'b', 0 })]
    [InlineData(new byte[0], new byte[] { 3, (byte)'a', (byte)':', (byte)'b', 1, 0 })]
    [InlineData(new byte[] { 7, 8 }, new byte[] { 3, (byte)'a', (byte)':', (byte)'b', 1, 2, 7, 8 })]
    public void ReadsACookieAGameAnswersOrThatItKeepsNone(byte[]? payload, byte[] sent)
    {
        var buffer = new MinecraftBuffer(new MemoryStream(sent));
        var packet = CookieResponsePacket.Decode(ref buffer, ProtocolVersion.MINECRAFT_1_20_5);

        Assert.False(buffer.HasData);
        Assert.Equal("a:b", packet.Key);
        Assert.Equal(payload, packet.Payload);
        Assert.Equal(sent, Write((ref MinecraftBuffer buffer) => packet.Encode(ref buffer, ProtocolVersion.MINECRAFT_1_20_5)));
    }

    [Theory]
    [InlineData(5120, false)]
    [InlineData(5121, true)]
    public void RefusesACookieLongerThanGamesKeep(int length, bool isRefused)
    {
        var stored = Write((ref MinecraftBuffer buffer) => new StoreCookiePacket { Key = "a:b", Payload = new byte[length] }.Encode(ref buffer, ProtocolVersion.MINECRAFT_1_20_5));
        var answered = Write((ref MinecraftBuffer buffer) => new CookieResponsePacket { Key = "a:b", Payload = new byte[length] }.Encode(ref buffer, ProtocolVersion.MINECRAFT_1_20_5));

        var readStored = () =>
        {
            var buffer = new MinecraftBuffer(new MemoryStream(stored));
            return StoreCookiePacket.Decode(ref buffer, ProtocolVersion.MINECRAFT_1_20_5).Payload.Length;
        };

        var readAnswered = () =>
        {
            var buffer = new MinecraftBuffer(new MemoryStream(answered));
            return CookieResponsePacket.Decode(ref buffer, ProtocolVersion.MINECRAFT_1_20_5).Payload?.Length;
        };

        if (isRefused)
        {
            Assert.Throws<InvalidDataException>(() => readStored());
            Assert.Throws<InvalidDataException>(() => readAnswered());
            return;
        }

        Assert.Equal(length, readStored());
        Assert.Equal(length, readAnswered());
    }

    private static byte[] Write(Writer write)
    {
        using var stream = new MemoryStream();
        var buffer = new MinecraftBuffer(stream);
        write(ref buffer);

        return stream.ToArray();
    }
}
