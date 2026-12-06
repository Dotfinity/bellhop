using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>
/// A page cursor as a bound on a SQL store's ids. Pages order ids by the text a <see cref="JobId"/> holds, ordinally,
/// and the SQL stores write their ids as 19 digits, so the ids whose text sorts before, or after, any cursor, a store id
/// or not, are those below, or above, one number: a seek of an index by id finds the page's start, where a comparison of
/// each row's id as text would read every row before it.
/// </summary>
internal static class IdCursor
{
    private const int _digits = 19;

    /// <summary>
    /// The number the ids whose text sorts before <paramref name="cursor"/> are below: 0 when there are none, null when
    /// every id is.
    /// </summary>
    public static long? Below(JobId cursor)
    {
        var (prefix, length, next) = Lead(cursor.Value);
        ulong bound;
        if (length == _digits)
        {
            // The 19 digits are a store id's text; a longer cursor sorts after it.
            bound = next is null ? prefix : prefix + 1;
        }
        else
        {
            // Every id that starts with the cursor's digits is longer than they are, so it sorts after a cursor that ends
            // there or goes on with '-', and before one that goes on with '_' or a letter.
            var scale = Power(_digits - length);
            bound = next > '9' ? (prefix + 1) * scale : prefix * scale;
        }

        return bound > long.MaxValue ? null : (long)bound;
    }

    /// <summary>
    /// The number the ids whose text sorts after <paramref name="cursor"/> are above: -1 when every id is,
    /// <see cref="long.MaxValue"/> when none is.
    /// </summary>
    public static long Above(JobId cursor)
    {
        var (prefix, length, next) = Lead(cursor.Value);
        ulong first;
        if (length == _digits)
        {
            first = prefix + 1;
        }
        else
        {
            var scale = Power(_digits - length);
            first = next > '9' ? (prefix + 1) * scale : prefix * scale;
        }

        return first == 0 ? -1 : first - 1 >= long.MaxValue ? long.MaxValue : (long)(first - 1);
    }

    /// <summary>The cursor's leading digits, at most 19, as a number; how many there are; and the character after them.</summary>
    private static (ulong Prefix, int Length, char? Next) Lead(string text)
    {
        ulong prefix = 0;
        var length = 0;
        while (length < _digits && length < text.Length && char.IsAsciiDigit(text[length]))
        {
            prefix = (prefix * 10) + (ulong)(text[length] - '0');
            length++;
        }

        return (prefix, length, length < text.Length ? text[length] : null);
    }

    private static ulong Power(int exponent)
    {
        ulong value = 1;
        for (var i = 0; i < exponent; i++)
        {
            value *= 10;
        }

        return value;
    }
}
