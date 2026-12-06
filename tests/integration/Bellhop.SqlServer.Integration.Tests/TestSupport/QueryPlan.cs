using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Bellhop.SqlServer.Tests.TestSupport;

/// <summary>
/// The actual plans of every statement one command ran, as <c>SET STATISTICS XML ON</c> returns them, with each
/// operator's run-time counts, and the rows of the command's first result.
/// </summary>
internal sealed class QueryPlan
{
    /// <summary>The column a plan of <c>SET STATISTICS XML ON</c> comes back in.</summary>
    public const string ShowplanColumn = "Microsoft SQL Server 2005 XML Showplan";

    private static readonly XNamespace _showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    private static readonly string[] _scans = ["Table Scan", "Clustered Index Scan", "Index Scan"];

    public QueryPlan(IEnumerable<XDocument> plans, long rows)
    {
        Rows = rows;
        var operators = new List<PlanOperator>();
        foreach (var plan in plans)
        {
            foreach (var statement in plan.Descendants().Where(IsStatement))
            {
                var text = Squeeze((string?)statement.Attribute("StatementText") ?? "");
                // A statement's operators, subqueries' included, in tree order; a condition's statements are statements of their own.
                foreach (var relOp in statement.Descendants(_showplan + "RelOp").Where(r => r.Ancestors().TakeWhile(a => a != statement).All(static a => !IsStatement(a))))
                {
                    operators.Add(Read(relOp, relOp.Ancestors(_showplan + "RelOp").TakeWhile(a => a.Ancestors().Contains(statement)).Count(), text));
                }
            }
        }

        Operators = operators;
    }

    /// <summary>The rows the command's first result held.</summary>
    public long Rows { get; }

    /// <summary>Whether a statement of the command writes a store table, whatever it wrote.</summary>
    public bool Writes => Operators.Any(static o => o.Table is not null && !o.Reads);

    /// <summary>The most rows one operator that writes a store table wrote, a table's or one of its indexes'; 0 for none.</summary>
    public long RowsWritten => Operators.Where(static o => o.Table is not null && !o.Reads).Select(static o => o.ActualRows).DefaultIfEmpty().Max();

    /// <summary>Every operator of every statement that ran, in tree order.</summary>
    public IReadOnlyList<PlanOperator> Operators { get; }

    /// <summary>The pages every operator read, as the server counted them.</summary>
    public long LogicalReads => Operators.Sum(static o => o.LogicalReads);

    /// <summary>The rows every operator that reads a store table or index read: see <see cref="RowsRead(string)"/>.</summary>
    public long AllRowsRead => Operators.Where(static o => o.Reads).Sum(static o => o.RowsRead);

    /// <summary>
    /// The operators that read a store table or one of its indexes without a seek: a scan from one end of the index,
    /// whether it reads all of it or stops early under a TOP.
    /// </summary>
    public IEnumerable<PlanOperator> TableScans => Operators.Where(static o => o.Table is not null && _scans.Contains(o.PhysicalOp));

    /// <summary>
    /// The rows the operators that read <paramref name="table"/> or one of its indexes read: by a scan or seek, those it
    /// read before its residual predicate, in every execution; by a lookup, one per row looked up.
    /// </summary>
    public long RowsRead(string table) => Operators.Where(o => o.Reads && o.Table == table).Sum(static o => o.RowsRead);

    /// <summary>The operators that read <paramref name="table"/> or one of its indexes.</summary>
    public IEnumerable<PlanOperator> ReadsOf(string table) => Operators.Where(o => o.Reads && o.Table == table);

