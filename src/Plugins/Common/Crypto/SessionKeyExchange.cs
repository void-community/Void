using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Void.Proxy.Plugins.Common.Crypto;

/// <summary>
/// The keys a server and a player of 26.4 or later share once they have exchanged their X25519 public keys.
/// </summary>
/// <param name="ServerToClientKey">The AES key of what the server sends.</param>
/// <param name="ClientToServerKey">The AES key of what the player sends.</param>
/// <param name="ServerToClientIv">The initialization vector of what the server sends.</param>
/// <param name="ClientToServerIv">The initialization vector of what the player sends.</param>
/// <param name="IntegrityDigest">The digest the player proves the exchange with in its key packet.</param>
/// <param name="AuthenticationDigest">The server ID the player joins the session server with.</param>
public sealed record SessionKeys(byte[] ServerToClientKey, byte[] ClientToServerKey, byte[] ServerToClientIv, byte[] ClientToServerIv, byte[] IntegrityDigest, string AuthenticationDigest);

/// <summary>
/// Derives the session keys of Minecraft 26.4 and later, where the server and the player agree on a secret with X25519 instead of the
/// player sending one encrypted with the server's RSA key.
/// </summary>
public static class SessionKeyExchange
{
    /// <summary>
    /// The name vanilla servers take in the exchange and send as the server ID of their key packet.
    /// </summary>
    public const string DefaultServerName = "server";

    private const int StreamKeyLength = 16;
    private const int SignatureKeyLength = 32;
    private const int InitializationVectorLength = 16;
    private const int AuthenticationDigestLength = 25;
    private const byte DigestSeparator = (byte)'+';
    private const string Base32HexAlphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUV";

    // The salt every exchange is extracted with, after the salt of the server's key packet.
    private static readonly byte[] Salt = CreateSalt(3195254534265565831L, 8302438179253405948L, 6794457759077931664L);

    /// <summary>
    /// Derives the session keys from either side of the exchange.
    /// </summary>
    /// <param name="privateKey">The X25519 private key of the side deriving the keys.</param>
    /// <param name="peerPublicKey">The X25519 public key of the other side.</param>
    /// <param name="serverPublicKeyInfo">The server's public key as an X.509 SubjectPublicKeyInfo.</param>
    /// <param name="clientPublicKeyInfo">The player's public key as an X.509 SubjectPublicKeyInfo.</param>
    /// <param name="serverName">The name of the server, which its key packet sends as the server ID.</param>
    /// <param name="clientName">The name the player logs in with.</param>
    /// <param name="protocolVersion">The protocol version number of the connection.</param>
    /// <param name="salt">The salt of the server's key packet.</param>
    /// <param name="authenticationRequested">Whether the server's key packet asks the player to authenticate.</param>
    public static SessionKeys Derive(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> peerPublicKey, ReadOnlySpan<byte> serverPublicKeyInfo, ReadOnlySpan<byte> clientPublicKeyInfo, string serverName, string clientName, int protocolVersion, long salt, bool authenticationRequested)
    {
        var sharedSecret = X25519.DeriveSharedSecret(privateKey, peerPublicKey);

        Span<byte> extractSalt = stackalloc byte[sizeof(long) + Salt.Length];
        BinaryPrimitives.WriteInt64BigEndian(extractSalt, salt);
        Salt.CopyTo(extractSalt[sizeof(long)..]);

        Span<byte> pseudoRandomKey = stackalloc byte[SHA256.HashSizeInBytes];
        HKDF.Extract(HashAlgorithmName.SHA256, sharedSecret, extractSalt, pseudoRandomKey);
        CryptographicOperations.ZeroMemory(sharedSecret);

        var authenticationParameters = $"a={serverName};b={clientName}";
        var connectionParameters = $"{authenticationParameters};protocol={protocolVersion}";

        var serverToClientKey = Expand(pseudoRandomKey, $"a_to_b;{connectionParameters}", StreamKeyLength);
        var clientToServerKey = Expand(pseudoRandomKey, $"b_to_a;{connectionParameters}", StreamKeyLength);
        var authenticationKey = Expand(pseudoRandomKey, $"authenticate;{authenticationParameters}", SignatureKeyLength);
        var integrityKey = Expand(pseudoRandomKey, $"verify;{authenticationParameters}", SignatureKeyLength);

        using var authentication = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, authenticationKey);
        authentication.AppendData(serverPublicKeyInfo);
        authentication.AppendData([DigestSeparator]);
        authentication.AppendData(clientPublicKeyInfo);
        var authenticationDigest = EncodeBase32Hex(authentication.GetHashAndReset().AsSpan(0, AuthenticationDigestLength));

