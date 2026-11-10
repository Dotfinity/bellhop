namespace Bellhop;

/// <summary>The id a store gives a job. Ids are compared ordinally and case-sensitively.</summary>
/// <remarks>
/// The value is opaque: each store chooses its format. It is at most <see cref="MaxLength"/> characters, not blank,
/// and holds no NUL character or unpaired surrogate, so every store can keep it as text.
/// </remarks>
public sealed record JobId
{
    /// <summary>The longest id value, in UTF-16 code units.</summary>
    public const int MaxLength = 64;

    /// <summary>Creates an id from a store's value.</summary>
    /// <param name="value">The value.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="value"/> is blank, too long or not storable text.</exception>
    public JobId(string value)
    {
        StoreText.Validate(value, MaxLength, allowBlank: false, nameof(value));
        Value = value;
    }

    /// <summary>Gets the id's value.</summary>
    public string Value { get; }

    /// <inheritdoc/>
    public override string ToString() => Value;
}
