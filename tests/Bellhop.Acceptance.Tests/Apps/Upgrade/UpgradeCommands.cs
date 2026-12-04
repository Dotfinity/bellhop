using System.Globalization;
using System.Text.Json;
using Bellhop;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace AcceptanceUpgrade;

/// <summary>
/// The commands the upgrade app answers, one line read from stdin each, with one line written back:
/// <list type="bullet">
/// <item><c>enqueue &lt;step|holds-first-attempt|fails-first-attempt|gives-up|routed-later&gt; &lt;queue&gt; &lt;tag&gt;</c> → <c>created &lt;job id&gt;</c></item>
/// <item><c>schedule-in &lt;seconds&gt; &lt;tag&gt;</c> → a step scheduled that long after the store's current time: <c>created &lt;job id&gt;</c></item>
/// <item><c>continue &lt;parent id&gt; &lt;tag&gt;</c> → a step that runs once the parent succeeds: <c>created &lt;job id&gt;</c></item>
/// <item><c>cancel &lt;job id&gt;</c> → <c>cancelled &lt;the job's state after the call, or none&gt;</c></item>
/// <item><c>get &lt;job id&gt;</c> → <c>job &lt;the job as IJobClient.GetAsync reads it, in JSON, or null&gt;</c></item>
/// <item><c>history &lt;job id&gt;</c> → <c>history &lt;its transitions as IJobStore.GetJobHistoryAsync reads them, in JSON, or null&gt;</c></item>
/// <item><c>stop</c> → no answer; the app stops its host and exits</item>
/// </list>
/// A command that fails answers <c>error &lt;exception type&gt;</c>, never its message, which could hold store details.
/// </summary>
public sealed class UpgradeCommands(IJobClient jobs, IJobStore store)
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
            case ["enqueue", var kind, var queue, var tag]:
                var options = new EnqueueOptions { Queue = queue };
                var created = kind switch
                {
                    "step" => await jobs.EnqueueAsync(new PlainStep(tag), options, ct),
                    "holds-first-attempt" => await jobs.EnqueueAsync(new HoldsFirstAttempt(tag), options, ct),
                    "fails-first-attempt" => await jobs.EnqueueAsync(new FailsFirstAttempt(tag), options, ct),
                    "gives-up" => await jobs.EnqueueAsync(new GivesUp(tag), options, ct),
                    "routed-later" => await jobs.EnqueueAsync(new RoutedLater(tag), options, ct),
                    _ => throw new ArgumentException($"Unknown job kind \"{kind}\"."),
                };
                return $"created {created.JobId}";
            case ["schedule-in", var seconds, var tag]:
                var scheduled = await jobs.ScheduleAsync(new PlainStep(tag), TimeSpan.FromSeconds(Seconds(seconds)), ct: ct);
                return $"created {scheduled.JobId}";
            case ["continue", var parent, var tag]:
                var continuation = await jobs.ContinueWithAsync(new JobId(parent), new PlainStep(tag), ContinuationCondition.OnSuccess, ct: ct);
                return $"created {continuation.JobId}";
            case ["cancel", var id]:
                return $"cancelled {(await jobs.CancelAsync(new JobId(id), ct))?.ToString() ?? "none"}";
            case ["get", var id]:
                var job = await jobs.GetAsync(new JobId(id), ct);
                return "job " + (job is null ? "null" : JsonSerializer.Serialize(new
                {
                    Id = job.Id.Value,
                    job.Name,
                    job.Queue,
                    State = job.State.ToString(),
                    job.Attempt,
                    job.Payload,
                    job.ScheduledAt,
                    job.RetryAt,
                    job.LeaseExpiresAt,
                    ParentId = job.ParentId?.Value,
                }));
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
            default:
                return $"error unknown command \"{string.Join(' ', words)}\"";
        }
    }

    private static int Seconds(string text) => int.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
}
