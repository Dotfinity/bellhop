namespace Bellhop.Storage;

/// <summary>What <see cref="IJobStore.RevokeApiKeyAsync"/> did with the key it was given.</summary>
/// <remarks>Callers keep the member's value, so a value never changes and a removed one is never reused.</remarks>
public enum ApiKeyRevocationOutcome
{
    /// <summary>The key was active and is now revoked.</summary>
    Revoked = 0,

    /// <summary>The key is revoked or expired already, and stays as it was.</summary>
    NotActive = 1,

    /// <summary>The namespace holds no key with the name; nothing changed.</summary>
    NotFound = 2,
}