        Span<byte> commonInfo = stackalloc byte[sizeof(int) + 1 + sizeof(long) + 1 + 1];
        BinaryPrimitives.WriteInt32BigEndian(commonInfo, protocolVersion);
        commonInfo[sizeof(int)] = DigestSeparator;
        BinaryPrimitives.WriteInt64BigEndian(commonInfo[(sizeof(int) + 1)..], salt);
        commonInfo[sizeof(int) + 1 + sizeof(long)] = DigestSeparator;
        commonInfo[^1] = (byte)(authenticationRequested ? 1 : 2);

        using var integrity = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, integrityKey);
        integrity.AppendData(commonInfo);
        integrity.AppendData([DigestSeparator]);
        integrity.AppendData(Encoding.UTF8.GetBytes(serverName));
        integrity.AppendData([DigestSeparator]);
        integrity.AppendData(serverPublicKeyInfo);
        integrity.AppendData([DigestSeparator]);
        integrity.AppendData(Encoding.UTF8.GetBytes(clientName));
        integrity.AppendData([DigestSeparator]);
        integrity.AppendData(clientPublicKeyInfo);
        var integrityDigest = integrity.GetHashAndReset();

        // Both initialization vectors come from a java.util.Random seeded with the hash code of the integrity digest.
        var random = new JavaRandom(GetJavaHashCode(integrityDigest));
        var serverToClientIv = random.NextBytes(InitializationVectorLength);
        var clientToServerIv = random.NextBytes(InitializationVectorLength);

        return new SessionKeys(serverToClientKey, clientToServerKey, serverToClientIv, clientToServerIv, integrityDigest, authenticationDigest);
    }

    private static byte[] Expand(ReadOnlySpan<byte> pseudoRandomKey, string info, int length)
    {
        var output = new byte[length];
        HKDF.Expand(HashAlgorithmName.SHA256, pseudoRandomKey, output, Encoding.UTF8.GetBytes(info));

        return output;
    }

    private static byte[] CreateSalt(params ReadOnlySpan<long> values)
    {
        var salt = new byte[values.Length * sizeof(long)];

        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteInt64BigEndian(salt.AsSpan(i * sizeof(long)), values[i]);

        return salt;
    }

    private static string EncodeBase32Hex(ReadOnlySpan<byte> data)
    {
        var builder = new StringBuilder((data.Length * 8 + 4) / 5);
        var buffer = 0;
        var bits = 0;

        foreach (var value in data)
        {
            buffer = (buffer << 8) | value;
            bits += 8;

            while (bits >= 5)
            {
                bits -= 5;
                builder.Append(Base32HexAlphabet[(buffer >> bits) & 31]);
            }

            buffer &= (1 << bits) - 1;
        }

        if (bits > 0)
            builder.Append(Base32HexAlphabet[(buffer << (5 - bits)) & 31]);

        return builder.ToString();
    }

    private static int GetJavaHashCode(ReadOnlySpan<byte> data)
    {
        var hashCode = 1;

        foreach (var value in data)
            hashCode = unchecked(31 * hashCode + (sbyte)value);

        return hashCode;
    }

    /// <summary>
    /// The linear congruential generator of java.util.Random.
    /// </summary>
    private sealed class JavaRandom(long seed)
    {
        private const long Multiplier = 0x5DEECE66DL;
        private const long Mask = (1L << 48) - 1;

        private long _seed = (seed ^ Multiplier) & Mask;

        public byte[] NextBytes(int length)
        {
            var bytes = new byte[length];

            for (var i = 0; i < bytes.Length;)
            {
                _seed = unchecked(_seed * Multiplier + 0xBL) & Mask;
                var value = (int)(_seed >> 16);

                for (var count = Math.Min(bytes.Length - i, sizeof(int)); count-- > 0; value >>= 8)
                    bytes[i++] = unchecked((byte)value);
            }

            return bytes;
        }
    }
}
