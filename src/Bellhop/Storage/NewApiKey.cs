namespace Bellhop.Storage;

/// <summary>
/// A dashboard API key for <see cref="IJobStore.CreateApiKeyAsync"/> to store: its record, with a hash of the key in
/// place of the key, which never reaches the store.
/// </summary>
public sealed class NewApiKey
{
    /// <summary>The longest name a key may have, in characters.</summary>
    public const int MaxNameLength = 64;

    /// <summary>The length of <see cref="KeyHash"/>: a SHA-256 hash in hexadecimal digits.</summary>
    public const int KeyHashLength = 64;

    /// <summary>The longest <see cref="CreatedBy"/> every store keeps, in UTF-16 characters.</summary>
    public const int MaxCreatedByLength = 1000;

    /// <summary>The longest <see cref="Dashboard"/> every store keeps, in UTF-16 characters.</summary>
    public const int MaxDashboardLength = 256;

    /// <summary>
    /// Gets the key's name, unique in the store's namespace among keys in every state: 1 to <see cref="MaxNameLength"/>
    /// lowercase ASCII letters, digits, '.', '_' and '-', starting with a letter or a digit. The requests the key
    /// authenticates carry the principal name "apikey:" followed by it.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>Gets what the key lets a script do.</summary>
    public required ApiKeyScope Scope { get; init; }

    /// <summary>
    /// Gets the SHA-256 hash of the key's text, as <see cref="KeyHashLength"/> lowercase hexadecimal digits. Stores keep it
    /// exactly and compare it ordinally.
    /// </summary>
    public required string KeyHash { get; init; }

    /// <summary>
    /// Gets the principal name of the operator who creates the key: not empty, at most <see cref="MaxCreatedByLength"/>
    /// characters, with no NUL character or unpaired surrogate.
    /// </summary>
    public required string CreatedBy { get; init; }

    /// <summary>
    /// Gets the path of the dashboard the key is created on, the only dashboard it authenticates on, as the dashboard
    /// shows it: "/jobs", or "/" at the root. Not blank, at most <see cref="MaxDashboardLength"/> characters, with no NUL
    /// character or unpaired surrogate. Stores keep it exactly; it is no part of a key's uniqueness, so a name and a hash
    /// stay unique in the namespace across every dashboard.
    /// </summary>
    public required string Dashboard { get; init; }

    /// <summary>Gets when the key is created, by the creating node's clock.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Gets when the key stops authenticating, later than <see cref="CreatedAt"/>; null for a key that never expires.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Why <paramref name="name"/> is not a key name; null when it is one. It never quotes the name.</summary>
    internal static string? FindNameProblem(string name)
    {
        if (name.Length is 0 or > MaxNameLength)
        {
            return $"A key's name has 1 to {MaxNameLength} characters; this one has {name.Length}.";
        }

        if (!IsLowerLetterOrDigit(name[0]))
        {
            return "A key's name starts with a lowercase letter or a digit.";
        }

        foreach (var c in name)
        {
            if (!IsLowerLetterOrDigit(c) && c is not ('.' or '_' or '-'))
            {
                return "A key's name holds only lowercase letters a to z, digits, '.', '_' and '-'.";
            }
        }

        return null;
    }

    /// <summary>Why <paramref name="dashboard"/> cannot be kept as a key's dashboard; null when it can. It never quotes it.</summary>
    internal static string? FindDashboardProblem(string dashboard) =>
        StoreText.FindProblem(dashboard, MaxDashboardLength, allowBlank: false);

    /// <exception cref="ArgumentException"><paramref name="name"/> is not a key name; the message never quotes it.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    internal static void RequireName(string name, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(name, parameterName);
        if (FindNameProblem(name) is { } problem)
        {
            throw new ArgumentException(problem, parameterName);
        }
    }

    /// <exception cref="ArgumentException"><paramref name="keyHash"/> is not <see cref="KeyHashLength"/> lowercase hexadecimal digits.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="keyHash"/> is null.</exception>
    internal static void RequireKeyHash(string keyHash, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(keyHash, parameterName);
        if (keyHash.Length != KeyHashLength || !keyHash.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
        {
            throw new ArgumentException($"A key hash is {KeyHashLength} lowercase hexadecimal digits.", parameterName);
        }
    }

    /// <exception cref="ArgumentNullException"><paramref name="key"/> or one of its texts is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The scope is not view or operate.</exception>
    /// <exception cref="ArgumentException">
    /// The name, the hash, the creator or the dashboard is not valid, or the expiry is not later than the creation time.
    /// </exception>
    internal static void Validate(NewApiKey key, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(key, parameterName);
        RequireName(key.Name, parameterName);
        RequireKeyHash(key.KeyHash, parameterName);
        if (key.Scope is not (ApiKeyScope.View or ApiKeyScope.Operate))
        {
            throw new ArgumentOutOfRangeException(parameterName, key.Scope, "A key's scope is view or operate.");
        }

        ArgumentNullException.ThrowIfNull(key.CreatedBy, parameterName);
        if (StoreText.FindProblem(key.CreatedBy, MaxCreatedByLength, allowBlank: true) is { } problem)
        {
            throw new ArgumentException($"The key's creator is not valid. {problem}", parameterName);
        }

        ArgumentNullException.ThrowIfNull(key.Dashboard, parameterName);
        if (FindDashboardProblem(key.Dashboard) is { } dashboardProblem)
        {
            throw new ArgumentException($"The key's dashboard is not valid. {dashboardProblem}", parameterName);
        }

        if (key.ExpiresAt is { } expiresAt && expiresAt <= key.CreatedAt)
        {
            throw new ArgumentException("A key's expiry is later than its creation.", parameterName);
        }
    }

    private static bool IsLowerLetterOrDigit(char c) => c is >= 'a' and <= 'z' || char.IsAsciiDigit(c);
}
