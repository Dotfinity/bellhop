using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The id bounds the SQL stores page their 19-digit ids by: an id is below <see cref="IdCursor.Below"/> exactly when its
/// text sorts before the cursor ordinally, and above <see cref="IdCursor.Above"/> exactly when it sorts after it, for
/// any cursor a <see cref="JobId"/> can hold, a store id or not.
/// </summary>
public sealed class IdCursorTests
{
    /// <summary>
    /// Ids around the edges of the range and of each digit count. JobId takes only a-z, 0-9, '-' and '_', so a cursor
    /// holds no non-ASCII character; '-' sorts below the digits and '_' and the letters above them, which the cursors
    /// below cover.
    /// </summary>
    private static readonly long[] _fixedIds =
    [
        0, 1, 9, 10, 99, 100, 123, 999_999, 1_000_000, 1_234_567_890_123_456_788, 1_234_567_890_123_456_789,
        1_234_567_890_123_456_790, 999_999_999_999_999_999, 1_000_000_000_000_000_000, 9_223_372_036_854_775_806,
        long.MaxValue,
    ];

    [Theory]
    [InlineData("0")]
    [InlineData("-")]
    [InlineData("_")]
    [InlineData("a")]
    [InlineData("z")]
    [InlineData("1")]
    [InlineData("12")]
    [InlineData("12-")]
    [InlineData("12_")]
    [InlineData("12a")]
    [InlineData("12-zz")]
    [InlineData("0000000000000000000")]
    [InlineData("0000000000000000001")]
    [InlineData("0000000000000000123")]
    [InlineData("1234567890123456789")]
    [InlineData("1234567890123456789-")]
    [InlineData("12345678901234567890")]
    [InlineData("1234567890123456789a")]
    [InlineData("123456789012345678")]
    [InlineData("123456789012345678-")]
    [InlineData("123456789012345678a")]
    [InlineData("9223372036854775807")]
    [InlineData("9223372036854775807-")]
    [InlineData("9223372036854775808")]
    [InlineData("9223372036854775806z")]
    [InlineData("922337203685477580")]
    [InlineData("922337203685477580a")]
    [InlineData("9999999999999999999")]
    [InlineData("99999999999999999999")]
    [InlineData("999999999999999999z")]
    [InlineData("9z")]
    [InlineData("0_")]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-308")]
    public void Bounds_SplitTheIds_ExactlyAsOrdinalTextOrderDoes(string cursorText)
    {
        var cursor = new JobId(cursorText);
        var below = IdCursor.Below(cursor);
        var above = IdCursor.Above(cursor);

        foreach (var id in CandidateIds(cursorText))
        {
            var text = id.ToString("D19", CultureInfo.InvariantCulture);
            var order = string.CompareOrdinal(text, cursorText);

            (below is null || id < below).Should().Be(order < 0, "{0} sorts {1} the cursor {2}", text, Side(order), cursorText);
            (id > above).Should().Be(order > 0, "{0} sorts {1} the cursor {2}", text, Side(order), cursorText);
        }
    }

    private static string Side(int order) => order < 0 ? "before" : order > 0 ? "after" : "equal to";

    /// <summary>The fixed ids, and the ids next to the cursor's leading digits padded out with zeros and with nines.</summary>
    private static IEnumerable<long> CandidateIds(string cursor)
    {
        var digits = new string(cursor.TakeWhile(char.IsAsciiDigit).Take(19).ToArray());
        var candidates = new HashSet<long>(_fixedIds);
        foreach (var padded in new[] { digits.PadRight(19, '0'), digits.PadRight(19, '9') })
        {
            if (long.TryParse(padded, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            {
                candidates.Add(id);
                candidates.Add(id - 1);
                candidates.Add(id == long.MaxValue ? id : id + 1);
            }
        }

        return candidates.Where(c => c >= 0);
    }
}
