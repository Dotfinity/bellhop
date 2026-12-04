using System.Security.Cryptography;

namespace Bellhop.Dashboard.Security;

/// <summary>A configured basic-authentication user, checked by the node's start.</summary>
internal sealed class ConfiguredBasicAuthUser(string name, DashboardPermission permission, StoredPasswordHash hash)
{
    private volatile BasicAuthVerification? _verified;

    /// <summary>The name the user signs in with, and the principal name its actions carry.</summary>
    public string Name { get; } = name;

    /// <summary>View or operate.</summary>
    public DashboardPermission Permission { get; } = permission;

    public StoredPasswordHash Hash { get; } = hash;

    /// <summary>
    /// The user's last verified password, so that a browser, which sends it with every request, does not cost a PBKDF2
    /// derivation each time; replaced whole, so read without a lock.
    /// </summary>
    public BasicAuthVerification? Verified
    {
        get => _verified;
        set => _verified = value;
    }

    /// <summary>Drops <paramref name="lapsed"/> and zeroes its digest, unless a newer verification replaced it.</summary>
    public void Forget(BasicAuthVerification lapsed)
    {
        if (Interlocked.CompareExchange(ref _verified, null, lapsed) == lapsed)
        {
            CryptographicOperations.ZeroMemory(lapsed.Digest);
        }
    }
}
