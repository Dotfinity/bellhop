namespace Bellhop.Storage;

/// <summary>Where a dashboard API key is in its life. Revoked and expired are final.</summary>
/// <remarks>Stores keep the value as a number, so a value never changes and a removed one is never reused.</remarks>
public enum ApiKeyState
{
    /// <summary>Created, and neither revoked nor marked expired. It authenticates only until its expiry passes.</summary>
    Active = 0,

    /// <summary>An operator revoked it (<see cref="IJobStore.RevokeApiKeyAsync"/>).</summary>
    Revoked = 1,

    /// <summary>Its expiry passed while it was active, and it was marked so (<see cref="IJobStore.ExpireApiKeysAsync"/>).</summary>
    Expired = 2,
}
