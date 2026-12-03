namespace Bellhop.Storage;

/// <summary>A dashboard API key's stored record: everything about the key except the key, of which only a hash is kept.</summary>
public sealed class ApiKeyInfo
{
    /// <summary>Gets the key's name, unique in its namespace (<see cref="NewApiKey.Name"/>).</summary>
    public required string Name { get; init; }

    /// <summary>Gets what the key lets a script do.</summary>
    public required ApiKeyScope Scope { get; init; }

    /// <summary>Gets the hash of the key's text, as <see cref="NewApiKey.KeyHash"/> gave it.</summary>
    public required string KeyHash { get; init; }

    /// <summary>Gets the principal name of the operator who created the key.</summary>
    public required string CreatedBy { get; init; }

    /// <summary>
    /// Gets the path of the dashboard the key was created on, the only dashboard it authenticates on, exactly as
    /// <see cref="NewApiKey.Dashboard"/> gave it.
    /// </summary>
    public required string Dashboard { get; init; }

    /// <summary>Gets when the key was created, as <see cref="NewApiKey.CreatedAt"/> gave it, at the store's time resolution.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets when the key stops authenticating, at the store's time resolution; null for a key that never expires.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Gets where the key is in its life, as the store last recorded it. An active key past its expiry does not authenticate.</summary>
    public required ApiKeyState State { get; init; }
}
