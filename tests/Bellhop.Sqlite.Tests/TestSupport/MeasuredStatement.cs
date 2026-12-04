using System.Globalization;
using System.Text;

namespace Bellhop.Sqlite.Tests.TestSupport;

/// <summary>One step of SQLite's <c>EXPLAIN QUERY PLAN</c>: its id, its parent's id and its detail.</summary>
internal sealed record PlanStep(int Id, int Parent, string Detail);

/// <summary>
/// A statement's plan, as SQLite gives it with the statement's values bound, and the work of one run of it: the steps of
/// SQLite's virtual machine, which count every row and index entry the statement visits and do not depend on where the
/// rows lie; the steps of full scans; the transient indexes SQLite built, each over a whole table; the pages fetched; and
/// the rows it returned and, for a write, the rows it wrote, without its triggers' and cascades'.
/// </summary>
/// <param name="Tables">The store's tables the statement names, by the name a plan reads each by: its alias or its own.</param>
internal sealed record MeasuredStatement(
    IReadOnlyList<PlanStep> Plan,
    IReadOnlyDictionary<string, string> Tables,
    long Steps,
    long FullScanSteps,
    long AutoIndexes,
    long Pages,
    int Rows,
    long Written)
{
    /// <summary>
    /// The store tables the plan scans, by table name: a <c>SCAN</c> of a table without an index, which walks its rows in
    /// rowid order, or a transient index SQLite builds, which reads the whole table first. A <c>SCAN ... USING INDEX</c> is
    /// a walk of an index, judged by what it reads.
    /// </summary>
    public IReadOnlyList<string> TableScans =>
    [
        .. Plan.Select(step => Scanned(step.Detail)).OfType<string>().Distinct(StringComparer.Ordinal),
    ];

    /// <summary>The plan as an indented tree, then the counters.</summary>
    public string Describe()
    {
        var text = new StringBuilder();
        foreach (var step in Plan)
        {
            text.Append(' ', 2 * (Depth(step) + 1)).AppendLine(step.Detail);
        }

        text.AppendLine(CultureInfo.InvariantCulture, $"  {Steps} VM steps, {FullScanSteps} full-scan steps, {AutoIndexes} transient indexes, {Pages} pages, {Rows} rows, {Written} written");
        return text.ToString();
    }

    /// <summary>The plan's reads, each its step's detail, once each, in plan order: for a report line.</summary>
    public string Shape() => string.Join(
        ", ",
        Plan.Select(step => step.Detail).Where(d => d.StartsWith("SCAN ", StringComparison.Ordinal) || d.StartsWith("SEARCH ", StringComparison.Ordinal))
            .Where(d => !d.Contains("VIRTUAL TABLE", StringComparison.Ordinal) && d != "SCAN CONSTANT ROW")
            .Distinct(StringComparer.Ordinal));

    private string? Scanned(string detail)
    {
        var parts = detail.Split(' ');
        if (parts.Length < 2 || (parts[0] != "SCAN" && parts[0] != "SEARCH") || !Tables.TryGetValue(parts[1], out var table)
            || Plan.Any(step => step.Detail == "CO-ROUTINE " + parts[1] || step.Detail == "MATERIALIZE " + parts[1]))
        {
            // Not a table of the store, or a subquery's result that shares its alias with a table inside it.
            return null;
        }

        if (detail.Contains("AUTOMATIC", StringComparison.Ordinal))
        {
            return table;
        }

        return parts[0] == "SCAN" && !detail.Contains(" INDEX ", StringComparison.Ordinal) && !detail.Contains("VIRTUAL TABLE", StringComparison.Ordinal)
            ? table
            : null;
    }

    private int Depth(PlanStep step)
    {
        var depth = 0;
        var parent = step.Parent;
        while (parent != 0 && Plan.FirstOrDefault(s => s.Id == parent) is { } up && depth < 50)
        {
            depth++;
            parent = up.Parent;
        }

        return depth;
    }
}
