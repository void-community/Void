using System;
using System.Threading;
using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Xunit;

namespace Void.Unit.Tests.Buffers;

public class LongStringTests
{
    [Fact]
    public void StringThatIsLargerThanTheStackIsWritten()
    {
        const int StackSize = 256 * 1024;

        // Every letter takes two bytes
        var text = new string('я', StackSize);
        var memory = new byte[2 * text.Length + 3];

        Exception? exception = null;
        var thread = new Thread(() => exception = Record.Exception(() =>
        {
            var buffer = new BufferSpan(memory);
            buffer.WriteString(text);
        }), StackSize);

        thread.Start();
        thread.Join();

        Assert.Null(exception);
        Assert.Equal(text, new MinecraftBuffer(memory).ReadString(maxLength: text.Length));
    }
}
