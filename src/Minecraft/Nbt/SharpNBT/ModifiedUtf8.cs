using System;
using System.Text;

namespace Void.Minecraft.Nbt.SharpNBT;

/// <summary>
/// Reads and writes text as Java does in NBT. It is UTF-8, except that each half of a surrogate pair, such as an emoji, takes three bytes, and the null
/// character takes two.
/// </summary>
internal static class ModifiedUtf8
{
    public static string GetString(ReadOnlySpan<byte> bytes)
    {
        // Text that differs from UTF-8 has at least one of these
        if (!bytes.ContainsAny((byte)0xC0, (byte)0xED))
            return Encoding.UTF8.GetString(bytes);

        var builder = new StringBuilder(bytes.Length);

        for (var rest = bytes; rest.Length > 0;)
        {
            switch (rest)
            {
                case [< 0x80 and var first, ..]:
                    builder.Append((char)first);
                    rest = rest[1..];
                    break;
                case [>= 0xC0 and < 0xE0 and var first, var second, ..]:
                    builder.Append((char)((first & 0x1F) << 6 | second & 0x3F));
                    rest = rest[2..];
                    break;
                case [>= 0xE0 and < 0xF0 and var first, var second, var third, ..]:
                    builder.Append((char)((first & 0x0F) << 12 | (second & 0x3F) << 6 | third & 0x3F));
                    rest = rest[3..];
                    break;
                default:
                    // Java doesn't write this, but older versions of the proxy do
                    return Encoding.UTF8.GetString(bytes);
            }
        }

        return builder.ToString();
    }

    public static byte[] GetBytes(string value)
    {
        if (!value.AsSpan().ContainsAnyInRange('\uD800', '\uDFFF') && !value.Contains('\0'))
            return Encoding.UTF8.GetBytes(value);

        var bytes = new byte[value.Length * 3];
        var length = 0;

        foreach (var character in value)
        {
            if (character is not '\0' and < '\u0080')
            {
                bytes[length++] = (byte)character;
                continue;
            }

            if (character < '\u0800')
            {
                bytes[length++] = (byte)(0xC0 | character >> 6);
            }
            else
            {
                bytes[length++] = (byte)(0xE0 | character >> 12);
                bytes[length++] = (byte)(0x80 | character >> 6 & 0x3F);
            }

            bytes[length++] = (byte)(0x80 | character & 0x3F);
        }

        return bytes[..length];
    }
}
