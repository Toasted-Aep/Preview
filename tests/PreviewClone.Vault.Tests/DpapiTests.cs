using System.Security.Cryptography;
using PreviewClone.Vault.Security;

namespace PreviewClone.Vault.Tests;

/// <summary>The crypt32 DPAPI wrapper.</summary>
public sealed class DpapiTests
{
    [Fact]
    public void ProtectUnprotect_RoundTrips_AndRejectsWrongEntropyOrTampering()
    {
        var secret = "fake secret payload 0123456789"u8.ToArray();

        var blob = Dpapi.Protect(secret, "purpose-a"u8);

        Assert.NotEqual(secret, blob);
        Assert.Equal(secret, Dpapi.Unprotect(blob, "purpose-a"u8));
        Assert.Throws<CryptographicException>(() => Dpapi.Unprotect(blob, "purpose-b"u8));
        blob[^5] ^= 0xFF;
        Assert.Throws<CryptographicException>(() => Dpapi.Unprotect(blob, "purpose-a"u8));
        Assert.Throws<CryptographicException>(() => Dpapi.Unprotect([], "purpose-a"u8));
    }
}
