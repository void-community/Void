using System;
using System.Security.Cryptography;
using Void.Proxy.Plugins.Common.Crypto;
using Xunit;

namespace Void.Unit.Tests.Crypto;

/// <summary>
/// Checks the session key exchange of 26.4 against what the official 26.4 server's own classes derive from the same keys.
/// </summary>
public class SessionKeyExchangeTests
{
    private const int Protocol = 778;

    // The key pairs of RFC 7748 section 6.1, the server being Alice and the player Bob.
    private static readonly byte[] ServerPrivateKey = Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
    private static readonly byte[] ServerPublicKey = Convert.FromHexString("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a");
    private static readonly byte[] ClientPrivateKey = Convert.FromHexString("5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb");
    private static readonly byte[] ClientPublicKey = Convert.FromHexString("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f");

    [Fact]
    public void DerivesThePublicKeysOfRfc7748()
    {
        Assert.Equal(ServerPublicKey, X25519.GetPublicKey(ServerPrivateKey));
        Assert.Equal(ClientPublicKey, X25519.GetPublicKey(ClientPrivateKey));
    }

    [Fact]
    public void ImportsAPrivateKeyAsJavaEncodesIt()
    {
        // A key pair of Java 25's generator for X25519, each key as its getEncoded gives it
        var privateKeyInfo = Convert.FromHexString("302e020100300506032b656e04220420e5c56bfe3c6da0b25a296fe7415a3a42dfb882491c27f210f9cd189ad6de0f29");
        var publicKeyInfo = Convert.FromHexString("302a300506032b656e03210016b2353388845d0aabe6a9b1dc00617329a845914b018870bdfa8255c9f06104");

        Assert.True(X25519.TryImportPrivateKeyInfo(privateKeyInfo, out var privateKey));
        Assert.Equal(publicKeyInfo, X25519.ExportSubjectPublicKeyInfo(X25519.GetPublicKey(privateKey)));

        // Neither the RSA key of servers before 26.4 is one, nor a key with a byte too many, nor an Ed25519 key, which is as long and
        // differs by one byte of its header
        using var rsa = RSA.Create();

        Assert.False(X25519.TryImportPrivateKeyInfo(rsa.ExportPkcs8PrivateKey(), out privateKey));
        Assert.False(X25519.TryImportPrivateKeyInfo([.. privateKeyInfo, 0], out privateKey));
        Assert.False(X25519.TryImportPrivateKeyInfo(Convert.FromHexString("302e020100300506032b657004220420e5c56bfe3c6da0b25a296fe7415a3a42dfb882491c27f210f9cd189ad6de0f29"), out privateKey));
    }

    [Fact]
    public void DerivesTheSharedSecretOfRfc7748()
    {
        var sharedSecret = Convert.FromHexString("4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742");

        Assert.Equal(sharedSecret, X25519.DeriveSharedSecret(ServerPrivateKey, ClientPublicKey));
        Assert.Equal(sharedSecret, X25519.DeriveSharedSecret(ClientPrivateKey, ServerPublicKey));
    }

    [Fact]
    public void MultipliesTheScalarsOfRfc7748()
    {
        // Section 5.2, whose second point has its unused top bit set
        Assert.Equal(
            Convert.FromHexString("c3da55379de9c6908e94ea4df28d084f32eccf03491c71f754b4075577a28552"),
            X25519.DeriveSharedSecret(Convert.FromHexString("a546e36bf0527c9d3b16154b82465edd62144c0ac1fc5a18506a2244ba449ac4"), Convert.FromHexString("e6db6867583030db3594c1a424b15f7c726624ec26b3353b10a903a6d0ab1c4c")));

        Assert.Equal(
            Convert.FromHexString("95cbde9476e8907d7aade45cb4b873f88b595a68799fa152e6f8f7647aac7957"),
            X25519.DeriveSharedSecret(Convert.FromHexString("4b66e9d4d1b4673c5ad22691957d6af5c11b6421e0ea01d42ca4169e7918ba0d"), Convert.FromHexString("e5210f12786811d3f4b7959d0538ae2c31dbe7106fc03c3efc4cd549c715a493")));
    }

    [Fact]
    public void MultipliesAThousandTimesOverAsRfc7748Does()
    {
        // Section 5.2: each result is the next scalar, and the scalar before it the next point
        var scalar = Convert.FromHexString("0900000000000000000000000000000000000000000000000000000000000000");
        var point = scalar;

        for (var i = 0; i < 1000; i++)
            (scalar, point) = (X25519.DeriveSharedSecret(scalar, point), scalar);

        Assert.Equal(Convert.FromHexString("684cf59ba83309552800ef566f2f4d3c1c3887c49360e3875f2eb94d99532c51"), scalar);
    }

