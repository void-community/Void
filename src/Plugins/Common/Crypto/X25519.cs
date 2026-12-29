using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Void.Proxy.Plugins.Common.Crypto;

/// <summary>
/// The X25519 Diffie-Hellman function of RFC 7748, which Minecraft 26.4 and later exchange session keys with. .NET 10 doesn't provide it,
/// while .NET 11 does as <c>X25519DiffieHellman</c>, so this class is to be removed once the projects target .NET 11.
/// </summary>
/// <remarks>
/// Which steps the function takes doesn't depend on the private key, as a server's key serves every player it logs in for a while.
/// </remarks>
public static class X25519
{
    public const int KeyLength = 32;

    private static readonly FieldElement A24 = new(121665, 0, 0, 0, 0);

    // The ASN.1 header of an X.509 SubjectPublicKeyInfo holding an X25519 public key, which the key's 32 bytes follow.
    private static readonly byte[] SubjectPublicKeyInfoHeader = [0x30, 0x2A, 0x30, 0x05, 0x06, 0x03, 0x2B, 0x65, 0x6E, 0x03, 0x21, 0x00];

    // The ASN.1 header of a PKCS #8 PrivateKeyInfo holding an X25519 private key, which the key's 32 bytes follow.
    private static readonly byte[] PrivateKeyInfoHeader = [0x30, 0x2E, 0x02, 0x01, 0x00, 0x30, 0x05, 0x06, 0x03, 0x2B, 0x65, 0x6E, 0x04, 0x22, 0x04, 0x20];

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

    public static bool TryImportPrivateKeyInfo(ReadOnlySpan<byte> privateKeyInfo, out byte[] privateKey)
    {
        privateKey = [];

        if (privateKeyInfo.Length != PrivateKeyInfoHeader.Length + KeyLength)
            return false;

        if (!privateKeyInfo.StartsWith(PrivateKeyInfoHeader))
            return false;

        privateKey = privateKeyInfo[PrivateKeyInfoHeader.Length..].ToArray();
        return true;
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

        var x1 = FieldElement.Read(point);
        var x2 = FieldElement.One;
        var z2 = FieldElement.Zero;
        var x3 = x1;
        var z3 = FieldElement.One;
        var swap = 0UL;

        for (var bit = 254; bit >= 0; bit--)
        {
            var current = (ulong)(clamped[bit >> 3] >> (bit & 7)) & 1;

            FieldElement.Swap(ref x2, ref x3, swap ^ current);
            FieldElement.Swap(ref z2, ref z3, swap ^ current);
            swap = current;

            var a = x2 + z2;
            var aa = a * a;
            var b = x2 - z2;
            var bb = b * b;
            var e = aa - bb;
            var c = x3 + z3;
            var d = x3 - z3;
            var da = d * a;
            var cb = c * b;
            var sum = da + cb;
            var difference = da - cb;

            x3 = sum * sum;
            z3 = x1 * (difference * difference);
            x2 = aa * bb;
            z2 = e * (aa + A24 * e);
        }

        FieldElement.Swap(ref x2, ref x3, swap);
        FieldElement.Swap(ref z2, ref z3, swap);

        var output = new byte[KeyLength];
        (x2 * z2.Invert()).Write(output);

        return output;
    }

