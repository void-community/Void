using System;
using System.IO;
using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Exceptions;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Components.Text;
using Void.Minecraft.Components.Text.Properties;
using Void.Minecraft.Components.Text.Properties.Content;
using Void.Minecraft.Nbt.Tags;
using Void.Minecraft.Profiles;
using Xunit;

namespace Void.Unit.Tests.Buffers;

public class ReadMinecraftBufferExtensionsTests
{
    [Fact]
    public void ReadIntArray_ReadsNoMoreThanTheBufferHolds()
    {
        Assert.Equal([1, 2], ReadIntArray([2, 0, 0, 0, 1, 0, 0, 0, 2]));
        AssertRefusesWithoutAllocating(ReadIntArray, [3, 0, 0, 0, 1, 0, 0, 0, 2]);
        AssertRefusesWithoutAllocating(ReadIntArray, [0xFF, 0xFF, 0xFF, 0x7F, 0, 0, 0, 1]);

        // 500,000 numbers, but the last one is cut off
        AssertRefusesWithoutAllocating(ReadIntArray, [0xA0, 0xC2, 0x1E, .. new byte[1_999_999]]);

        static int[] ReadIntArray(byte[] bytes)
        {
            var buffer = new BufferSpan(bytes);
            return buffer.ReadIntArray().ToArray();
        }
    }

    [Fact]
    public void ReadPropertyArray_ReadsNoMoreThanTheBufferHolds()
    {
        foreach (var readPropertyArray in new Func<byte[], Property[]>[] { ReadFromSpan, ReadFromStream })
        {
            // The end of Login Success for a player without properties
            Assert.Empty(readPropertyArray([0]));

            // Properties with an empty name and value, and without a signature
            Assert.Equal(2, readPropertyArray([2, 0, 0, 0, 0, 0, 0]).Length);
            AssertRefusesWithoutAllocating(readPropertyArray, [3, 0, 0, 0, 0, 0, 0]);
            AssertRefusesWithoutAllocating(readPropertyArray, [0xFF, 0xFF, 0xFF, 0x7F, 0, 0, 0]);

            // 2,000,000 properties, but one byte less follows
            AssertRefusesWithoutAllocating(readPropertyArray, [0x80, 0x89, 0x7A, .. new byte[1_999_999]]);
        }

        static Property[] ReadFromSpan(byte[] bytes)
        {
            var buffer = new BufferSpan(bytes);
            return buffer.ReadPropertyArray().ToArray();
        }

        static Property[] ReadFromStream(byte[] bytes)
        {
            var buffer = new MinecraftBuffer(new MemoryStream(bytes));
            return buffer.ReadPropertyArray();
        }
    }

    // Packets from the network are read from a stream
    [Fact]
    public void ReadFromStream_ReadsNoMoreThanTheBufferHolds()
    {
        Assert.Equal("ab", ReadString([2, (byte)'a', (byte)'b']));
        AssertRefusesWithoutAllocating(ReadString, [3, (byte)'a', (byte)'b']);
        AssertRefusesWithoutAllocating(ReadString, [0xFF, 0xFF, 0xFF, 0x7F, (byte)'a', (byte)'b']);

        static string ReadString(byte[] bytes)
        {
            var buffer = new MinecraftBuffer(new MemoryStream(bytes));
            return buffer.ReadString();
        }
    }

