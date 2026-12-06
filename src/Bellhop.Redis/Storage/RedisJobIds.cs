using System.Globalization;
using Bellhop.Storage;

namespace Bellhop.Redis.Storage;

/// <summary>
/// A namespace's job ids and the scores its index sets file them under: an id is its sequence number as 19 digits, then
/// <c>-</c> and the namespace outside the default one, so the ordinal order of the namespace's ids is their sequence
/// order, and an index set scored by sequence pages in ordinal order.
/// </summary>
/// <remarks>
/// The secondary index may hold ids the store never gave, such as another store's (IJobIndex does not check the job
/// exists). Those are scored below every sequence number, by their first ten characters, so their order in a set is
/// the ordinal order too: Redis orders members of one score by their bytes, which for an id's ASCII characters is
/// the ordinal order.
/// </remarks>
internal sealed class RedisJobIds
{
    /// <summary>The highest sequence number a score holds exactly: a sorted set's score is a double.</summary>
    public const long MaxSequence = (1L << 53) - 1;

    // The characters of an id in ordinal order; a score of an id the store never gave counts them from 1, and 0 for none.
    private const string _alphabet = "-0123456789_abcdefghijklmnopqrstuvwxyz";

    // 39 ^ 10 is below 2 ^ 53, so ten characters give an exact score below every sequence number.
    private const int _foreignPrefixLength = 10;

    private const long _foreignBase = 1L << 53;

    private const int _sequenceDigits = 19;

    private readonly string _suffix;

    /// <summary>Names the ids of a namespace.</summary>
    public RedisJobIds(string namespaceName) => _suffix = namespaceName == StoreNamespace.Default ? "" : "-" + namespaceName;

    /// <summary>The id of the namespace's job with the sequence number.</summary>
    public string IdOf(long sequence) => sequence.ToString("D19", CultureInfo.InvariantCulture) + _suffix;

    /// <summary>The sequence number of an id of the namespace's form; false for any other id.</summary>
    public bool TrySequence(string id, out long sequence)
    {
        sequence = 0;
        return id.Length == _sequenceDigits + _suffix.Length
            && id.AsSpan(_sequenceDigits).SequenceEqual(_suffix)
            && long.TryParse(id.AsSpan(0, _sequenceDigits), NumberStyles.None, CultureInfo.InvariantCulture, out sequence)
            && sequence is >= 1 and <= MaxSequence;
    }

    /// <summary>The score an index set files the id under: its sequence number, or for an id the store never gave one below every sequence number.</summary>
    public long IndexScore(string id) => TrySequence(id, out var sequence) ? sequence : ForeignScore(id);

    /// <summary>The score of an id the store never gave: its first ten characters, below every sequence number.</summary>
    public static long ForeignScore(string id)
    {
        long prefix = 0;
        for (var i = 0; i < _foreignPrefixLength; i++)
        {
            prefix = (prefix * (_alphabet.Length + 1)) + (i < id.Length ? _alphabet.IndexOf(id[i], StringComparison.Ordinal) + 1 : 0);
        }

        return prefix - _foreignBase;
    }

    /// <summary>
    /// The lowest sequence number whose id is at or after <paramref name="id"/> in ordinal order; one more than
    /// <see cref="MaxSequence"/> when none is. Ids of lower sequence numbers come before it, ids of higher ones after.
    /// </summary>
    public long FirstAtOrAfter(string id)
    {
        long low = 1;
        var high = MaxSequence + 1;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (string.CompareOrdinal(IdOf(middle), id) >= 0)
            {
                high = middle;
            }
            else
            {
                low = middle + 1;
            }
        }

        return low;
    }
}
