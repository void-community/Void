using System.Numerics;
using System.Security.Cryptography;

namespace Void.Proxy.Plugins.Common.Crypto;

/// <summary>
/// The X25519 Diffie-Hellman function of RFC 7748, which Minecraft 26.4 and later exchange session keys with and .NET doesn't provide.
/// </summary>
/// <remarks>
/// The arithmetic isn't constant-time, so private keys must be used for one exchange only, as the proxy does.
/// </remarks>
public static class X25519
{
    public const int KeyLength = 32;

    private static readonly BigInteger Prime = BigInteger.Pow(2, 255) - 19;
    private static readonly BigInteger A24 = 121665;

    // The ASN.1 header of an X.509 SubjectPublicKeyInfo holding an X25519 public key, which the key's 32 bytes follow.
    private static readonly byte[] SubjectPublicKeyInfoHeader = [0x30, 0x2A, 0x30, 0x05, 0x06, 0x03, 0x2B, 0x65, 0x6E, 0x03, 0x21, 0x00];

    public static byte[] GeneratePrivateKey()
    {
        return RandomNumberGenerator.GetBytes(KeyLength);
    }

    public static byte[] GetPublicKey(ReadOnlySpan<byte> privateKey)
    {
        Span<byte> basePoint = stackalloc byte[KeyLength];
        basePoint[0] = 9;

        return Multiply(privateKey, basePoint);
    }

    /// <summary>
    /// Computes the secret two parties share.
    /// </summary>
    /// <exception cref="CryptographicException">The public key is of small order, which leaves the secret all zeros.</exception>
    public static byte[] DeriveSharedSecret(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> publicKey)
    {
        var sharedSecret = Multiply(privateKey, publicKey);

        if (sharedSecret.AsSpan().IndexOfAnyExcept((byte)0) < 0)
            throw new CryptographicException("X25519 public key is of small order.");

        return sharedSecret;
    }

    public static byte[] ExportSubjectPublicKeyInfo(ReadOnlySpan<byte> publicKey)
    {
        if (publicKey.Length is not KeyLength)
            throw new ArgumentException($"X25519 public key must be {KeyLength} bytes long.", nameof(publicKey));

        return [.. SubjectPublicKeyInfoHeader, .. publicKey];
    }

    public static bool TryImportSubjectPublicKeyInfo(ReadOnlySpan<byte> subjectPublicKeyInfo, out byte[] publicKey)
    {
        publicKey = [];

        if (subjectPublicKeyInfo.Length != SubjectPublicKeyInfoHeader.Length + KeyLength)
            return false;

        if (!subjectPublicKeyInfo.StartsWith(SubjectPublicKeyInfoHeader))
            return false;

        publicKey = subjectPublicKeyInfo[SubjectPublicKeyInfoHeader.Length..].ToArray();
        return true;
    }

    private static byte[] Multiply(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> point)
    {
        if (scalar.Length is not KeyLength)
            throw new ArgumentException($"X25519 scalar must be {KeyLength} bytes long.", nameof(scalar));

        if (point.Length is not KeyLength)
            throw new ArgumentException($"X25519 point must be {KeyLength} bytes long.", nameof(point));

        Span<byte> clamped = stackalloc byte[KeyLength];
        scalar.CopyTo(clamped);
        clamped[0] &= 248;
        clamped[31] &= 127;
        clamped[31] |= 64;

        Span<byte> masked = stackalloc byte[KeyLength];
        point.CopyTo(masked);
        masked[31] &= 127;

        var k = new BigInteger(clamped, isUnsigned: true);
        var x1 = new BigInteger(masked, isUnsigned: true) % Prime;
        var x2 = BigInteger.One;
        var z2 = BigInteger.Zero;
        var x3 = x1;
        var z3 = BigInteger.One;
        var swap = false;

        for (var bit = 254; bit >= 0; bit--)
        {
            var current = !((k >> bit) & 1).IsZero;

            if (swap != current)
            {
                (x2, x3) = (x3, x2);
                (z2, z3) = (z3, z2);
            }

            swap = current;

            var a = Reduce(x2 + z2);
            var aa = Reduce(a * a);
            var b = Reduce(x2 - z2);
            var bb = Reduce(b * b);
            var e = Reduce(aa - bb);
            var c = Reduce(x3 + z3);
            var d = Reduce(x3 - z3);
            var da = Reduce(d * a);
            var cb = Reduce(c * b);
            var sum = Reduce(da + cb);
            var difference = Reduce(da - cb);

            x3 = Reduce(sum * sum);
            z3 = Reduce(x1 * Reduce(difference * difference));
            x2 = Reduce(aa * bb);
            z2 = Reduce(e * Reduce(aa + A24 * e));
        }

        if (swap)
        {
            (x2, x3) = (x3, x2);
            (z2, z3) = (z3, z2);
        }

        var result = Reduce(x2 * BigInteger.ModPow(z2, Prime - 2, Prime));
        var output = new byte[KeyLength];

        if (!result.TryWriteBytes(output, out _, isUnsigned: true))
            throw new CryptographicException("X25519 result doesn't fit its key length.");

        return output;
    }

    private static BigInteger Reduce(BigInteger value)
    {
        var remainder = value % Prime;
        return remainder.Sign < 0 ? remainder + Prime : remainder;
    }
}
