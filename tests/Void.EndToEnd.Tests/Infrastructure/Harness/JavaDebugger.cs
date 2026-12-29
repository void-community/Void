using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Void.EndToEnd.Tests.Infrastructure.Exceptions;

namespace Void.EndToEnd.Tests.Infrastructure.Harness;

/// <summary>
/// A debugger attached to a running Java program, such as a server, which reads and changes the program's objects while the program keeps
/// running. It speaks the Java Debug Wire Protocol: https://docs.oracle.com/en/java/javase/21/docs/specs/jdwp/jdwp-protocol.html
/// </summary>
public sealed class JavaDebugger : IDisposable
{
    /// <summary>The port a program started with <see cref="JvmArgument"/> takes debuggers on.</summary>
    public const int Port = 5005;

    /// <summary>What a program starts its Java with to take debuggers, without waiting for one.</summary>
    public const string JvmArgument = "-agentlib:jdwp=transport=dt_socket,server=y,suspend=n,address=0.0.0.0:5005";

    private const string Handshake = "JDWP-Handshake";
    private const int HeaderLength = 11;
    private const byte ReplyFlag = 0x80;
    // What the program answers about an object of a class, which has fields, rather than an array
    private const byte ClassTypeTag = 1;
    // A program takes one debugger at a time, and after one leaves it needs a moment until it takes the next. Until then the next one is
    // refused, or what publishes the program's port takes it and hangs up.
    private const int MaximumAttachAttempts = 100;
    private static readonly TimeSpan AttachRetryDelay = TimeSpan.FromMilliseconds(50);

    private readonly TcpClient _client;
    private int _fieldIdSize;
    private int _objectIdSize;
    private int _typeIdSize;
    private int _packetId;

    private JavaDebugger(TcpClient client)
    {
        _client = client;
    }

