using System.Linq;
using Void.Minecraft.Profiles;
using Xunit;

namespace Void.Unit.Tests.Profiles;

public class IdentifiedKeyTests
{
    // More than a thread's stack holds
    private const int OversizedLength = 64 * 1024 * 1024;

    // As long as Mojang's signatures. On macOS, an empty one throws instead of being invalid.
    private static readonly byte[] WrongSignature = [.. Enumerable.Repeat((byte)1, 512)];

    [Fact]
    public void OversizedKeyLinkedToAProfileIsRefused()
    {
        var key = new IdentifiedKey(IdentifiedKeyRevision.LinkedV2Revision, ExpiresAt: 0, new byte[OversizedLength], WrongSignature);

        Assert.False(key.AddUuid(Uuid.NewUuid()));
    }

    [Fact]
    public void OversizedKeyWithoutAProfileIsRefused()
    {
        var key = new IdentifiedKey(IdentifiedKeyRevision.GenericV1Revision, ExpiresAt: 0, new byte[OversizedLength], WrongSignature);

        Assert.False(key.IsSignatureValid);
    }
}
