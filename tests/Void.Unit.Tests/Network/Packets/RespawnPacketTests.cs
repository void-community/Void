using System.Collections.Generic;
using System.IO;
using System.Linq;
using Void.Minecraft.Buffers;
using Void.Minecraft.Nbt.Tags;
using Void.Minecraft.Network;
using Void.Minecraft.World;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1.Packets.Clientbound;
using Xunit;

namespace Void.Unit.Tests.Network.Packets;

public class RespawnPacketTests
{
    public static IEnumerable<object[]> ProtocolVersions => Plugin.SupportedVersions.Select(protocolVersion => new object[] { protocolVersion });

    [Theory]
    [MemberData(nameof(ProtocolVersions))]
    public void ReadsWhatServersOfEveryVersionSend(ProtocolVersion protocolVersion)
    {
        var sent = Write((ref MinecraftBuffer buffer) => WriteAsServersDo(ref buffer, protocolVersion));

        var buffer = new MinecraftBuffer(new MemoryStream(sent));
        var packet = RespawnPacket.Decode(ref buffer, protocolVersion);

        Assert.False(buffer.HasData);
        Assert.Equal(1, packet.Gamemode);
        Assert.Equal(sent, Write((ref MinecraftBuffer buffer) => packet.Encode(ref buffer, protocolVersion)));

        if (protocolVersion < ProtocolVersion.MINECRAFT_1_16)
        {
            Assert.Equal(-1, packet.Dimension);
            Assert.Equal("flat", packet.LevelType);
            return;
        }

        Assert.Equal(2, packet.PreviousGamemode);
        Assert.Equal(HasDimensionData(protocolVersion) ? "minecraft:the_nether" : "minecraft:overworld_caves", packet.DimensionInfo?.RegistryIdentifier);
        Assert.True(packet.DimensionInfo?.IsFlat);
        Assert.Equal(protocolVersion >= ProtocolVersion.MINECRAFT_1_19_3 ? 3 : 1, packet.DataToKeep);
    }

    // These versions send the dimension type itself instead of its name
    private static bool HasDimensionData(ProtocolVersion protocolVersion)
    {
        return protocolVersion >= ProtocolVersion.MINECRAFT_1_16_2 && protocolVersion < ProtocolVersion.MINECRAFT_1_19;
    }

    // The fields in the order of the wiki's "Respawn" for each version.
    private static void WriteAsServersDo(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
    {
        if (protocolVersion < ProtocolVersion.MINECRAFT_1_16)
            buffer.WriteInt(-1);
        else if (HasDimensionData(protocolVersion))
            buffer.WriteTag(new NbtCompound { ["natural"] = new NbtByte(1) });
        else
            buffer.WriteString("minecraft:overworld_caves");

        if (protocolVersion >= ProtocolVersion.MINECRAFT_1_16)
            buffer.WriteString("minecraft:the_nether");

        if (protocolVersion <= ProtocolVersion.MINECRAFT_1_13_2)
            buffer.WriteUnsignedByte(3);

        if (protocolVersion >= ProtocolVersion.MINECRAFT_1_15)
            buffer.WriteLong(123);

        buffer.WriteUnsignedByte(1);

        if (protocolVersion < ProtocolVersion.MINECRAFT_1_16)
        {
            buffer.WriteString("flat");
            return;
        }

        buffer.WriteUnsignedByte(2);
        buffer.WriteBoolean(false);
        buffer.WriteBoolean(true);
        buffer.WriteUnsignedByte((byte)(protocolVersion >= ProtocolVersion.MINECRAFT_1_19_3 ? 3 : 1));

        if (protocolVersion >= ProtocolVersion.MINECRAFT_1_19)
        {
            buffer.WriteBoolean(true);
            buffer.WriteString("minecraft:overworld");
            buffer.WriteLong(456);
        }

        if (protocolVersion >= ProtocolVersion.MINECRAFT_1_20)
            buffer.WriteVarInt(5);
    }

    private static byte[] Write(WriteAction write)
    {
        using var stream = new MemoryStream();
        var buffer = new MinecraftBuffer(stream);
        write(ref buffer);

        return stream.ToArray();
    }

    private delegate void WriteAction(ref MinecraftBuffer buffer);
}
