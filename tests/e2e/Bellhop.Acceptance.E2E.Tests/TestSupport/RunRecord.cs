using System.Diagnostics;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// The record of one scenario test on one store, <c>record.md</c> in its records folder: a header with the store, its server's
/// version, the Bellhop version and the OS, then one table row per step, appended as the step ends, with the item whose
/// behaviour it expected, what was observed and PASS or FINDING. A step that throws is recorded as a FINDING and the next
/// steps still run; <see cref="ShouldHavePassedEveryStep"/> then fails the test with every finding, and
/// <see cref="ShouldHaveRunAStep"/> skips a test of which no step applied to the store.
/// </summary>
internal sealed class RunRecord
{
    private readonly string _path;
    private readonly List<string> _findings = [];
    private readonly List<string> _notRun = [];
    private int _passed;

    private RunRecord(string path) => _path = path;

    public static RunRecord Start(string records, string title, IEnumerable<string> header)
    {
        var record = new RunRecord(Path.Combine(records, "record.md"));
        File.WriteAllLines(
            record._path,
            [$"# {title}", "", .. header.Select(h => "- " + h), "", "| Step | Expected | Observed | Result |", "|---|---|---|---|"]);
        return record;
    }

    /// <summary>
    /// Runs one step and records it. <paramref name="run"/> adds what it observes, as it goes, to the list it is given,
    /// so a step that fails half-way keeps what it saw before.
    /// </summary>
    public async Task StepAsync(string step, string expected, Func<List<string>, Task> run)
    {
        var observed = new List<string>();
        var clock = Stopwatch.StartNew();
        string result;
        try
        {
            await run(observed);
            result = "PASS";
            _passed++;
        }
        catch (Exception exception) when (!AcceptanceRun.Ct.IsCancellationRequested)
        {
            var finding = $"{exception.GetType().Name}: {Lines.OneLine(exception.Message)}";
            _findings.Add($"{step}: {finding}");
            result = "FINDING: " + finding;
        }

        observed.Add($"{clock.Elapsed.TotalSeconds:0.0} s");
        Append(step, expected, string.Join("; ", observed), result);
    }

    /// <summary>Records a step that does not apply to this store, and why.</summary>
    public void NotRun(string step, string expected, string why)
    {
        _notRun.Add($"{step}: {why}");
        Append(step, expected, why, "not run");
    }

    /// <summary>Ends the record with how long the run took and its tally.</summary>
    public void End(TimeSpan took) =>
        File.AppendAllLines(_path, ["", $"- Took {took:mm\\:ss}: {_passed} steps passed, {_findings.Count} findings."]);

    public void ShouldHavePassedEveryStep() =>
        _findings.Should().BeEmpty("every step of the run passes; the findings are in {0}", _path);

    /// <summary>
    /// Skips the test when no step passed or found anything, as every one was not run on this store: it would otherwise
    /// report Passed under every item its traits name, having proved none of them.
    /// </summary>
    public void ShouldHaveRunAStep()
    {
        if (_passed > 0 || _findings.Count > 0)
        {
            return;
        }

        File.AppendAllLines(_path, ["", "- Skipped: no step applies to this store."]);
        Assert.Skip($"No step applies to this store ({_path}): {string.Join(" ", _notRun.Select(n => n.TrimEnd('.') + "."))}");
    }

    private void Append(string step, string expected, string observed, string result) =>
        File.AppendAllLines(_path, [$"| {Cell(step)} | {Cell(expected)} | {Cell(observed)} | {Cell(result)} |"]);

    private static string Cell(string text) => Lines.OneLine(text).Replace("|", "\\|", StringComparison.Ordinal);
}