    /// <summary>One line per operator, under its statement, indented by depth: what it does, on which index, and its counts.</summary>
    public string Describe()
    {
        var text = new StringBuilder();
        string? statement = null;
        foreach (var o in Operators)
        {
            if (!ReferenceEquals(o.Statement, statement))
            {
                statement = o.Statement;
                text.AppendLine(CultureInfo.InvariantCulture, $"  statement: {(statement.Length > 160 ? statement[..160] + "..." : statement)}");
            }

            text.Append(' ', 4 + (o.Depth * 2)).Append(o.PhysicalOp);
            if (o.Table is not null)
            {
                text.Append(CultureInfo.InvariantCulture, $" {o.Index ?? "(heap)"} on {o.Table}");
            }

            if (o.Seek is not null)
            {
                text.Append(" seek ").Append(o.Seek);
            }

            if (o.Predicate is not null)
            {
                text.Append(" where ").Append(o.Predicate.Length > 120 ? o.Predicate[..120] + "..." : o.Predicate);
            }

            text.AppendLine(CultureInfo.InvariantCulture, $" rows={o.ActualRows} read={o.RowsRead} execs={o.Executions} reads={o.LogicalReads}");
        }

        text.AppendLine(CultureInfo.InvariantCulture, $"  {Rows} rows returned, {AllRowsRead} rows read, {LogicalReads} logical reads");
        return text.ToString();
    }

    /// <summary>The plan's scans and seeks of store tables, each as its operator and index, once each.</summary>
    public string Shape() => string.Join(
        ", ",
        Operators.Where(static o => o.Table is not null)
            .Select(static o => $"{o.PhysicalOp} {o.Index ?? o.Table}")
            .Distinct(StringComparer.Ordinal));

    private static bool IsStatement(XElement element) => element.Name == _showplan + "StmtSimple" || element.Name == _showplan + "StmtCond";

    private static PlanOperator Read(XElement relOp, int depth, string statement)
    {
        var physical = (string)relOp.Attribute("PhysicalOp")!;
        // The element that says what the operator does holds the object it reads or writes, and its seek and predicate.
        var action = relOp.Elements().FirstOrDefault(static e => e.Element(_showplan + "Object") is not null);
        var target = action?.Element(_showplan + "Object");
        var storeTable = target is not null && (string?)target.Attribute("Schema") == "[bellhop]";
        var counters = relOp.Element(_showplan + "RunTimeInformation")?.Elements(_showplan + "RunTimeCountersPerThread").ToList() ?? [];
        var modifies = physical.Contains("Insert", StringComparison.Ordinal) || physical.Contains("Update", StringComparison.Ordinal)
            || physical.Contains("Delete", StringComparison.Ordinal) || physical.Contains("Merge", StringComparison.Ordinal);
        var rows = Sum(counters, "ActualRows");
        var read = counters.Any(static c => c.Attribute("ActualRowsRead") is not null) ? Sum(counters, "ActualRowsRead") : rows;
        var seek = action?.Element(_showplan + "SeekPredicates")?.Descendants().Where(static e => e.Attribute("ScanType") is not null)
            .Select(static range => Squeeze(string.Join(", ", range.Element(_showplan + "RangeColumns")?.Elements().Select(static c => (string?)c.Attribute("Column")) ?? [])
                + " " + (string)range.Attribute("ScanType")! + " "
                + string.Join(", ", range.Element(_showplan + "RangeExpressions")?.Elements().Select(static s => (string?)s.Attribute("ScalarString")) ?? [])))
            .ToList();
        return new PlanOperator(
            depth,
            physical,
            storeTable ? Unquote((string?)target!.Attribute("Table")) : null,
            storeTable ? Unquote((string?)target!.Attribute("Index")) : null,
            storeTable && !modifies,
            seek is { Count: > 0 } ? string.Join(" AND ", seek) : null,
            action?.Element(_showplan + "Predicate")?.Element(_showplan + "ScalarOperator")?.Attribute("ScalarString")?.Value is { } predicate ? Squeeze(predicate) : null,
            rows,
            read,
            Sum(counters, "ActualExecutions"),
            Sum(counters, "ActualLogicalReads"),
            statement);
    }

    private static long Sum(List<XElement> counters, string attribute) =>
        counters.Sum(c => long.Parse((string?)c.Attribute(attribute) ?? "0", CultureInfo.InvariantCulture));

    private static string? Unquote(string? name) => name?.Trim('[', ']');

    private static string Squeeze(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
