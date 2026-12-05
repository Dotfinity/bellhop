using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>A statement's plan as <c>EXPLAIN (FORMAT JSON)</c> gives it, with its nodes in tree order.</summary>
internal sealed class QueryPlan
{
    private QueryPlan(JsonElement root, double? executionMilliseconds)
    {
        Root = root;
        ExecutionMilliseconds = executionMilliseconds;
        var nodes = new List<JsonElement>();
        Collect(root, nodes);
        Nodes = nodes;
    }

    /// <summary>The top node; with ANALYZE and BUFFERS its counts include every node below it.</summary>
    public JsonElement Root { get; }

    public IReadOnlyList<JsonElement> Nodes { get; }

    /// <summary>How long the statement ran at the server (ANALYZE only).</summary>
    public double? ExecutionMilliseconds { get; }

    /// <summary>The rows the top node returned (ANALYZE only).</summary>
    public double ActualRows => Root.GetProperty("Actual Rows").GetDouble();

    /// <summary>
    /// The rows the statement wrote: those each insert, update and delete it runs was given, in every loop, its
    /// data-modifying CTEs' included; the foreign keys' cascades, which the plan does not show, excluded (ANALYZE only).
    /// </summary>
    public double RowsWritten => Nodes
        .Where(static n => Text(n, "Node Type") == "ModifyTable" && n.TryGetProperty("Plans", out _))
        .Select(static n => n.GetProperty("Plans").EnumerateArray().FirstOrDefault(static c => Text(c, "Parent Relationship") is not ("InitPlan" or "SubPlan")))
        .Where(static input => input.ValueKind == JsonValueKind.Object)
        .Sum(static input => Number(input, "Actual Rows") * Number(input, "Actual Loops"));

    /// <summary>The shared buffers the statement's execution hit or read (ANALYZE and BUFFERS only).</summary>
    public long Buffers => Root.GetProperty("Shared Hit Blocks").GetInt64() + Root.GetProperty("Shared Read Blocks").GetInt64();

    /// <summary>
    /// The shared buffers the statement hit or read: the top node's, and those of each data-modifying CTE no node scans,
    /// whose execution the top node does not include (ANALYZE and BUFFERS only).
    /// </summary>
    public long AllBuffers
    {
        get
        {
            var scanned = Nodes.Where(static n => Text(n, "Node Type") == "CTE Scan").Select(static n => Text(n, "CTE Name")).ToHashSet(StringComparer.Ordinal);
            return BuffersOf(Root) + Nodes
                .Where(n => Text(n, "Subplan Name") is { } name && name.StartsWith("CTE ", StringComparison.Ordinal) && !scanned.Contains(name[4..]))
                .Sum(BuffersOf);
        }
    }

    /// <summary>The rows every scan of the statement read, of any table: see <see cref="RowsRead(string)"/>.</summary>
    public double AllRowsRead => Nodes
        .Where(static n => Text(n, "Relation Name") is not null && Text(n, "Node Type") is not ("ModifyTable" or "LockRows"))
        .Sum(RowsOf);

    /// <summary>
    /// The rows the statement's scans of <paramref name="relation"/> read: those each returned and each filtered out, in
    /// every loop (ANALYZE only).
    /// </summary>
    public double RowsRead(string relation) => ScansOf(relation).Where(static n => Text(n, "Node Type") != "ModifyTable").Sum(RowsOf);

    /// <summary>
    /// Runs <c>EXPLAIN (<paramref name="options"/>, FORMAT JSON)</c> of <paramref name="sql"/> on the connection, in the
    /// default namespace unless <paramref name="parameters"/> gives <c>namespace</c>, as the store gives every statement.
    /// </summary>
    public static async Task<QueryPlan> ExplainAsync(
        NpgsqlConnection connection, string sql, string options, Action<NpgsqlParameterCollection>? parameters = null, NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand($"EXPLAIN ({options}, FORMAT JSON) {sql}", connection, transaction);
        parameters?.Invoke(command.Parameters);
        if (!command.Parameters.Contains("namespace"))
        {
            command.Parameters.AddWithValue("namespace", NpgsqlTypes.NpgsqlDbType.Text, Bellhop.Storage.StoreNamespace.Default);
        }

        var json = (string)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
        using var document = JsonDocument.Parse(json);
        var explained = document.RootElement[0];
        return new QueryPlan(
            explained.GetProperty("Plan").Clone(),
            explained.TryGetProperty("Execution Time", out var time) ? time.GetDouble() : null);
    }

    public static string? Text(JsonElement node, string property) =>
        node.TryGetProperty(property, out var value) ? value.ToString() : null;

    /// <summary>The nodes that scan <paramref name="relation"/>.</summary>
    public IEnumerable<JsonElement> ScansOf(string relation) => Nodes.Where(n => Text(n, "Relation Name") == relation);

    /// <summary>One line per node, indented by depth: its type, index, condition, rows and buffers where given.</summary>
    public string Describe()
    {
        var text = new StringBuilder();
        Describe(Root, 0, text);
        return text.ToString();
    }

    private static long BuffersOf(JsonElement node) =>
        node.TryGetProperty("Shared Hit Blocks", out var hit) ? hit.GetInt64() + node.GetProperty("Shared Read Blocks").GetInt64() : 0;

    private static double RowsOf(JsonElement node) =>
        (Number(node, "Actual Rows") + Number(node, "Rows Removed by Filter") + Number(node, "Rows Removed by Index Recheck"))
        * Number(node, "Actual Loops");

    private static double Number(JsonElement node, string property) =>
        node.TryGetProperty(property, out var value) ? value.GetDouble() : 0;

    private static void Collect(JsonElement node, List<JsonElement> nodes)
    {
        nodes.Add(node);
        if (node.TryGetProperty("Plans", out var children))
        {
            foreach (var child in children.EnumerateArray())
            {
                Collect(child, nodes);
            }
        }
    }

    private static void Describe(JsonElement node, int depth, StringBuilder text)
    {
        text.Append(' ', 2 + (depth * 2)).Append(Text(node, "Node Type"));
        Append(text, " using ", Text(node, "Index Name"));
        Append(text, " on ", Text(node, "Relation Name"));
        Append(text, " [", Text(node, "Subplan Name"), "]");
        Append(text, " cond ", Text(node, "Index Cond"));
        Append(text, " filter ", Text(node, "Filter"));
        Append(text, " rows=", Text(node, "Actual Rows"));
        Append(text, " loops=", Text(node, "Actual Loops"));
        if (node.TryGetProperty("Shared Hit Blocks", out var hit))
        {
            text.Append(CultureInfo.InvariantCulture, $" hit={hit} read={Text(node, "Shared Read Blocks")}");
        }

        text.AppendLine();
        if (node.TryGetProperty("Plans", out var children))
        {
            foreach (var child in children.EnumerateArray())
            {
                Describe(child, depth + 1, text);
            }
        }
    }

    private static void Append(StringBuilder text, string label, string? value, string end = "")
    {
        if (value is not null)
        {
            text.Append(label).Append(value).Append(end);
        }
    }
}
