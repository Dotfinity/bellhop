using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>The upgrade app's commands (Apps/Upgrade/UpgradeCommands.cs), and the runs its handlers log.</summary>
internal static class UpgradeNode
{
    /// <summary>The run log line's event id; every handler logs one as its run starts.</summary>
    public const int RanEvent = 1;

    private const string _category = "AcceptanceUpgrade.";

    /// <summary>The id of the job an <c>enqueue</c>, <c>schedule-in</c> or <c>continue</c> command created.</summary>
    public static async Task<string> CreateJobAsync(this NodeProcess node, string command)
    {
        var answer = await node.AskAsync(command);
        var words = answer.Split(' ');
        words.Should().HaveCount(2, "{0} answers \"{1}\" with the job's id, not \"{2}\"", node.Name, command, answer);
        words[0].Should().Be("created", "{0} creates the job of \"{1}\"", node.Name, command);
        return words[1];
    }

    /// <summary>The state a <c>cancel</c> command left the job in, by its name, or none.</summary>
    public static async Task<string> CancelJobAsync(this NodeProcess node, string job)
    {
        var answer = await node.AskAsync($"cancel {job}");
        answer.Should().StartWith("cancelled ", "{0} cancels job {1}", node.Name, job);
        return answer["cancelled ".Length..];
    }

    /// <summary>The job as the node reads it; null when the store has no job of that id.</summary>
    public static async Task<JobRead?> ReadJobAsync(this NodeProcess node, string job)
    {
        using var document = JsonDocument.Parse(await AnswerAsync(node, $"get {job}", "job "));
        var root = document.RootElement;
        return root.ValueKind == JsonValueKind.Null
            ? null
            : new JobRead(
                root.GetProperty("Id").GetString()!,
                root.GetProperty("Name").GetString()!,
                root.GetProperty("Queue").GetString()!,
                Enum.Parse<JobState>(root.GetProperty("State").GetString()!),
                root.GetProperty("Attempt").GetInt32(),
                root.GetProperty("Payload").GetString()!,
                Time(root.GetProperty("ScheduledAt")),
                Time(root.GetProperty("RetryAt")),
                Time(root.GetProperty("LeaseExpiresAt")),
                root.GetProperty("ParentId").GetString());
    }

    /// <summary>The job's history as the node reads it from its store; null when the store has no job of that id.</summary>
    public static async Task<IReadOnlyList<TransitionRow>?> ReadHistoryAsync(this NodeProcess node, string job)
    {
        using var document = JsonDocument.Parse(await AnswerAsync(node, $"history {job}", "history "));
        var root = document.RootElement;
        return root.ValueKind == JsonValueKind.Null
            ? null
            : [.. root.EnumerateArray().Select(t => new TransitionRow(
                t.GetProperty("From").GetString() is { } from ? Enum.Parse<JobState>(from) : null,
                Enum.Parse<JobState>(t.GetProperty("To").GetString()!),
                Enum.Parse<JobTransitionReason>(t.GetProperty("Reason").GetString()!),
                t.GetProperty("Node").GetString()!,
                t.GetProperty("At").GetDateTimeOffset()))];
    }

    /// <summary>Every handler run the node logged so far: the job, its attempt and the tag its handler read from the payload.</summary>
    public static IReadOnlyList<(string Job, int Attempt, string Tag)> Runs(this NodeProcess node) =>
        [.. node.Logs
            .Where(l => l.EventId == RanEvent && l.Category.StartsWith(_category, StringComparison.Ordinal))
            .Select(l => (l.State["JobId"], int.Parse(l.State["Attempt"], System.Globalization.CultureInfo.InvariantCulture), l.State["Tag"]))];

    private static async Task<string> AnswerAsync(NodeProcess node, string command, string prefix)
    {
        var answer = await node.AskAsync(command);
        answer.Should().StartWith(prefix, "{0} answers \"{1}\"", node.Name, command);
        return answer[prefix.Length..];
    }

    private static DateTimeOffset? Time(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null ? null : value.GetDateTimeOffset();
}
