using System.Globalization;
using System.Text.Json;
using Bellhop.Jobs;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// The scenario app's commands (Apps/Scenarios/ScenarioCommands.cs) read into records, and the runs its handlers log.
/// Its history and cancel commands answer as the upgrade app's, so <see cref="UpgradeNode"/> reads those, and its
/// single-job creations.
/// </summary>
internal static class ScenarioNode
{
    /// <summary>The run log line's event id; every handler logs one as its run starts.</summary>
    public const int RanEvent = 1;

    /// <summary>The event id of the line the Tagged job's handler logs with the id of the child job it enqueued.</summary>
    public const int ChildEnqueuedEvent = 2;

    private const string _category = "AcceptanceScenarios.";

    private static readonly JobState[] _finished = [JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled];

    /// <summary>The ids a command that creates several jobs answers, in the order it created them.</summary>
    public static async Task<IReadOnlyList<string>> CreateJobsAsync(this NodeProcess node, string command) =>
        (await node.AskForAsync(command, "created ")).Split(' ');

    /// <summary>The answer to <paramref name="command"/> after <paramref name="prefix"/>, which it must start with.</summary>
    public static async Task<string> AskForAsync(this NodeProcess node, string command, string prefix)
    {
        var answer = await node.AskAsync(command);
        answer.Should().StartWith(prefix, "{0} answers \"{1}\"", node.Name, command);
        return answer[prefix.Length..];
    }

    /// <summary>The job as the node reads it; null when its namespace of the store has no job of that id.</summary>
    public static async Task<ScenarioJob?> GetJobAsync(this NodeProcess node, string job) => Job(await node.AskForAsync($"get {job}", "job "));

    /// <summary>The job once the node's <see cref="IJobClient.WaitForCompletionAsync"/> returns, after at most that long.</summary>
    public static async Task<ScenarioJob?> WaitForCompletionAsync(this NodeProcess node, string job, TimeSpan timeout) =>
        Job(await node.AskForAsync(string.Create(CultureInfo.InvariantCulture, $"wait {job} {(int)timeout.TotalSeconds}"), "job "));

    /// <summary>Reads the job until it has succeeded, been dead-lettered or been cancelled, and returns it then.</summary>
    public static async Task<ScenarioJob> UntilFinishedAsync(this NodeProcess node, string job, TimeSpan? timeout = null) =>
        (await Poll.UntilAsync(() => node.GetJobAsync(job), j => j is not null && _finished.Contains(j.State), $"job {job} has finished", timeout))!;

    /// <summary>The recurring job as the node reads it from its store; null when there is none of that name.</summary>
    public static async Task<ScenarioRecurring?> GetRecurringAsync(this NodeProcess node, string name)
    {
        using var document = JsonDocument.Parse(await node.AskForAsync($"recurring {name}", "recurring "));
        var root = document.RootElement;
        return root.ValueKind == JsonValueKind.Null
            ? null
            : new ScenarioRecurring(
                root.GetProperty("Name").GetString()!,
                root.GetProperty("Origin").GetString()!,
                root.GetProperty("State").GetString()!,
                root.GetProperty("Schedule").GetString()!,
                Time(root.GetProperty("NextRunAt")),
                Time(root.GetProperty("ActiveFrom")),
                Time(root.GetProperty("ActiveUntil")));
    }

    /// <summary>The recurring job's occurrences as the node reads them from its store.</summary>
    public static async Task<IReadOnlyList<OccurrenceRow>> GetOccurrencesAsync(this NodeProcess node, string name)
    {
        using var document = JsonDocument.Parse(await node.AskForAsync($"occurrences {name}", "occurrences "));
        return [.. document.RootElement.EnumerateArray().Select(o => new OccurrenceRow(
            name, o.GetProperty("ScheduledFor").GetDateTimeOffset(), o.GetProperty("JobId").GetString()))];
    }

