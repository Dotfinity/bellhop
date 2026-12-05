namespace Bellhop.SqlServer.Tests.TestSupport;

/// <summary>One operator of an actual plan, with its counts summed over its threads.</summary>
/// <param name="Depth">How far below its statement's top operator it lies.</param>
/// <param name="PhysicalOp">Its physical operator, such as <c>Index Seek</c> or <c>Clustered Index Scan</c>.</param>
/// <param name="Table">The store table it reads or writes, or null for none, such as a table variable.</param>
/// <param name="Index">The index of <paramref name="Table"/> it reads or writes; null for a heap.</param>
/// <param name="Reads">Whether it reads <paramref name="Table"/>, by a scan, seek or lookup, rather than writing it.</param>
/// <param name="Seek">The ranges its seek reads, or null for an operator that does not seek.</param>
/// <param name="Predicate">The residual predicate it judges each row it reads by, or null.</param>
/// <param name="ActualRows">The rows it returned.</param>
/// <param name="RowsRead">The rows it read before its residual predicate, or returned where the server counts none.</param>
/// <param name="Executions">How many times it ran.</param>
/// <param name="LogicalReads">The pages it read.</param>
/// <param name="Statement">The text of its statement.</param>
internal sealed record PlanOperator(
    int Depth,
    string PhysicalOp,
    string? Table,
    string? Index,
    bool Reads,
    string? Seek,
    string? Predicate,
    long ActualRows,
    long RowsRead,
    long Executions,
    long LogicalReads,
    string Statement);
