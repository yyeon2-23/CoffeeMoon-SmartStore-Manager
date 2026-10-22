using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace CoffeeMoon.StoreSync.Infrastructure.Security;

/// <summary>Encrypts and decrypts bytes bound to a single identity.</summary>
public interface ISecretProtector
{
    /// <summary>Encrypts plaintext.</summary>
    byte[] Protect(byte[] plaintext);

    /// <summary>Decrypts ciphertext produced by <see cref="Protect"/>.</summary>
    byte[] Unprotect(byte[] ciphertext);
}

/// <summary>
/// Windows DPAPI protection scoped to the current user.
///
/// CurrentUser scope means the ciphertext can only be decrypted while signed in as the same
/// Windows account on the same machine. Copying credentials.dat to another PC or another user
/// profile yields nothing, which is the property that makes storing them on disk acceptable.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretProtector : ISecretProtector
{
    /// <summary>
    /// Additional entropy mixed into the DPAPI key. It is not a secret and is not required to be;
    /// its purpose is to ensure that a blob produced by another application on the same profile
    /// cannot be decrypted by this one, and vice versa.
    /// </summary>
    private static readonly byte[] Entropy =
        Encoding.UTF8.GetBytes("CoffeeMoon.StoreSync.Credentials.v1");

    /// <inheritdoc />
    public byte[] Protect(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        return ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser);
    }

    /// <inheritdoc />
    public byte[] Unprotect(byte[] ciphertext)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        return ProtectedData.Unprotect(ciphertext, Entropy, DataProtectionScope.CurrentUser);
    }
}
