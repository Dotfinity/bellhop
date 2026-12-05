using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Bellhop;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AcceptanceScenarios;

/// <summary>
/// The commands the scenario app answers, one line read from stdin each, with one line written back. Words are separated by
/// spaces, so no argument holds one.
/// <list type="bullet">
/// <item><c>enqueue &lt;tag&gt;</c>, <c>schedule-in &lt;seconds&gt; &lt;tag&gt;</c> → a PlainStep: <c>created &lt;id&gt;</c></item>
/// <item><c>enqueue-unique &lt;key&gt; &lt;seconds&gt; &lt;tag&gt;</c> → a PlainStep scheduled that far ahead with the unique key: <c>created &lt;id&gt; new|duplicate</c></item>
/// <item><c>continue &lt;parent&gt; &lt;condition&gt; &lt;tag&gt;</c> → a PlainStep continuation: <c>created &lt;id&gt;</c></item>
/// <item><c>chain &lt;tag&gt;...</c> → a chain of PlainSteps: <c>created &lt;id&gt;...</c></item>
/// <item><c>batch &lt;name&gt; &lt;count&gt;</c> → that many PlainSteps and an OnBatchSucceeded Step: <c>batch &lt;batch id&gt; &lt;continuation id&gt; &lt;member id&gt;...</c></item>
/// <item><c>batch-get &lt;batch id&gt;</c> → <c>batch &lt;state, or null&gt;</c></item>
/// <item><c>bulk-square &lt;tag&gt; &lt;value&gt;...</c> → one Square per value in one bulk call, tagged bulk:&lt;tag&gt;: <c>created &lt;id&gt;...</c></item>
/// <item><c>bulk-oversized &lt;tag&gt; &lt;count&gt; &lt;bytes&gt;</c> → one bulk call of that many Sized jobs, tagged bulk:&lt;tag&gt;, the last with a payload of that many bytes</item>
/// <item><c>result-square &lt;id&gt;</c> → <c>result &lt;int&gt;</c>; <c>result-http &lt;id&gt;</c> → <c>result &lt;status and body in JSON&gt;</c></item>
/// <item><c>get &lt;id&gt;</c> and <c>wait &lt;id&gt; &lt;seconds&gt;</c> (IJobClient.WaitForCompletionAsync) → <c>job &lt;JSON, or null&gt;</c></item>
/// <item><c>history &lt;id&gt;</c> → <c>history &lt;JSON, or null&gt;</c>; <c>log &lt;id&gt;</c> → <c>log &lt;the captured log in JSON, or null&gt;</c></item>
/// <item><c>count-tag &lt;tag&gt;</c> → <c>count &lt;n&gt;</c>; <c>query-tag &lt;tag&gt;</c> → <c>ids &lt;id&gt;...</c>, through IJobIndex</item>
/// <item><c>enqueue-tenant &lt;tenant&gt; &lt;tag&gt;</c> → a TenantWork, under the concurrency key tenant:&lt;tenant&gt;: <c>created &lt;id&gt;</c></item>
/// <item><c>rate-limit &lt;key&gt; &lt;limit&gt; &lt;seconds&gt;</c> → a sliding rate limit, through IThrottleManager: <c>set &lt;changed&gt;</c></item>
/// <item><c>enqueue-rated &lt;tag&gt;</c>, <c>enqueue-reporter &lt;tag&gt;</c> → <c>created &lt;id&gt;</c></item>
/// <item><c>enqueue-tagged &lt;tag&gt;</c> → a Tagged job tagged order:&lt;tag&gt;, created under an Activity of its own: <c>created &lt;id&gt; &lt;its trace id&gt;</c></item>
/// <item><c>enqueue-sized &lt;bytes&gt; &lt;tag&gt;</c> → a Sized job with that much padding, tagged sized:&lt;tag&gt;: <c>created &lt;id&gt;</c></item>
/// <item><c>enqueue-http &lt;url&gt; &lt;tag&gt;</c> → an HTTP job that POSTs the tag and needs $.status to be ok: <c>created &lt;id&gt;</c></item>
/// <item><c>enqueue-rolled-back &lt;tag&gt;</c> → a PlainStep enqueued in a transaction of the application's own (<see cref="StoreServer.Connection"/>), which is then rolled back: <c>created &lt;id&gt;</c>, or <c>refused &lt;exception type&gt; capability=&lt;named&gt; store=&lt;named&gt;</c></item>
/// <item><c>recurring &lt;name&gt;</c> → <c>recurring &lt;JSON, or null&gt;</c>; <c>occurrences &lt;name&gt;</c> → <c>occurrences &lt;JSON&gt;</c></item>
/// <item><c>recurring-names</c> → <c>names &lt;name&gt;...</c>, one per recurring job the store holds</item>
/// <item><c>cancel &lt;id&gt;</c> → <c>cancelled &lt;the job's state after the call, or none&gt;</c></item>
/// <item><c>server-version</c> → <c>version &lt;what the store's server reports&gt;</c></item>
/// <item><c>schedule-to &lt;queue&gt; &lt;seconds&gt; &lt;tag&gt;</c> → a PlainStep in that queue, scheduled that far ahead: <c>created &lt;id&gt;</c></item>
/// <item><c>hold &lt;queue&gt; &lt;tag&gt;</c> → a Hold in that queue: <c>created &lt;id&gt;</c>; <c>release &lt;tag&gt;</c> → this node's runs of the tag's Holds finish: <c>released &lt;tag&gt;</c></item>
/// <item><c>hold-unique &lt;queue&gt; &lt;key&gt; &lt;tag&gt;</c> → a Hold in that queue with the unique key: <c>created &lt;id&gt; new|duplicate</c></item>
/// <item><c>hold-keyed &lt;key&gt; &lt;tag&gt;</c> → a KeyedHold under the concurrency key held:&lt;key&gt;: <c>created &lt;id&gt;</c></item>
/// <item><c>hold-last-attempt &lt;tag&gt;</c> → a LastAttemptHold, which holds only its second and last attempt: <c>created &lt;id&gt;</c></item>
/// <item><c>doom &lt;tag&gt;</c> → a Doomed job, dead-lettered at its only attempt: <c>created &lt;id&gt;</c></item>
/// <item><c>health</c> → <c>health &lt;status&gt; &lt;description&gt;...</c>, through HealthCheckService</item>
/// <item><c>clocks</c> → <c>clocks &lt;this node's time&gt; &lt;the store's time&gt;</c>, both round-trip formatted</item>
/// <item><c>stop</c> → no answer; the app stops its host and exits</item>
/// </list>
/// A command that fails answers <c>error &lt;exception type&gt;</c>, never its message, which could hold store details.
/// </summary>
public sealed class ScenarioCommands(
    IJobClient jobs,
    IJobStore store,
    IJobIndex index,
    IThrottleManager throttles,
    StoreServer server,
    HoldGate holds,
    HealthCheckService health,
    TimeProvider time)
{
    /// <returns>False for <c>stop</c>, true for any other line.</returns>
    public async Task<bool> RunAsync(string line, TextWriter output, CancellationToken ct)
    {
        string[] words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words is ["stop"])
        {
            return false;
        }

        string answer;
        try
        {
            answer = await AnswerAsync(words, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            answer = $"error {exception.GetType().FullName}";
        }

        await output.WriteLineAsync(answer.ReplaceLineEndings(" "));
        await output.FlushAsync(ct);
        return true;
    }

    private async Task<string> AnswerAsync(string[] words, CancellationToken ct)
    {
        switch (words)
        {
            case ["enqueue", var tag]:
                return Created(await jobs.EnqueueAsync(new PlainStep(tag), ct: ct));
            case ["schedule-in", var seconds, var tag]:
                return Created(await jobs.ScheduleAsync(new PlainStep(tag), TimeSpan.FromSeconds(Number(seconds)), ct: ct));
            case ["enqueue-unique", var key, var seconds, var tag]:
                var unique = await jobs.ScheduleAsync(new PlainStep(tag), TimeSpan.FromSeconds(Number(seconds)), new EnqueueOptions { UniqueKey = key }, ct);
                return $"created {unique.JobId} {(unique.WasDuplicate ? "duplicate" : "new")}";
            case ["continue", var parent, var condition, var tag]:
                return Created(await jobs.ContinueWithAsync(new JobId(parent), new PlainStep(tag), Enum.Parse<ContinuationCondition>(condition), ct: ct));
            case ["chain", .. var tags]:
                return Created(await jobs.ChainAsync([.. tags.Select(t => new ChainStep(new PlainStep(t)))], ct));
            case ["batch", var name, var count]:
                var batch = await jobs.CreateBatchAsync(
                    name,
                    [.. Enumerable.Range(1, Number(count)).Select(i => new BatchJob(new PlainStep($"{name}-{i}")))],
                    [new BatchContinuation(new PlainStep($"{name}-done"), ContinuationCondition.OnBatchSucceeded)],
                    ct);
                return $"batch {batch.BatchId} {batch.Continuations[0].JobId} {string.Join(' ', batch.Jobs.Select(j => j.JobId))}";
            case ["batch-get", var batchId]:
                return $"batch {(await jobs.GetBatchAsync(batchId, ct))?.State.ToString() ?? "null"}";
            case ["bulk-square", var tag, .. var values]:
                return Created(await jobs.EnqueueManyAsync(values.Select(v => new Square(Number(v))), _ => Tagged("bulk", tag), ct));
            case ["bulk-oversized", var tag, var count, var bytes]:
                var sized = Enumerable.Range(1, Number(count)).Select(i => new Sized($"{tag}-{i}", i == Number(count) ? new string('x', Number(bytes)) : ""));
                return Created(await jobs.EnqueueManyAsync(sized, _ => Tagged("bulk", tag), ct));
            case ["result-square", var id]:
                return $"result {(await jobs.GetResultAsync<int>(new JobId(id), ct)).ToString(CultureInfo.InvariantCulture)}";
            case ["result-http", var id]:
                var response = await jobs.GetResultAsync<HttpJobResponse>(new JobId(id), ct);
                return "result " + JsonSerializer.Serialize(new { response?.StatusCode, response?.Body });
            case ["get", var id]:
                return "job " + Json(await jobs.GetAsync(new JobId(id), ct));
            case ["wait", var id, var seconds]:
                return "job " + Json(await jobs.WaitForCompletionAsync(new JobId(id), TimeSpan.FromSeconds(Number(seconds)), ct));
            case ["history", var id]:
                var history = await store.GetJobHistoryAsync(new JobId(id), ct);
                return "history " + (history is null ? "null" : JsonSerializer.Serialize(history.Select(t => new
                {
                    From = t.From?.ToString(),
                    To = t.To.ToString(),
                    Reason = t.Reason.ToString(),
                    t.Node,
                    t.At,
                })));
            case ["log", var id]:
                var log = await store.GetJobLogAsync(new JobId(id), ct);
                return "log " + (log is null ? "null" : JsonSerializer.Serialize(new
                {
                    log.Truncated,
                    Lines = log.Lines.Select(l => new { Level = l.Level.ToString(), l.Category, l.Message, l.Attempt }),
                }));
            case ["count-tag", var tag]:
                return $"count {(await index.CountAsync(IJobIndex.TagIndex, tag, ct)).ToString(CultureInfo.InvariantCulture)}";
            case ["query-tag", var tag]:
                var ids = await index.QueryAsync(IJobIndex.TagIndex, tag, new JobIndexPage(JobIndexPage.MaxSize, null), ct);
                return string.Join(' ', ["ids", .. ids.Select(i => i.Value)]);
            case ["enqueue-tenant", var tenant, var tag]:
                return Created(await jobs.EnqueueAsync(new TenantWork(tenant, tag), ct: ct));
            case ["rate-limit", var key, var limit, var seconds]:
                var set = await throttles.SetRateLimitAsync(key, new RateLimit(Number(limit), TimeSpan.FromSeconds(Number(seconds)), RateLimitWindow.Sliding), ct);
                return $"set {set}";
            case ["enqueue-rated", var tag]:
                return Created(await jobs.EnqueueAsync(new Rated(tag), ct: ct));
            case ["enqueue-reporter", var tag]:
                return Created(await jobs.EnqueueAsync(new Reporter(tag), ct: ct));
            case ["enqueue-tagged", var tag]:
                using (var activity = new Activity("scenario-acceptance").SetIdFormat(ActivityIdFormat.W3C).Start())
                {
                    var tagged = await jobs.EnqueueAsync(new Tagged(tag), Tagged("order", tag), ct);
                    return $"created {tagged.JobId} {activity.TraceId.ToHexString()}";
                }

            case ["enqueue-sized", var bytes, var tag]:
                return Created(await jobs.EnqueueAsync(new Sized(tag, new string('x', Number(bytes))), Tagged("sized", tag), ct));
            case ["enqueue-http", var url, var tag]:
                return Created(await jobs.EnqueueAsync(
                    new HttpRequestJob
                    {
                        Method = "POST",
                        Url = new Uri(url),
                        Body = JsonSerializer.Serialize(new { tag }),
                        ContentType = "application/json",
                        SuccessPredicate = new HttpSuccessPredicate { Path = "$.status", EqualTo = "ok" },
                        Timeout = TimeSpan.FromSeconds(10),
                    },
                    ct: ct));
            case ["enqueue-rolled-back", var tag]:
                return await EnqueueRolledBackAsync(tag, ct);
            case ["recurring", var name]:
                var recurring = await store.GetRecurringJobAsync(name, ct);
                return "recurring " + (recurring is null ? "null" : JsonSerializer.Serialize(new
                {
                    recurring.Name,
                    Origin = recurring.Origin.ToString(),
                    State = recurring.State.ToString(),
                    recurring.JobName,
                    recurring.Schedule,
                    recurring.NextRunAt,
                    recurring.ActiveFrom,
                    recurring.ActiveUntil,
                }));
            case ["recurring-names"]:
                return string.Join(' ', ["names", .. (await store.GetRecurringJobsAsync(ct)).Select(r => r.Name)]);
            case ["occurrences", var name]:
                var occurrences = await store.GetOccurrencesAsync(name, ct);
                return "occurrences " + JsonSerializer.Serialize(occurrences.Select(o => new { o.ScheduledFor, JobId = o.JobId?.Value }));
            case ["cancel", var id]:
                return $"cancelled {(await jobs.CancelAsync(new JobId(id), ct))?.ToString() ?? "none"}";
            case ["server-version"]:
                return "version " + await server.VersionAsync(ct);
            case ["schedule-to", var queue, var seconds, var tag]:
                return Created(await jobs.ScheduleAsync(new PlainStep(tag), TimeSpan.FromSeconds(Number(seconds)), new EnqueueOptions { Queue = queue }, ct));
            case ["hold", var queue, var tag]:
                return Created(await jobs.EnqueueAsync(new Hold(tag), new EnqueueOptions { Queue = queue }, ct));
            case ["hold-unique", var queue, var key, var tag]:
                var held = await jobs.EnqueueAsync(new Hold(tag), new EnqueueOptions { Queue = queue, UniqueKey = key }, ct);
                return $"created {held.JobId} {(held.WasDuplicate ? "duplicate" : "new")}";
            case ["release", var tag]:
                holds.Release(tag);
                return $"released {tag}";
            case ["hold-keyed", var key, var tag]:
                return Created(await jobs.EnqueueAsync(new KeyedHold(key, tag), ct: ct));
            case ["hold-last-attempt", var tag]:
                return Created(await jobs.EnqueueAsync(new LastAttemptHold(tag), ct: ct));
            case ["doom", var tag]:
                return Created(await jobs.EnqueueAsync(new Doomed(tag), ct: ct));
            case ["health"]:
                var report = await health.CheckHealthAsync(ct);
                return $"health {report.Status} {string.Join(" ", report.Entries.Values.Select(e => e.Description))}";
            case ["clocks"]:
                var nodeNow = time.GetUtcNow();
                var storeNow = await store.GetUtcNowAsync(ct);
                return string.Create(CultureInfo.InvariantCulture, $"clocks {nodeNow:O} {storeNow:O}");
            default:
                return $"error unknown command \"{string.Join(' ', words)}\"";
        }
    }

    // The application's own transaction: the job is created in it, and the transaction is rolled back.
    private async Task<string> EnqueueRolledBackAsync(string tag, CancellationToken ct)
    {
        await using var connection = server.Connection();
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        EnqueueResult created;
        try
        {
            created = await jobs.EnqueueAsync(new PlainStep(tag), new EnqueueOptions { Transaction = transaction }, ct);
        }
        catch (NotSupportedException refused)
        {
            var named = refused.Message;
            return $"refused {refused.GetType().FullName} capability={named.Contains(nameof(StoreCapabilities.TransactionalEnqueue), StringComparison.Ordinal)} " +
                $"store={named.Contains(server.Store, StringComparison.Ordinal)}";
        }

        await transaction.RollbackAsync(ct);
        return Created(created);
    }

    private static EnqueueOptions Tagged(string key, string value) => new() { Tags = [$"{key}:{value}"] };

    private static string Created(EnqueueResult created) => $"created {created.JobId}";

    private static string Created(IEnumerable<EnqueueResult> created) => string.Join(' ', ["created", .. created.Select(c => c.JobId.Value)]);

    private static string Json(JobInfo? job) => job is null ? "null" : JsonSerializer.Serialize(new
    {
        Id = job.Id.Value,
        job.Name,
        State = job.State.ToString(),
        job.Queue,
        job.Attempt,
        job.CreatedAt,
        job.ScheduledAt,
        ParentId = job.ParentId?.Value,
        ContinuationCondition = job.ContinuationCondition?.ToString(),
        job.BatchId,
        job.UniqueKey,
        job.Tags,
        job.CorrelationId,
        Progress = job.Progress is null ? null : new { job.Progress.Fraction, job.Progress.Message, job.Progress.Attempt },
    });

    private static int Number(string text) => int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
}