    public static async Task<JavaDebugger> AttachAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; attempt < MaximumAttachAttempts; attempt++)
        {
            try
            {
                return await ConnectAsync(host, port, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or SocketException)
            {
                await Task.Delay(AttachRetryDelay, cancellationToken);
            }
        }

        return await ConnectAsync(host, port, cancellationToken);
    }

    private static async Task<JavaDebugger> ConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        var debugger = new JavaDebugger(new TcpClient());

        try
        {
            await debugger._client.ConnectAsync(host, port, cancellationToken);

            var handshake = Encoding.ASCII.GetBytes(Handshake);
            await debugger._client.GetStream().WriteAsync(handshake, cancellationToken);
            await debugger._client.GetStream().ReadExactlyAsync(handshake, cancellationToken);

            if (Encoding.ASCII.GetString(handshake) is not Handshake)
                throw new IntegrationTestException($"{host}:{port} is not a Java program that takes debuggers");

            // A program says how many bytes it names its fields, methods, objects, types and frames with.
            var sizes = await debugger.SendAsync(Command.IdSizes, [], cancellationToken);
            debugger._fieldIdSize = sizes.ReadInt32();
            sizes.Skip(sizeof(int));
            debugger._objectIdSize = sizes.ReadInt32();
            debugger._typeIdSize = sizes.ReadInt32();

            return debugger;
        }
        catch
        {
            debugger.Dispose();
            throw;
        }
    }

    /// <summary>Finds the objects of a class that the program still uses, by the class's name, such as <c>java.security.KeyPair</c>.</summary>
    public async Task<IReadOnlyList<long>> FindObjectsAsync(string className, CancellationToken cancellationToken = default)
    {
        var classes = await SendAsync(Command.ClassesBySignature, Text($"L{className.Replace('.', '/')};"), cancellationToken);
        var objects = new List<long>();

        // Each class loader that loaded the class has a type of its own for it.
        for (var typeCount = classes.ReadInt32(); typeCount > 0; typeCount--)
        {
            classes.Skip(sizeof(byte));
            var type = classes.ReadId(_typeIdSize);
            classes.Skip(sizeof(int));

            var instances = await SendAsync(Command.Instances, [.. Id(type, _typeIdSize), .. Int(0)], cancellationToken);

            for (var objectCount = instances.ReadInt32(); objectCount > 0; objectCount--)
            {
                instances.Skip(sizeof(byte));
                objects.Add(instances.ReadId(_objectIdSize));
            }
        }

        return objects;
    }

    /// <summary>Finds a thread of the program by its name, such as <c>main</c>. A thread is an object too.</summary>
    public async Task<long?> FindThreadAsync(string name, CancellationToken cancellationToken = default)
    {
        var threads = await SendAsync(Command.AllThreads, [], cancellationToken);

        for (var threadCount = threads.ReadInt32(); threadCount > 0; threadCount--)
        {
            var thread = threads.ReadId(_objectIdSize);

            if ((await SendAsync(Command.ThreadName, Id(thread, _objectIdSize), cancellationToken)).ReadText() == name)
                return thread;
        }

        return null;
    }

    /// <summary>Finds the objects that refer to an object.</summary>
    public async Task<IReadOnlyList<long>> FindReferrersAsync(long @object, CancellationToken cancellationToken = default)
    {
        var referrers = await SendAsync(Command.ReferringObjects, [.. Id(@object, _objectIdSize), .. Int(0)], cancellationToken);
        var objects = new List<long>();

        for (var objectCount = referrers.ReadInt32(); objectCount > 0; objectCount--)
        {
            referrers.Skip(sizeof(byte));
            objects.Add(referrers.ReadId(_objectIdSize));
        }

        return objects;
    }

    /// <summary>
    /// Lists the fields of an object: those its class declares, in the order the class declares them, then those of each class that one
    /// extends. An array has none.
    /// </summary>
    public async Task<IReadOnlyList<Field>> ReadFieldsAsync(long @object, CancellationToken cancellationToken = default)
    {
        var type = await SendAsync(Command.ReferenceType, Id(@object, _objectIdSize), cancellationToken);
        var fields = new List<Field>();

        if (type.ReadByte() is not ClassTypeTag)
            return fields;

        // The class that every other one extends, java.lang.Object, extends none.
        for (var @class = type.ReadId(_typeIdSize); @class is not 0; @class = (await SendAsync(Command.Superclass, Id(@class, _typeIdSize), cancellationToken)).ReadId(_typeIdSize))
        {
            var className = (await SendAsync(Command.Signature, Id(@class, _typeIdSize), cancellationToken)).ReadText();
            var declared = await SendAsync(Command.Fields, Id(@class, _typeIdSize), cancellationToken);

            for (var fieldCount = declared.ReadInt32(); fieldCount > 0; fieldCount--)
            {
                fields.Add(new Field(declared.ReadId(_fieldIdSize), className, declared.ReadText(), declared.ReadText()));
                declared.Skip(sizeof(int));
            }
        }

        return fields;
    }

    /// <summary>
    /// Reads which object a field of an object refers to. Answers <see langword="null"/> when the field refers to none, or the object has no
    /// field of that name.
    /// </summary>
    public async Task<long?> ReadFieldAsync(long @object, string name, CancellationToken cancellationToken = default)
    {
        if ((await ReadFieldsAsync(@object, cancellationToken)).FirstOrDefault(field => field.Name == name) is not { } field)
            return null;

        // The answer counts its values, and says before each what kind of value it is.
        var values = await SendAsync(Command.GetValues, [.. Id(@object, _objectIdSize), .. Int(1), .. Id(field.Id, _fieldIdSize)], cancellationToken);
        values.Skip(sizeof(int) + sizeof(byte));

        return values.ReadId(_objectIdSize) is not 0 and var value ? value : null;
    }

    /// <summary>Changes a field of an object that holds a <c>boolean</c>. The program reads the new value from then on.</summary>
    public async Task WriteFieldAsync(long @object, Field field, bool value, CancellationToken cancellationToken = default)
    {
        await SendAsync(Command.SetValues, [.. Id(@object, _objectIdSize), .. Int(1), .. Id(field.Id, _fieldIdSize), Convert.ToByte(value)], cancellationToken);
    }

    /// <summary>Reads an array of numbers as the bytes of its numbers one after another, each with its most significant byte first.</summary>
    public async Task<byte[]> ReadArrayAsync(long array, CancellationToken cancellationToken = default)
    {
        var length = await SendAsync(Command.ArrayLength, Id(array, _objectIdSize), cancellationToken);
        var values = await SendAsync(Command.ArrayValues, [.. Id(array, _objectIdSize), .. Int(0), .. Int(length.ReadInt32())], cancellationToken);

        // The answer says what kind of values it has and counts them before it lists them.
        values.Skip(sizeof(byte) + sizeof(int));
        return values.ReadRest();
    }

    /// <summary>Leaves the program, which takes the next debugger then.</summary>
    public void Dispose()
    {
        _client.Dispose();
    }

    private static byte[] Int(int value)
    {
        var bytes = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Id(long value, int size)
    {
        var bytes = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return bytes[^size..];
    }

    private static byte[] Text(string value)
    {
        return [.. Int(Encoding.UTF8.GetByteCount(value)), .. Encoding.UTF8.GetBytes(value)];
    }

    private async Task<Reply> SendAsync(Command command, byte[] data, CancellationToken cancellationToken)
    {
        var id = ++_packetId;
        var packet = new byte[HeaderLength + data.Length];

        BinaryPrimitives.WriteInt32BigEndian(packet, packet.Length);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(sizeof(int)), id);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(HeaderLength - sizeof(ushort)), (ushort)command);
        data.CopyTo(packet, HeaderLength);

        await _client.GetStream().WriteAsync(packet, cancellationToken);

        // The program also sends packets nobody asked for, such as that a thread started, which answer no command.
        do
            packet = await ReadPacketAsync(cancellationToken);
        while ((packet[2 * sizeof(int)] & ReplyFlag) is 0 || BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(sizeof(int))) != id);

        if (BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(HeaderLength - sizeof(ushort))) is not 0 and var error)
            throw new IntegrationTestException($"The Java program answered {command} with error {error}");

        return new Reply(packet[HeaderLength..]);
    }

    private async Task<byte[]> ReadPacketAsync(CancellationToken cancellationToken)
    {
        var packet = new byte[HeaderLength];
        await _client.GetStream().ReadExactlyAsync(packet, cancellationToken);

        Array.Resize(ref packet, BinaryPrimitives.ReadInt32BigEndian(packet));
        await _client.GetStream().ReadExactlyAsync(packet.AsMemory(HeaderLength), cancellationToken);

        return packet;
    }

    /// <summary>A field as the class that declares it describes it.</summary>
    /// <param name="Id">What the program names the field with.</param>
    /// <param name="ClassSignature">The class that declares the field, as Java writes it down, such as <c>Ljava/security/KeyPair;</c>.</param>
    /// <param name="Signature">The kind of values the field holds, as Java writes it down, such as <c>Z</c> for a <c>boolean</c>.</param>
    public sealed record Field(long Id, string ClassSignature, string Name, string Signature);

    // A command is named by its set and its number in that set.
    private enum Command : ushort
    {
        ClassesBySignature = 1 << 8 | 2,
        AllThreads = 1 << 8 | 4,
        IdSizes = 1 << 8 | 7,
        Signature = 2 << 8 | 1,
        Fields = 2 << 8 | 4,
        Instances = 2 << 8 | 16,
        Superclass = 3 << 8 | 1,
        ReferenceType = 9 << 8 | 1,
        GetValues = 9 << 8 | 2,
        SetValues = 9 << 8 | 3,
        ReferringObjects = 9 << 8 | 10,
        ThreadName = 11 << 8 | 1,
        ArrayLength = 13 << 8 | 1,
        ArrayValues = 13 << 8 | 2
    }

    private sealed class Reply(byte[] data)
    {
        private int _position;

        public void Skip(int length)
        {
            _position += length;
        }

        public byte ReadByte()
        {
            return data[_position++];
        }

        public int ReadInt32()
        {
            var value = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(_position));
            _position += sizeof(int);
            return value;
        }

        public long ReadId(int size)
        {
            var id = 0L;

            for (var index = 0; index < size; index++)
                id = id << 8 | data[_position++];

            return id;
        }

        public string ReadText()
        {
            var length = ReadInt32();
            var text = Encoding.UTF8.GetString(data, _position, length);
            _position += length;
            return text;
        }

        public byte[] ReadRest()
        {
            return data[_position..];
        }
    }
}
