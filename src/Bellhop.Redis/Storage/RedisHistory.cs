using System.Globalization;
using System.Text;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Redis.Storage;

/// <summary>
/// A job's history list: each entry one transition, packed (<see cref="RedisText.Pack"/>) as the state it went to, the
/// state it came from, its time, its node, its reason, the failure's type, message and stack trace, and the lease token
/// of the claim that started an attempt.
/// </summary>
/// <remarks>
/// The store passes a script the middle of an entry, from the state it came from to the failure; the script puts the
/// state it moves the job to in front, as only it may decide it, and the claim's lease token, or a missing one, behind.
/// A detachment is kept in the job's hash under the attempt's lease token, as a list entry is never rewritten.
/// </remarks>
internal static class RedisHistory
{
    private const int _fieldCount = 9;

    /// <summary>The middle of an entry, which a script completes.</summary>
    public static string Middle(JobState? from, long at, string node, JobTransitionReason reason, JobFailure? failure = null) =>
        Pack(from is { } state ? Number((int)state) : null) + AfterFrom(at, node, reason, failure);

    /// <summary>
    /// The middle of an entry after the state the job came from, for a script that decides that state too and puts it
    /// in front as a packed text.
    /// </summary>
    public static string AfterFrom(long at, string node, JobTransitionReason reason, JobFailure? failure = null)
    {
        var packed = new StringBuilder();
        RedisText.Append(packed, RedisText.Integer(at));
        RedisText.Append(packed, node);
        RedisText.Append(packed, Number((int)reason));
        RedisText.Append(packed, failure?.ExceptionType);
        RedisText.Append(packed, failure?.Message);
        RedisText.Append(packed, failure?.StackTrace);
        return packed.ToString();
    }

    /// <summary>The transitions of a history list, oldest first, with each attempt's detachment from the job's hash.</summary>
    /// <param name="entries">The list's entries.</param>
    /// <param name="detachments">The detachment of each lease token that has one.</param>
    public static IReadOnlyList<JobTransition> Read(IEnumerable<string> entries, IReadOnlyDictionary<string, AttemptDetachment> detachments)
    {
        var transitions = new List<JobTransition>();
        foreach (var entry in entries)
        {
            var fields = RedisText.Unpack(entry);
            if (fields.Count != _fieldCount)
            {
                throw new FormatException($"A stored transition has {fields.Count} fields rather than {_fieldCount}.");
            }

            transitions.Add(new JobTransition
            {
                To = (JobState)Parse(fields[0]!),
                From = fields[1] is { } from ? (JobState)Parse(from) : null,
                At = RedisText.Time(RedisText.ParseInteger(fields[2]!)),
                Node = fields[3]!,
                Reason = (JobTransitionReason)Parse(fields[4]!),
                Failure = fields[5] is { } type ? new JobFailure(type, fields[6] ?? "", fields[7] ?? "") : null,
                Detachment = fields[8] is { } token && detachments.TryGetValue(token, out var detachment) ? detachment : null,
            });
        }

        return transitions;
    }

    /// <summary>The lease tokens of the claims a history records.</summary>
    public static IEnumerable<string> Tokens(IEnumerable<string> entries) =>
        entries.Select(e => RedisText.Unpack(e)).Where(f => f.Count == _fieldCount && f[8] is not null).Select(f => f[8]!);

    private static string Pack(string? text) => RedisText.Pack(text);

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static int Parse(string text) => int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
}