    private static void AssertRefusesWithoutAllocating<T>(Func<byte[], T> read, byte[] bytes)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<EndOfBufferException>(() => { read(bytes); });

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1024 * 1024);
    }

    [Fact]
    public void ReadUnsignedByte_ReturnsExpected()
    {
        Span<byte> data = stackalloc byte[1];
        var buffer = new BufferSpan(data);

        buffer.WriteUnsignedByte(0x42);
        buffer.Position = 0;

        var result = buffer.ReadUnsignedByte();

        Assert.Equal(0x42, result);
    }

    [Fact]
    public void ReadBoolean_ReadsTrueFalse()
    {
        Span<byte> data = stackalloc byte[2];
        var buffer = new BufferSpan(data);

        buffer.WriteBoolean(true);
        buffer.WriteBoolean(false);
        buffer.Position = 0;

        Assert.True(buffer.ReadBoolean());
        Assert.False(buffer.ReadBoolean());
    }

    [Fact]
    public void ReadVarInt_RoundTripsMultipleValues()
    {
        Span<byte> data = stackalloc byte[10];
        var buffer = new BufferSpan(data);

        buffer.WriteVarInt(300);
        buffer.WriteVarInt(-123);
        buffer.Position = 0;

        Assert.Equal(300, buffer.ReadVarInt());
        Assert.Equal(-123, buffer.ReadVarInt());
    }

    [Fact]
    public void ReadVarLong_RoundTrips()
    {
        Span<byte> data = stackalloc byte[16];
        var buffer = new BufferSpan(data);

        buffer.WriteVarLong(1234567890123L);
        buffer.Position = 0;

        Assert.Equal(1234567890123L, buffer.ReadVarLong());
    }

    [Fact]
    public void ReadShortVariants_RoundTrips()
    {
        Span<byte> data = stackalloc byte[8];
        var buffer = new BufferSpan(data);

        buffer.WriteUnsignedShort(65000);
        buffer.WriteShort(-12345);
        buffer.WriteVarShort(200000);
        buffer.Position = 0;

        Assert.Equal((ushort)65000, buffer.ReadUnsignedShort());
        Assert.Equal(-12345, buffer.ReadShort());
        Assert.Equal(200000, buffer.ReadVarShort());
    }

    [Fact]
    public void ReadIntAndLong_RoundTrips()
    {
        Span<byte> data = stackalloc byte[12];
        var buffer = new BufferSpan(data);

        buffer.WriteInt(int.MinValue);
        buffer.WriteLong(long.MaxValue);
        buffer.Position = 0;

        Assert.Equal(int.MinValue, buffer.ReadInt());
        Assert.Equal(long.MaxValue, buffer.ReadLong());
    }

    [Fact]
    public void ReadFloatAndDouble_RoundTrips()
    {
        Span<byte> data = stackalloc byte[12];
        var buffer = new BufferSpan(data);

        buffer.WriteFloat(123.5f);
        buffer.WriteDouble(456.25d);
        buffer.Position = 0;

        Assert.Equal(123.5f, buffer.ReadFloat());
        Assert.Equal(456.25d, buffer.ReadDouble());
    }

    [Fact]
    public void ReadString_RoundTrips()
    {
        Span<byte> data = stackalloc byte[32];
        var buffer = new BufferSpan(data);

        buffer.WriteString("minecraft");
        buffer.Position = 0;

        Assert.Equal("minecraft", buffer.ReadString());
    }

    [Fact]
    public void ReadUuid_UsesCanonicalProtocolBytes()
    {
        Span<byte> data = stackalloc byte[16];
        var buffer = new BufferSpan(data);
        var uuid = Uuid.Parse("11223344-5566-7788-99aa-bbccddeeff00");
        ReadOnlySpan<byte> expected =
        [
            0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88,
            0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff, 0x00
        ];

        buffer.WriteUuid(uuid);
        Assert.True(data.SequenceEqual(expected));

        buffer.Position = 0;

        Assert.Equal(uuid, buffer.ReadUuid());
    }

    [Fact]
    public void ReadUuidAsIntArray_UsesCanonicalProtocolBytes()
    {
        Span<byte> data = stackalloc byte[16];
        var buffer = new BufferSpan(data);
        var uuid = Uuid.Parse("11223344-5566-7788-99aa-bbccddeeff00");
        ReadOnlySpan<byte> expected =
        [
            0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88,
            0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff, 0x00
        ];

        buffer.WriteUuidAsIntArray(uuid);
        Assert.True(data.SequenceEqual(expected));

        buffer.Position = 0;

        Assert.Equal(uuid, buffer.ReadUuidAsIntArray());
    }

    [Fact]
    public void ReadProperty_RoundTrips()
    {
        Span<byte> data = stackalloc byte[64];
        var buffer = new BufferSpan(data);
        var property = new Property("name", "value", true, "sig");

        buffer.WriteProperty(property);
        buffer.Position = 0;

        var result = buffer.ReadProperty();
        Assert.Equal(property, result);
    }

    [Fact]
    public void ReadPropertyArray_RoundTrips()
    {
        Span<byte> data = stackalloc byte[128];
        var buffer = new BufferSpan(data);
        var properties = new[]
        {
            new Property("n1", "v1"),
            new Property("n2", "v2", true, "s2")
        };

        buffer.WritePropertyArray(properties);
        buffer.Position = 0;

        var result = buffer.ReadPropertyArray();
        Assert.Equal(properties, result);
    }

    [Fact]
    public void Dump_DoesNotAffectPosition()
    {
        Span<byte> data = stackalloc byte[8];
        var buffer = new BufferSpan(data);
        buffer.WriteInt(123);
        buffer.WriteInt(456);
        buffer.Position = 4;

        var dump = buffer.Dump();

        Assert.Equal(8, dump.Length);
        Assert.Equal(4, buffer.Position);
    }

    [Fact]
    public void ReadToEnd_ReadsRemainingBytes()
    {
        Span<byte> data = stackalloc byte[] { 1, 2, 3, 4, 5 };
        var buffer = new BufferSpan(data);
        buffer.Position = 1;

        var remaining = buffer.ReadToEnd();

        Span<byte> expected = stackalloc byte[] { 2, 3, 4, 5 };
        Assert.True(remaining.SequenceEqual(expected));
        Assert.Equal(5, buffer.Position);
    }

    [Fact]
    public void ReadComponent_LegacyText_RoundTrips()
    {
        Span<byte> data = stackalloc byte[64];
        var buffer = new BufferSpan(data);
        var component = new Component(new TextContent("hello"), Children.Default, Formatting.Default, Interactivity.Default);

        buffer.WriteComponent(component);
        buffer.Position = 0;

        var read = buffer.ReadComponent();
        Assert.Equal("hello", read.AsText);
    }

    [Fact]
    public void ReadVarIntArray_ReadsNoMoreThanTheBufferHolds()
    {
        var buffer = new BufferSpan([2, 1, 2]);
        Assert.Equal([1, 2], buffer.ReadVarIntArray().ToArray());

        var allocated = GC.GetAllocatedBytesForCurrentThread();

        Assert.Throws<EndOfBufferException>(() =>
        {
            // 268,435,455 numbers, but only two follow
            var shorterBuffer = new BufferSpan([0xFF, 0xFF, 0xFF, 0x7F, 1, 2]);
            shorterBuffer.ReadVarIntArray();
        });

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - allocated, 0, 1024 * 1024);
    }

    [Fact]
    public void ReadTag_RoundTripsCompound()
    {
        Span<byte> data = stackalloc byte[128];
        var buffer = new BufferSpan(data);
        var compound = new NbtCompound
        {
            ["name"] = new NbtString("value")
        };

        buffer.WriteTag(compound);
        buffer.Position = 0;

        var result = buffer.ReadTag();

        Assert.Equal(compound.ToString(), result.ToString());
    }

    [Fact]
    public void Read_ReadsExactBytesAndAdvances()
    {
        Span<byte> data = stackalloc byte[10];
        var buffer = new BufferSpan(data);

        buffer.Write([1, 2, 3, 4, 5]);
        buffer.Position = 0;

        var slice = buffer.Read(3);

        Span<byte> expected = stackalloc byte[] { 1, 2, 3 };
        Assert.True(slice.SequenceEqual(expected));
        Assert.Equal(3, buffer.Position);
    }
}