    /// <summary>The job's captured log as the node reads it from its store; null when it has none.</summary>
    public static async Task<ScenarioCapturedLog?> GetLogAsync(this NodeProcess node, string job)
    {
        using var document = JsonDocument.Parse(await node.AskForAsync($"log {job}", "log "));
        var root = document.RootElement;
        return root.ValueKind == JsonValueKind.Null
            ? null
            : new ScenarioCapturedLog(
                root.GetProperty("Truncated").GetBoolean(),
                [.. root.GetProperty("Lines").EnumerateArray().Select(l => new ScenarioCapturedLine(
                    l.GetProperty("Level").GetString()!,
                    l.GetProperty("Category").GetString()!,
                    l.GetProperty("Message").GetString()!,
                    l.GetProperty("Attempt").GetInt32()))]);
    }

    /// <summary>How many jobs of the node's namespace carry the tag, as its IJobIndex counts them.</summary>
    public static async Task<long> CountTaggedAsync(this NodeProcess node, string tag) =>
        long.Parse(await node.AskForAsync($"count-tag {tag}", "count "), CultureInfo.InvariantCulture);

    /// <summary>The ids of the jobs of the node's namespace that carry the tag, as its IJobIndex finds them.</summary>
    public static async Task<IReadOnlyList<string>> QueryTaggedAsync(this NodeProcess node, string tag) =>
        (await node.AskForAsync($"query-tag {tag}", "ids")).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>This node's time and the store's, as the node reads them at once.</summary>
    public static async Task<(DateTimeOffset Node, DateTimeOffset Store)> ReadClocksAsync(this NodeProcess node)
    {
        var words = (await node.AskForAsync("clocks", "clocks ")).Split(' ');
        return (DateTimeOffset.Parse(words[0], CultureInfo.InvariantCulture), DateTimeOffset.Parse(words[1], CultureInfo.InvariantCulture));
    }

    /// <summary>Lets this node's runs of the Hold jobs with the tag finish, now and later.</summary>
    public static async Task ReleaseAsync(this NodeProcess node, string tag) =>
        (await node.AskAsync($"release {tag}")).Should().Be($"released {tag}");

    /// <summary>Every handler run the node logged so far: the job, its attempt and the tag its handler read from the payload.</summary>
    public static IReadOnlyList<(string Job, int Attempt, string Tag)> ScenarioRuns(this NodeProcess node) =>
        [.. node.Logs
            .Where(l => l.EventId == RanEvent && l.Category.StartsWith(_category, StringComparison.Ordinal))
            .Select(l => (l.State["JobId"], int.Parse(l.State["Attempt"], CultureInfo.InvariantCulture), l.State["Tag"]))];

    /// <summary>The job's transitions as "state (reason, node, time) → ...", for the record.</summary>
    public static string Describe(this IReadOnlyList<TransitionRow> history) =>
        string.Join(" → ", history.Select(t => $"{t.To} ({t.Reason}, {t.Node}, {t.At:HH:mm:ss.fff})"));

    private static ScenarioJob? Job(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var progress = root.GetProperty("Progress");
        return new ScenarioJob(
            root.GetProperty("Id").GetString()!,
            root.GetProperty("Name").GetString()!,
            Enum.Parse<JobState>(root.GetProperty("State").GetString()!),
            root.GetProperty("Attempt").GetInt32(),
            root.GetProperty("CreatedAt").GetDateTimeOffset(),
            Time(root.GetProperty("ScheduledAt")),
            root.GetProperty("ParentId").GetString(),
            root.GetProperty("ContinuationCondition").GetString(),
            root.GetProperty("BatchId").GetString(),
            root.GetProperty("UniqueKey").GetString(),
            [.. root.GetProperty("Tags").EnumerateArray().Select(t => t.GetString()!)],
            root.GetProperty("CorrelationId").GetString(),
            progress.ValueKind == JsonValueKind.Null ? null : progress.GetProperty("Fraction").GetDouble(),
            progress.ValueKind == JsonValueKind.Null ? null : progress.GetProperty("Message").GetString());
    }

    private static DateTimeOffset? Time(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null ? null : value.GetDateTimeOffset();
}
