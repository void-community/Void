using System;
using System.IO;
using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Messages.Packets;
using Void.Minecraft.Network.Registries.PacketId.Extensions;
using Void.Minecraft.Network.Registries.PacketId.Mappings;
using Void.Proxy.Plugins.Common.Network.Registries.PacketId;
using Xunit;

namespace Void.Unit.Tests.Network.Registries;

public class MinecraftPacketIdRegistryTests
{
    [Fact]
    public void PacketWithAnotherDecodeMethodIsRead()
    {
        var registry = new MinecraftPacketIdRegistry();
        registry.AddPackets(new System.Collections.Generic.Dictionary<MinecraftPacketIdMapping[], Type> { [[new(0x05, ProtocolVersion.Oldest)]] = typeof(OverloadedPacket) }, ProtocolVersion.Latest);

        Assert.True(registry.TryCreateDecoder(0x05, out _, out var decoder));

        var buffer = new MinecraftBuffer(new MemoryStream([42]));
        Assert.Equal(42, Assert.IsType<OverloadedPacket>(decoder(ref buffer, ProtocolVersion.Latest)).Value);
    }

    [Fact]
    public void PacketCanBeRegisteredAgainWithTheSameId()
    {
        var registry = new MinecraftPacketIdRegistry();
        registry.RegisterPacket<OverloadedPacket>(ProtocolVersion.Latest, new MinecraftPacketIdMapping(0x05, ProtocolVersion.Oldest));
        registry.RegisterPacket<OverloadedPacket>(ProtocolVersion.Latest, new MinecraftPacketIdMapping(0x05, ProtocolVersion.Oldest));

        Assert.Equal([typeof(OverloadedPacket)], registry.PacketTypes);
        var exception = Assert.Throws<ArgumentException>(() => registry.RegisterPacket<OverloadedPacket>(ProtocolVersion.Latest, new MinecraftPacketIdMapping(0x06, ProtocolVersion.Oldest)));
        Assert.Contains("already has packet Id 5", exception.Message);
        Assert.False(registry.TryGetType(0x06, out _));
        Assert.Throws<ArgumentException>(() => registry.RegisterPacket<IMinecraftPacket>(ProtocolVersion.Latest, new MinecraftPacketIdMapping(0x05, ProtocolVersion.Oldest)));
    }

    private class OverloadedPacket : IMinecraftServerboundPacket<OverloadedPacket>
    {
        public required byte Value { get; init; }

        public static OverloadedPacket Decode(byte[] data)
        {
            var buffer = new MinecraftBuffer(new MemoryStream(data));
            return Decode(ref buffer, ProtocolVersion.Latest);
        }

        public static OverloadedPacket Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
        {
            return new OverloadedPacket { Value = buffer.ReadUnsignedByte() };
        }

        public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
        {
            buffer.WriteUnsignedByte(Value);
        }

        public void Dispose()
        {
            GC.SuppressFinalize(this);
        }
    }
}
