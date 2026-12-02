using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Bellhop.Redis;

// What a running job's handler writes beside its outcome: its captured log and its progress.
internal sealed partial class RedisJobStore
{
    /// <summary>The most lines one call of the append script stores; an append with more makes several calls.</summary>
    private const int MaxLinesPerScript = 500;

    /// <summary>The entry that ends a log marked truncated; a line is a packed list, which never reads so.</summary>
    private const string TruncationMark = "truncated";

    /// <inheritdoc/>
    /// <remarks>
    /// The lines go to the job's log list, each packed with every field, and the log's size to the job's hash; a log marked
    /// truncated ends with a mark. One script call stores at most 500 lines; an append with more makes one call per 500,
    /// each atomic, so another writer's lines may come between them and a run that loses the job between them keeps the
    /// lines stored before. Lines past what the limit could ever take are dropped before any is sent.
    /// </remarks>
    public async Task<JobLogAppendOutcome> AppendJobLogAsync(JobId jobId, string leaseToken, JobLogAppend append, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobLogAppend.Validate(append, nameof(append));
        ct.ThrowIfCancellationRequested();

        // A line that alone takes the lines before it past the limit cannot fit whatever the log holds: the cut is there.
        var lines = new List<JobLogLine>(append.Lines.Count);
        var sizes = new List<long>(append.Lines.Count);
        var truncated = append.Truncated;
        long total = 0;
        foreach (var line in append.Lines)
        {
            var size = line.Size;
            if (total + size > append.Limit)
            {
                truncated = true;
                break;
            }

            lines.Add(line);
            sizes.Add(size);
            total += size;
        }

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);
        RedisKey[] keys = [_keys.Job(jobId), _keys.Log(jobId.Value)];
        var start = 0;
        do
        {
            var count = Math.Min(lines.Count - start, MaxLinesPerScript);
            var last = start + count == lines.Count;
            var arguments = new List<RedisValue>((2 * count) + 4)
            {
                leaseToken,
                RedisText.Integer(append.Limit),
                last && truncated ? "1" : "",
                RedisText.Integer(count),
            };
            for (var i = start; i < start + count; i++)
            {
                arguments.Add(RedisText.Integer(sizes[i]));
                arguments.Add(PackLine(lines[i]));
            }

            var reply = (string?)await RedisScripts.AppendJobLog.EvaluateAsync(database, keys, now, [.. arguments]).ConfigureAwait(false);
            switch (reply)
            {
                case "NOTHELD":
                    return JobLogAppendOutcome.NotHeld;
                case "TRUNCATED":
                    return JobLogAppendOutcome.Truncated;
                case "APPENDED":
                    break;
                default:
                    throw new InvalidOperationException($"The append-job-log script answered \"{reply}\", which is not an outcome of an append.");
            }

            start += count;
        }
        while (start < lines.Count);

        return JobLogAppendOutcome.Appended;
    }

    /// <inheritdoc/>
    /// <remarks>The job's state and its log list are read in one round trip; the log list is one read.</remarks>
    public async Task<JobLog?> GetJobLogAsync(JobId jobId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var state = database.HashGetAsync(_keys.Job(jobId), RedisJobFields.State);
        var list = database.ListRangeAsync(_keys.Log(jobId.Value));
        if ((await state.ConfigureAwait(false)).IsNull)
        {
            return null;
        }

        var entries = await list.ConfigureAwait(false);
        var truncated = entries.Length > 0 && entries[^1] == TruncationMark;
        var lines = entries.Take(truncated ? entries.Length - 1 : entries.Length).Select(e => UnpackLine((string)e!)).ToList();
        return new JobLog { Lines = lines, Truncated = truncated, Size = lines.Sum(l => l.Size) };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// When the job's hash is missing and this store claimed the run, a reset may have erased it: the store re-creates the
    /// record, keeping the lease's deadline, where the recreate-run script allows it, and writes the progress once more.
    /// </remarks>
    public async Task<bool> SetJobProgressAsync(JobId jobId, string leaseToken, double fraction, string? message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        ArgumentNullException.ThrowIfNull(leaseToken);
        JobProgress.Validate(fraction, message);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(_keys.NamespaceRoute, ct).ConfigureAwait(false);
        for (var attempt = 1; ; attempt++)
        {
            var reply = await RedisScripts.SetJobProgress.EvaluateAsync(
                database,
                [_keys.Job(jobId)],
                now,
                leaseToken,
                fraction.ToString("R", CultureInfo.InvariantCulture),
                message is null ? "" : "1",
                message ?? "").ConfigureAwait(false);
            if (!IsReply(reply, MissingReply))
            {
                return (long)reply == 1;
            }

            // A reset may have erased the record of a run this store claimed: re-created, it takes the write once more.
            if (attempt > 1 || !TryGetRun(jobId, leaseToken, out var run))
            {
                return false;
            }

            var recreation = await RecreateRunAsync(database, now, leaseToken, run, 0, ct).ConfigureAwait(false);
            if (recreation.Deadline is null && !recreation.Present)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// A log line as the log list keeps it: packed, its time as UTC ticks and offset minutes, its level, category,
    /// message, exception, attempt and the number of its properties, then each property's key and value.
    /// </summary>
    private static string PackLine(JobLogLine line)
    {
        var texts = new List<string?>(8 + (2 * line.Properties.Count))
        {
            RedisText.Integer(line.At.UtcTicks),
            RedisText.Integer((long)line.At.Offset.TotalMinutes),
            RedisText.Integer((int)line.Level),
            line.Category,
            line.Message,
            line.Exception,
            RedisText.Integer(line.Attempt),
            RedisText.Integer(line.Properties.Count),
        };
        foreach (var (key, value) in line.Properties)
        {
            texts.Add(key);
            texts.Add(value);
        }

        return RedisText.Pack(texts);
    }

    private static JobLogLine UnpackLine(string packed)
    {
        var texts = RedisText.Unpack(packed);
        var count = (int)RedisText.ParseInteger(texts[7]!);
        var properties = new KeyValuePair<string, string?>[count];
        for (var i = 0; i < count; i++)
        {
            properties[i] = new KeyValuePair<string, string?>(texts[8 + (2 * i)]!, texts[9 + (2 * i)]);
        }

        return new JobLogLine
        {
            At = new DateTimeOffset(RedisText.ParseInteger(texts[0]!), TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(RedisText.ParseInteger(texts[1]!))),
            Level = (LogLevel)RedisText.ParseInteger(texts[2]!),
            Category = texts[3]!,
            Message = texts[4]!,
            Exception = texts[5],
            Attempt = (int)RedisText.ParseInteger(texts[6]!),
            Properties = properties,
        };
    }
}
