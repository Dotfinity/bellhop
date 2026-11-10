namespace Bellhop;

/// <summary>The id a store gives a job. Ids are compared ordinally and case-sensitively.</summary>
/// <remarks>
/// The value is opaque: each store chooses its format. It is 1 to <see cref="MaxLength"/> visible ASCII characters,
/// U+0021 to U+007E. Outside ASCII, .NET's ordinal (UTF-16) order and the code-point or byte order of most databases
/// disagree, so this keeps the order of ids, and with it paging, the same in every store.
/// </remarks>
public sealed record JobId
{
    /// <summary>The longest id value, in characters.</summary>
    public const int MaxLength = 64;

    /// <summary>Creates an id from a store's value.</summary>
    /// <param name="value">The value.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="value"/> is empty, too long or not visible ASCII.</exception>
    public JobId(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (value.Length is 0 or > MaxLength)
        {
            throw new ArgumentException($"The id is {value.Length} characters long; 1 to {MaxLength} are allowed.", nameof(value));
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] is < '!' or > '~')
            {
                throw new ArgumentException(
                    $"The id holds U+{(int)value[i]:X4} at position {i}; ids are visible ASCII, U+0021 to U+007E.",
                    nameof(value));
            }
        }

        Value = value;
    }

    /// <summary>Gets the id's value.</summary>
    public string Value { get; }

    /// <inheritdoc/>
    public override string ToString() => Value;
}
