using System.Buffers;
using System.Diagnostics.CodeAnalysis;

namespace Bellhop.Jobs;

/// <summary>The id a store gives a job. Two ids are equal when their values are the same, character for character.</summary>
/// <remarks>
/// The value is opaque: each store chooses its format. It is 1 to <see cref="MaxLength"/> characters from
/// <c>a-z</c>, <c>0-9</c>, <c>-</c> and <c>_</c>. With no upper case, a case-insensitive database collation cannot
/// take two ids for one, and an id goes into a URL, a key or HTML without escaping.
/// </remarks>
public sealed record JobId
{
    /// <summary>The longest id value, in characters.</summary>
    public const int MaxLength = 64;

    private static readonly SearchValues<char> _allowed =
        SearchValues.Create("-0123456789_abcdefghijklmnopqrstuvwxyz");

    /// <summary>Creates an id from a store's value.</summary>
    /// <param name="value">The value.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="value"/> is empty, too long or holds a character other than <c>a-z</c>, <c>0-9</c>, <c>-</c>
    /// and <c>_</c>.
    /// </exception>
    public JobId(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (value.Length is 0 or > MaxLength)
        {
            throw new ArgumentException($"The id is {value.Length} characters long; 1 to {MaxLength} are allowed.", nameof(value));
        }

        var i = value.AsSpan().IndexOfAnyExcept(_allowed);
        if (i >= 0)
        {
            throw new ArgumentException(
                $"The id holds U+{(int)value[i]:X4} at position {i}; ids use only a-z, 0-9, '-' and '_'.",
                nameof(value));
        }

        Value = value;
    }

    /// <summary>The id of a value from outside, such as a request, without throwing; false when it is not a valid id.</summary>
    internal static bool TryCreate(string value, [NotNullWhen(true)] out JobId? id)
    {
        if (value.Length is 0 or > MaxLength || value.AsSpan().ContainsAnyExcept(_allowed))
        {
            id = null;
            return false;
        }

        id = new JobId(value);
        return true;
    }

    /// <summary>Gets the id's value.</summary>
    public string Value { get; }

    /// <inheritdoc/>
    public override string ToString() => Value;
}
