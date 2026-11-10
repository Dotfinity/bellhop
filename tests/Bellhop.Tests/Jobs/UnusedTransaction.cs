using System.Data;
using System.Data.Common;

namespace Bellhop.Tests.Jobs;

/// <summary>A database transaction that is never used, only passed.</summary>
internal sealed class UnusedTransaction : DbTransaction
{
    public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

    protected override DbConnection? DbConnection => null;

    public override void Commit() => throw new InvalidOperationException("The transaction is only passed, never used.");

    public override void Rollback() => throw new InvalidOperationException("The transaction is only passed, never used.");
}
