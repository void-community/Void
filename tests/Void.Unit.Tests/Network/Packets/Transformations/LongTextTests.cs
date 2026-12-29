using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Messages.Packets;
using Void.Minecraft.Network.Registries.Transformations.Extensions;
using Void.Minecraft.Network.Registries.Transformations.Mappings;
using Void.Proxy.Plugins.Common.Network.Messages.Binary;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Packets.Transformations;
using Void.Proxy.Plugins.Common.Network.Registries.Transformations.Mappings;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Xunit;

namespace Void.Unit.Tests.Network.Packets.Transformations;

public class LongTextTests
{
    // Games up to 1.12.2 read texts of up to 32767 characters, and newer ones up to 262144
    [Theory]
    [InlineData(47, 32767)]
    [InlineData(316, 32767)]
    [InlineData(340, 32767)]
    [InlineData(578, 262144)]
    [InlineData(758, 262144)]
    public void ChatMessageStaysReadable(int protocol, int limit)
    {
        var protocolVersion = ProtocolVersion.Get(protocol);
        var json = CreateText(limit);

        using var stream = new MemoryStream();
        var buffer = new MinecraftBuffer(stream);
        buffer.WriteString(json);
        buffer.WriteUnsignedByte(1);

        if (protocolVersion >= ProtocolVersion.MINECRAFT_1_16)
            buffer.WriteUuid(default);

        AssertStaysReadable<ChatMessagePacket>(protocolVersion, NetworkTransformations.ChatMessage, stream, json, limit);
    }

    [Theory]
    [InlineData(759, 262144)]
    [InlineData(764, 262144)]
    public void SystemChatMessageStaysReadable(int protocol, int limit)
    {
        var json = CreateText(limit);

        using var stream = new MemoryStream();
        var buffer = new MinecraftBuffer(stream);
        buffer.WriteString(json);
        buffer.WriteBoolean(false);

        AssertStaysReadable<SystemChatMessagePacket>(ProtocolVersion.Get(protocol), NetworkTransformations.SystemChatMessage, stream, json, limit);
    }

    [Fact]
    public void ReadsNoLongerTextThanTheGame()
    {
        // With the quotes of the JSON text
        Assert.Equal(262144, ReadJsonString(262144 - 2).Length + 2);
        Assert.Throws<IndexOutOfRangeException>(() => ReadJsonString(262144 - 1));

        static string ReadJsonString(int length)
        {
            using var stream = new MemoryStream();
            var buffer = new MinecraftBuffer(stream);
            buffer.WriteString($"\"{new string('a', length)}\"");
            stream.Position = 0;

            return $"{new MinecraftBuffer(stream).ReadJsonString()}";
        }
    }

    // A stack that overflows ends the whole proxy
    [Fact]
    public void LongTextIsNotWrittenThroughTheStack()
    {
        var thread = new Thread(() =>
        {
            var buffer = new MinecraftBuffer(new MemoryStream());
            buffer.WriteString(new string('한', 262144));
        }, maxStackSize: 512 * 1024);

        thread.Start();
        thread.Join();
    }

    // As long as the limit allows, in parts, because the proxy converts texts to NBT, where one string can't be longer than 65535 bytes
    private static string CreateText(int limit)
    {
        const int partLength = 10_000;

        var parts = Enumerable.Repeat($$"""{"text":"{{new string('я', partLength)}}"}""", limit / (partLength + 20));
        return $$"""{"text":"","extra":[{{string.Join(',', parts)}}]}""";
    }

    // Reads the packet as the proxy does, and writes it back for the same version
    private static void AssertStaysReadable<TPacket>(ProtocolVersion protocolVersion, PacketTransformation[] transformations, MemoryStream stream, string json, int limit) where TPacket : class, IMinecraftClientboundPacket<TPacket>
    {
        using var upgraded = Transform<TPacket>(protocolVersion, transformations, TransformationType.Upgrade, stream);
        var source = new MinecraftBuffer(upgraded);
        using var packet = TPacket.Decode(ref source, ProtocolVersion.Latest);

        using var encoded = new MemoryStream();
        var destination = new MinecraftBuffer(encoded);
        packet.Encode(ref destination, ProtocolVersion.Latest);

        using var downgraded = Transform<TPacket>(protocolVersion, transformations, TransformationType.Downgrade, encoded);
        var written = new MinecraftBuffer(downgraded).ReadString(limit);

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(written)), written[..100]);
    }

    private static MemoryStream Transform<TPacket>(ProtocolVersion protocolVersion, PacketTransformation[] transformations, TransformationType type, MemoryStream stream) where TPacket : IMinecraftPacket
    {
        var registry = new MinecraftPacketMessageStream().Registries.PacketTransformationsSystem.All;
        registry.RegisterTransformations<TPacket>(protocolVersion, transformations.SelectMany(transformation => transformation.Mappings));

        var wrapper = new MinecraftBinaryPacketWrapper(new MinecraftBinaryPacket(0, stream));

        if (registry.TryGetFor(typeof(TPacket), type, out var registered))
        {
            foreach (var transformation in registered)
            {
                stream.Position = 0;
                transformation(wrapper);
                wrapper.Reset();
            }
        }

        stream.Position = 0;

        var output = new MemoryStream();
        var buffer = new MinecraftBuffer(output);
        wrapper.WriteProcessedValues(ref buffer);
        output.Position = 0;

        return output;
    }
}
