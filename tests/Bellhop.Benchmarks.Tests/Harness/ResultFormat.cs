using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>Writes a result as JSON and as a Markdown fragment, and words the message of a run that did not pass.</summary>
public static class ResultFormat
{
    private const double BytesPerGibibyte = 1024.0 * 1024 * 1024;

    // Relaxed escaping keeps "≥" and "×" readable in the file; the JSON is never embedded in HTML.
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string ToJson(MeasureResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return JsonSerializer.Serialize(result, Json);
    }

    public static string ToMarkdown(MeasureResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var machine = result.Machine;
        var text = new StringBuilder();
        text.Append(Invariant($"### {result.MeasureId}: {result.Title}\n\n"));
        text.Append(Invariant(
            $"**{result.Verdict}** on {Standing(machine, result.Mode)}: ") +
            Invariant($"{result.Statistic} {Judged(result.Value, result.Bound)} {result.Unit}, bound {result.Bound.Text}{Duplicates(result.Jobs)}.") +
            (result.NoValueReason is { } reason ? Invariant($" No value: {reason}.") : string.Empty) +
            "\n\n");
        text.Append("| | |\n|---|---|\n");
        Row(text, "Requirement", result.Requirement);
        Row(text, "Mode", result.Mode);
        Row(text, "Run", Invariant($"{result.StartedAt:O} to {result.EndedAt:O}"));
        Row(text, "Distribution", result.Distribution is { } d
            ? Invariant($"{result.DistributionUnit}: n {d.Count}, p50 {Number(d.P50)}, p90 {Number(d.P90)}, p99 {Number(d.P99)}, max {Number(d.Max)}, mean {Number(d.Mean)}")
            : "none");
        Row(text, "Jobs", Invariant($"enqueued {result.Jobs.Enqueued}, executed {result.Jobs.Executed}, duplicates {result.Jobs.Duplicates}"));
        Row(text, "Warm-up / samples", Invariant($"{result.WarmUp} / {result.Samples}"));
        Row(text, "Options", Invariant(
            $"PollInterval {result.Options.PollInterval.TotalMilliseconds:0.###} ms, worker concurrency {result.Options.WorkerConcurrency}") +
            Invariant($"{(result.Options.DefaultConcurrency ? " (default, 2 × processors)" : string.Empty)}, store {result.Options.Store}"));
        Row(text, "Server", Server(result.Server));
        MachineRows(text, machine);
        foreach (var (name, value) in result.Details)
        {
            Row(text, name, Value(value));
        }

        return text.ToString();
    }

    public static string ToJson(AbortedMeasure aborted)
    {
        ArgumentNullException.ThrowIfNull(aborted);
        return JsonSerializer.Serialize(aborted, Json);
    }

    public static string ToMarkdown(AbortedMeasure aborted)
    {
        ArgumentNullException.ThrowIfNull(aborted);
        var text = new StringBuilder();
        text.Append(Invariant($"### {aborted.MeasureId}: {aborted.Title}\n\n"));
        text.Append(Invariant($"**{aborted.Verdict}** on {Standing(aborted.Machine, aborted.Mode)}: the measure stopped before it had a value, so it is no result. "))
            .Append(aborted.Error.ReplaceLineEndings(" "))
            .Append("\n\n");
        text.Append("| | |\n|---|---|\n");
        Row(text, "Requirement", aborted.Requirement);
        Row(text, "Mode", aborted.Mode);
        Row(text, "Run", Invariant($"{aborted.StartedAt:O} to {aborted.EndedAt:O}"));
        Row(text, "Server", aborted.Server is { } server ? Server(server) : "not reached");
        MachineRows(text, aborted.Machine);
        return text.ToString();
    }