    /// <summary>
    /// A number modulo the prime 2^255 - 19, held in five limbs of 51 bits from the least significant one. Sums and differences leave their
    /// limbs a few bits longer, which a product takes in and shortens again.
    /// </summary>
    private readonly record struct FieldElement(ulong Limb0, ulong Limb1, ulong Limb2, ulong Limb3, ulong Limb4)
    {
        private const ulong LimbMask = (1UL << 51) - 1;

        // The limbs of twice the prime, whose lowest limb is 19 short of all ones.
        private const ulong TwicePrimeLowestLimb = 2 * (LimbMask - 18);
        private const ulong TwicePrimeLimb = 2 * LimbMask;

        public static FieldElement Zero => default;
        public static FieldElement One => new(1, 0, 0, 0, 0);

        /// <summary>Reads 32 little-endian bytes, whose highest bit RFC 7748 has ignored.</summary>
        public static FieldElement Read(ReadOnlySpan<byte> bytes)
        {
            var word0 = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
            var word1 = BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]);
            var word2 = BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..]);
            var word3 = BinaryPrimitives.ReadUInt64LittleEndian(bytes[24..]);

            return new FieldElement(
                word0 & LimbMask,
                ((word0 >> 51) | (word1 << 13)) & LimbMask,
                ((word1 >> 38) | (word2 << 26)) & LimbMask,
                ((word2 >> 25) | (word3 << 39)) & LimbMask,
                (word3 >> 12) & LimbMask);
        }

        /// <summary>Swaps two numbers when the bit is one, in the steps that leave them as they are when it is zero.</summary>
        public static void Swap(ref FieldElement left, ref FieldElement right, ulong bit)
        {
            // All ones for a one and all zeros for a zero, so that what the limbs differ in is taken or dropped
            var mask = 0UL - bit;
            var difference = new FieldElement(
                (left.Limb0 ^ right.Limb0) & mask,
                (left.Limb1 ^ right.Limb1) & mask,
                (left.Limb2 ^ right.Limb2) & mask,
                (left.Limb3 ^ right.Limb3) & mask,
                (left.Limb4 ^ right.Limb4) & mask);

            left = new FieldElement(left.Limb0 ^ difference.Limb0, left.Limb1 ^ difference.Limb1, left.Limb2 ^ difference.Limb2, left.Limb3 ^ difference.Limb3, left.Limb4 ^ difference.Limb4);
            right = new FieldElement(right.Limb0 ^ difference.Limb0, right.Limb1 ^ difference.Limb1, right.Limb2 ^ difference.Limb2, right.Limb3 ^ difference.Limb3, right.Limb4 ^ difference.Limb4);
        }

        public static FieldElement operator +(FieldElement left, FieldElement right)
        {
            return new FieldElement(left.Limb0 + right.Limb0, left.Limb1 + right.Limb1, left.Limb2 + right.Limb2, left.Limb3 + right.Limb3, left.Limb4 + right.Limb4);
        }

        /// <summary>Subtracts a product or a number that was read, which twice the prime is added for so that no limb goes below zero.</summary>
        public static FieldElement operator -(FieldElement left, FieldElement right)
        {
            return new FieldElement(
                left.Limb0 + TwicePrimeLowestLimb - right.Limb0,
                left.Limb1 + TwicePrimeLimb - right.Limb1,
                left.Limb2 + TwicePrimeLimb - right.Limb2,
                left.Limb3 + TwicePrimeLimb - right.Limb3,
                left.Limb4 + TwicePrimeLimb - right.Limb4);
        }

        public static FieldElement operator *(FieldElement left, FieldElement right)
        {
            // 2^255 is 19 modulo the prime, so what two limbs multiply to above the fifth limb comes back in 19 times over.
            var right1 = right.Limb1 * 19;
            var right2 = right.Limb2 * 19;
            var right3 = right.Limb3 * 19;
            var right4 = right.Limb4 * 19;

            var limb0 = Math.BigMul(left.Limb0, right.Limb0) + Math.BigMul(left.Limb1, right4) + Math.BigMul(left.Limb2, right3) + Math.BigMul(left.Limb3, right2) + Math.BigMul(left.Limb4, right1);
            var limb1 = Math.BigMul(left.Limb0, right.Limb1) + Math.BigMul(left.Limb1, right.Limb0) + Math.BigMul(left.Limb2, right4) + Math.BigMul(left.Limb3, right3) + Math.BigMul(left.Limb4, right2);
            var limb2 = Math.BigMul(left.Limb0, right.Limb2) + Math.BigMul(left.Limb1, right.Limb1) + Math.BigMul(left.Limb2, right.Limb0) + Math.BigMul(left.Limb3, right4) + Math.BigMul(left.Limb4, right3);
            var limb3 = Math.BigMul(left.Limb0, right.Limb3) + Math.BigMul(left.Limb1, right.Limb2) + Math.BigMul(left.Limb2, right.Limb1) + Math.BigMul(left.Limb3, right.Limb0) + Math.BigMul(left.Limb4, right4);
            var limb4 = Math.BigMul(left.Limb0, right.Limb4) + Math.BigMul(left.Limb1, right.Limb3) + Math.BigMul(left.Limb2, right.Limb2) + Math.BigMul(left.Limb3, right.Limb1) + Math.BigMul(left.Limb4, right.Limb0);

            limb1 += limb0 >> 51;
            limb2 += limb1 >> 51;
            limb3 += limb2 >> 51;
            limb4 += limb3 >> 51;

            var lowest = (limb0 & LimbMask) + (limb4 >> 51) * 19;

            return new FieldElement(
                (ulong)lowest & LimbMask,
                ((ulong)limb1 & LimbMask) + (ulong)(lowest >> 51),
                (ulong)limb2 & LimbMask,
                (ulong)limb3 & LimbMask,
                (ulong)limb4 & LimbMask);
        }

        /// <summary>Raises a product to the power of the prime minus two, which is its inverse, or zero for zero.</summary>
        public FieldElement Invert()
        {
            // The power, 2^255 - 21, has every bit set but the ones worth 16 and 4.
            var result = this;

            for (var bit = 253; bit >= 0; bit--)
            {
                result *= result;

                if (bit is not (4 or 2))
                    result *= this;
            }

            return result;
        }

        /// <summary>Writes a product as the 32 little-endian bytes of the one number below the prime it stands for.</summary>
        public void Write(Span<byte> bytes)
        {
            // A product is below twice the prime, so it is the prime or above exactly when adding 19 to it carries into bit 255.
            var carry = (Limb0 + 19) >> 51;
            carry = (Limb1 + carry) >> 51;
            carry = (Limb2 + carry) >> 51;
            carry = (Limb3 + carry) >> 51;
            carry = (Limb4 + carry) >> 51;

            // Then the prime is taken off by adding 19 and dropping bit 255.
            var limb0 = Limb0 + 19 * carry;
            var limb1 = Limb1 + (limb0 >> 51);
            var limb2 = Limb2 + (limb1 >> 51);
            var limb3 = Limb3 + (limb2 >> 51);
            var limb4 = Limb4 + (limb3 >> 51);

            limb0 &= LimbMask;
            limb1 &= LimbMask;
            limb2 &= LimbMask;
            limb3 &= LimbMask;
            limb4 &= LimbMask;

            BinaryPrimitives.WriteUInt64LittleEndian(bytes, limb0 | (limb1 << 51));
            BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], (limb1 >> 13) | (limb2 << 38));
            BinaryPrimitives.WriteUInt64LittleEndian(bytes[16..], (limb2 >> 26) | (limb3 << 25));
            BinaryPrimitives.WriteUInt64LittleEndian(bytes[24..], (limb3 >> 39) | (limb4 << 12));
        }
    }
}
