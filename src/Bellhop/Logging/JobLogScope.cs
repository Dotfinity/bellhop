using System.Collections;
using System.Globalization;
using Bellhop.Jobs;

namespace Bellhop.Logging;

/// <summary>The job's identity as structured scope values, which providers that read scopes attach to each entry.</summary>
internal sealed class JobLogScope(JobId jobId, string jobName, int attempt) : IReadOnlyList<KeyValuePair<string, object?>>
{
    public const string JobIdKey = "JobId";
    public const string JobNameKey = "JobName";
    public const string AttemptKey = "Attempt";

    public int Count => 3;

    public KeyValuePair<string, object?> this[int index] => index switch
    {
        0 => new(JobIdKey, jobId.Value),
        1 => new(JobNameKey, jobName),
        2 => new(AttemptKey, attempt),
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
    {
        for (var i = 0; i < Count; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"Job {jobId.Value} ({jobName}), attempt {attempt}");
}