    /// <summary>Why a run that did not pass is no pass, with the value, the bound and the jobs executed of those enqueued.</summary>
    public static string FailureMessage(MeasureResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var jobs = result.Jobs;
        var measured = Invariant(
            $"{result.Statistic} {Judged(result.Value, result.Bound)} {result.Unit}, bound {result.Bound.Text}; ") +
            Invariant($"{jobs.Executed} of {jobs.Enqueued} enqueued jobs executed, {jobs.Duplicates} duplicates");
        var message = result.Verdict switch
        {
            Verdict.Incomplete => Invariant($"{result.MeasureId} is incomplete, so it is no result: {WhyIncomplete(result)} ({measured})."),
            Verdict.Fail => Invariant($"{result.MeasureId} failed: {measured}."),
            _ => Invariant($"{result.MeasureId} passed: {measured}."),
        };
        return IsShortMode(result.Mode) ? message + " Short mode, not a result." : message;
    }

    /// <summary>
    /// Where the run stands: only a full run on the reference machine is a result, so every other run says it is not
    /// one, a short run on the reference machine too.
    /// </summary>
    private static string Standing(MachineInfo machine, string mode)
    {
        var where = machine.ReferenceMachine ? "the reference machine" : "an indicative machine";
        if (IsShortMode(mode))
        {
            return where + ", short mode, not a result";
        }

        return machine.ReferenceMachine ? where : where + ", not a result";
    }

    /// <summary>
    /// Names repeat executions in the headline: they leave the verdict as it is, as no job was lost, but they are a
    /// finding about Bellhop that a reader must not have to find in the table.
    /// </summary>
    private static string Duplicates(JobTally jobs) =>
        jobs.Duplicates == 0 ? string.Empty : Invariant($"; {jobs.Duplicates} duplicate executions");

    private static string WhyIncomplete(MeasureResult result)
    {
        var reasons = new List<string>(2);
        if (!result.Jobs.AllExecuted)
        {
            reasons.Add("not every enqueued job ran");
        }

        if (result.NoValueReason is { } reason)
        {
            reasons.Add(reason);
        }
        else if (result.Value is null)
        {
            reasons.Add("nothing was measured");
        }

        return string.Join("; ", reasons);
    }

    private static bool IsShortMode(string mode) => string.Equals(mode, BenchmarkRun.ShortModeName, StringComparison.Ordinal);

    private static string Server(ServerInfo server) =>
        Invariant($"{server.Kind} {server.Version}, image {server.Image ?? "not given"}, location {server.Location ?? "not given"}");

    private static void MachineRows(StringBuilder text, MachineInfo machine)
    {
        Row(text, "Machine", Invariant(
            $"{(machine.ReferenceMachine ? "reference" : "indicative")}: {machine.Os}, {machine.Architecture}, {machine.ProcessorCount} processors, ") +
            Invariant($"{machine.CpuModel}, {machine.MemoryLimitBytes / BytesPerGibibyte:0.0} GiB memory limit ({machine.MemoryLimitSource}), ") +
            Invariant($"{machine.AvailableMemoryBytes / BytesPerGibibyte:0.0} GiB available to the GC, {machine.Runtime}, ") +
            Invariant($"{(machine.InContainer ? "in a container" : "not in a container")}"));
        Row(text, "Environment", machine.Environment.Count == 0
            ? "none described"
            : string.Join("; ", machine.Environment.Select(e => $"{e.Key}={e.Value}")));
    }

    private static void Row(StringBuilder text, string name, string value) =>
        text.Append("| ").Append(Cell(name)).Append(" | ").Append(Cell(value)).Append(" |\n");

    private static string Cell(string text) =>
        text.Replace("|", "\\|", StringComparison.Ordinal).ReplaceLineEndings(" ");

    private static string Number(double? value) => value is { } v ? v.ToString("0.###", CultureInfo.InvariantCulture) : "n/a";

    /// <summary>
    /// The judged value, rounded like the other numbers unless rounding makes it read as the bound's limit, where the
    /// text would contradict the verdict (1.9996, a pass against "&lt; 2", would read 2): then it is written in full.
    /// </summary>
    public static string Judged(double? value, Bound bound)
    {
        ArgumentNullException.ThrowIfNull(bound);
        var rounded = Number(value);
        return value is { } v && v != bound.Limit && rounded == Number(bound.Limit)
            ? v.ToString("R", CultureInfo.InvariantCulture)
            : rounded;
    }

    private static string Value(object value) => value switch
    {
        double d => Number(d),
        TimeSpan t => Invariant($"{t.TotalMilliseconds:0.###} ms"),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
