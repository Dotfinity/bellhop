using System.Globalization;
using Bellhop;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AcceptanceApps;

/// <summary>
/// The commands an acceptance app answers, one line read from stdin each, with one line written back:
/// <list type="bullet">
/// <item><c>enqueue &lt;ping|fails-once|always-fails|holds-first-attempt&gt; &lt;tag&gt;</c> → <c>enqueued &lt;job id&gt;</c></item>
/// <item><c>enqueue-to &lt;queue&gt; &lt;tag&gt;</c> → a ping in that queue: <c>enqueued &lt;job id&gt;</c></item>
/// <item><c>schedule-in &lt;seconds&gt; &lt;tag&gt;</c> → a ping scheduled that long after the store's current time: <c>scheduled &lt;job id&gt;</c></item>
/// <item><c>schedule-at &lt;seconds&gt; &lt;tag&gt;</c> → a ping scheduled for this node's clock plus that long: <c>scheduled &lt;job id&gt;</c></item>
/// <item><c>pause-recurring &lt;name&gt;</c> → <c>paused &lt;true|false&gt;</c>, whether it was active</item>
/// <item><c>health</c> → <c>health &lt;status&gt; &lt;description&gt;</c></item>
/// <item><c>telemetry</c> → <c>telemetry &lt;json&gt;</c>, see <see cref="TelemetryCounts"/></item>
/// <item><c>stop</c> → no answer; the app stops its host and exits</item>
/// </list>
/// A command that fails answers <c>error &lt;exception type&gt;</c>, never its message, which could hold store details.
/// </summary>
public sealed class NodeCommands(IJobClient jobs, IRecurringJobManager recurring, HealthCheckService health, TelemetryCounts telemetry, TimeProvider time)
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
            case ["enqueue", var kind, var tag]:
                var created = kind switch
                {
                    "ping" => await jobs.EnqueueAsync(new Ping(tag), ct: ct),
                    "fails-once" => await jobs.EnqueueAsync(new FailsOnce(tag), ct: ct),
                    "always-fails" => await jobs.EnqueueAsync(new AlwaysFails(tag), ct: ct),
                    "holds-first-attempt" => await jobs.EnqueueAsync(new HoldsFirstAttempt(tag), ct: ct),
                    _ => throw new ArgumentException($"Unknown job kind \"{kind}\"."),
                };
                return $"enqueued {created.JobId}";
            case ["enqueue-to", var queue, var tag]:
                var queued = await jobs.EnqueueAsync(new Ping(tag), new EnqueueOptions { Queue = queue }, ct);
                return $"enqueued {queued.JobId}";
            case ["schedule-in", var seconds, var tag]:
                var delayed = await jobs.ScheduleAsync(new Ping(tag), TimeSpan.FromSeconds(Seconds(seconds)), ct: ct);
                return $"scheduled {delayed.JobId}";
            case ["schedule-at", var seconds, var tag]:
                var at = await jobs.ScheduleAsync(new Ping(tag), time.GetUtcNow().AddSeconds(Seconds(seconds)), ct: ct);
                return $"scheduled {at.JobId}";
            case ["pause-recurring", var name]:
                return await recurring.PauseAsync(name, ct) ? "paused true" : "paused false";
            case ["health"]:
                var report = await health.CheckHealthAsync(ct);
                return $"health {report.Status} {string.Join(" ", report.Entries.Values.Select(e => e.Description))}";
            case ["telemetry"]:
                return $"telemetry {telemetry.Read()}";
            default:
                return $"error unknown command \"{string.Join(' ', words)}\"";
        }
    }

    private static int Seconds(string text) => int.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
}
