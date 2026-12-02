using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// Captured log lines written and read through the store's own members, for tests of what keeps or removes a job's log.
/// A line can only be appended while a run holds the job, so a test claims the job first.
/// </summary>
internal static class CapturedLog
{
    /// <summary>A limit no test's lines reach.</summary>
    public const long Limit = 1024 * 1024;

    /// <summary>When every line made here was written: whole seconds in UTC, which every store keeps exactly.</summary>
    public static readonly DateTimeOffset At = new(2026, 3, 1, 9, 30, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A line of the handler's category at Information, with no properties and no exception.</summary>
    public static JobLogLine Line(string message, int attempt = 1) => new()
    {
        At = At,
        Level = LogLevel.Information,
        Category = "Tests.Handler",
        Message = message,
        Attempt = attempt,
    };

    /// <summary>Appends a line per message under the run's lease token, and asserts every one was stored.</summary>
    public static async Task AppendAsync(IJobStore store, JobId id, string leaseToken, params string[] messages)
    {
        var append = new JobLogAppend { Lines = messages.Select(m => Line(m)).ToArray(), Limit = Limit };
        (await store.AppendJobLogAsync(id, leaseToken, append, Ct)).Should().Be(JobLogAppendOutcome.Appended, "job {0} is held by the run", id);
    }

    /// <summary>The messages of the job's stored lines, in the order they were written; null when the store has no such job.</summary>
    public static async Task<IReadOnlyList<string>?> MessagesAsync(IJobStore store, JobId id) =>
        (await store.GetJobLogAsync(id, Ct))?.Lines.Select(l => l.Message).ToList();
}
