using System;
using System.IO;
using System.Linq;
using Void.Minecraft.Nbt;
using Void.Minecraft.Nbt.SharpNBT;
using Void.Minecraft.Nbt.SharpNBT.Tags;
using Void.Minecraft.Nbt.Tags;
using Xunit;

namespace Void.Unit.Tests.Nbt;

/// <summary>Sizes of arrays and lists in tags, compared with the data that is there.</summary>
public class NbtSizeTests
{
    [Fact]
    public void ReadsAnArrayThatFillsTheRestOfTheData()
    {
        byte[] array = [7, 0, 0, 0, 2, 1, 2];

        Assert.Equal(array.Length, NbtTag.Parse(array, out var tag, readName: false));
        Assert.Equal([1, 2], Assert.IsType<NbtByteArray>(tag).Data);
    }

    [Fact]
    public void RejectsListsThatGoOnPastTheEndOfTheData()
    {
        // Each list says it has 8,000 compounds, the first of which holds the next list. All of them end together after 8,000 bytes.
        byte[] list = [9, 0, 0, 10, 0, 0, 0x1F, 0x40];
        byte[] data = [9, .. list[3..], .. Enumerable.Repeat(list, 40).SelectMany(bytes => bytes), .. new byte[8000]];

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<EndOfStreamException>(() => NbtTag.Parse(data, out _, readName: false));
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        Assert.InRange(allocated, 0, 4 * 1024 * 1024);
    }

    [Fact]
    public void RejectsAnArrayThatOnlyTheDataBeforeItCouldFill()
    {
        // A compound of an array with 2,097,152 bytes, and one that says it has as many longs but ends there.
        byte[] data = [10, 7, 0, 0, 0, 0x20, 0, 0, .. new byte[0x20_0000], 12, 0, 0, 0, 0x20, 0, 0];

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<EndOfStreamException>(() => NbtTag.Parse(data, out _, readName: false));
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        Assert.InRange(allocated, 0, 4 * 1024 * 1024);
    }

    [Fact]
    public void ReadsACompressedFile()
    {
        // How much of it is left isn't known.
        var file = Path.GetTempFileName();

        try
        {
            NbtFile.Write(file, new CompoundTag(name: "level") { new IntArrayTag("heights", [1, 2, 3]) }, FormatOptions.Java, CompressionType.GZip);

            var tag = Assert.Single(NbtFile.Read<CompoundTag>(file, FormatOptions.Java));
            Assert.Equal([1, 2, 3], Assert.IsType<IntArrayTag>(tag).ToArray());
        }
        finally
        {
            File.Delete(file);
        }
    }
}