    [Fact]
    public void ReducesAPublicKeyAboveThePrime()
    {
        // 2^255 - 18 is 1 modulo the prime, a point of small order as 1 itself is
        var one = Convert.FromHexString("0100000000000000000000000000000000000000000000000000000000000000");
        var onePastThePrime = Convert.FromHexString("eeffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f");

        Assert.Throws<CryptographicException>(() => X25519.DeriveSharedSecret(ServerPrivateKey, one));
        Assert.Throws<CryptographicException>(() => X25519.DeriveSharedSecret(ServerPrivateKey, onePastThePrime));
    }

    [Fact]
    public void RejectsAPublicKeyOfSmallOrder()
    {
        Assert.ThrowsAny<Exception>(() => X25519.DeriveSharedSecret(ServerPrivateKey, new byte[X25519.KeyLength]));
    }

    [Fact]
    public void WritesPublicKeysAsJavaDoes()
    {
        var publicKeyInfo = X25519.ExportSubjectPublicKeyInfo(ServerPublicKey);

        Assert.Equal("302a300506032b656e0321008520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a", Convert.ToHexStringLower(publicKeyInfo));
        Assert.True(X25519.TryImportSubjectPublicKeyInfo(publicKeyInfo, out var publicKey));
        Assert.Equal(ServerPublicKey, publicKey);
        Assert.False(X25519.TryImportSubjectPublicKeyInfo(publicKeyInfo.AsSpan(1), out _));
    }

    [Theory]
    [InlineData(1234567890123456789L, "Steve", true,
        "dd0d590dfac48d3271312aa73ba5529a2c55dba2c6ad40796b6487dedd72be44", "53QAB4PP0G8MCBQSSEAN9L8IUIGTAI4VDO57PAVB",
        "6d4d555acf8b110b9a34c176da6ec8d9", "54232e5999f18204439f9ebdf1b12a05", "c482028ac4466d87a03c18303e50c4df", "97ebb049d3059e9fbff8611e20b4b720")]
    [InlineData(-42L, "Player_16_chars__", false,
        "b2dcaa6ea63d63abd3ce1bcca2ef4903a0b3e243768ebae57eeb07c51de4088b", "K4NGUIO63SKQH8C4F41VE9DLSPN3O68FQLGJNP82",
        "92990b871496c757694774f3f6015ee4", "fe0e85c06d460291cfb7e0b6170443be", "7037308fc9cfde206ad938df66da8e1b", "c1a7ee3b08bf025264a209ab213ae5fe")]
    public void DerivesTheKeysTheOfficialServerDerives(long salt, string clientName, bool authenticationRequested, string integrityDigest, string authenticationDigest, string serverToClientKey, string clientToServerKey, string serverToClientIv, string clientToServerIv)
    {
        var serverPublicKeyInfo = X25519.ExportSubjectPublicKeyInfo(ServerPublicKey);
        var clientPublicKeyInfo = X25519.ExportSubjectPublicKeyInfo(ClientPublicKey);

        var serverKeys = SessionKeyExchange.Derive(ServerPrivateKey, ClientPublicKey, serverPublicKeyInfo, clientPublicKeyInfo, SessionKeyExchange.DefaultServerName, clientName, Protocol, salt, authenticationRequested);
        var clientKeys = SessionKeyExchange.Derive(ClientPrivateKey, ServerPublicKey, serverPublicKeyInfo, clientPublicKeyInfo, SessionKeyExchange.DefaultServerName, clientName, Protocol, salt, authenticationRequested);

        foreach (var keys in new[] { serverKeys, clientKeys })
        {
            Assert.Equal(integrityDigest, Convert.ToHexStringLower(keys.IntegrityDigest));
            Assert.Equal(authenticationDigest, keys.AuthenticationDigest);
            Assert.Equal(serverToClientKey, Convert.ToHexStringLower(keys.ServerToClientKey));
            Assert.Equal(clientToServerKey, Convert.ToHexStringLower(keys.ClientToServerKey));
            Assert.Equal(serverToClientIv, Convert.ToHexStringLower(keys.ServerToClientIv));
            Assert.Equal(clientToServerIv, Convert.ToHexStringLower(keys.ClientToServerIv));
        }
    }
}
