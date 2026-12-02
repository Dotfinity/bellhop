using System.Data;
using System.Data.Common;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>A database transaction of no provider, which a check only passes to a store that has to refuse it.</summary>
internal sealed class ForeignTransaction : DbTransaction
{
    public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

    protected override DbConnection? DbConnection => null;

    public override void Commit() => throw new InvalidOperationException("The transaction is only passed, never used.");

    public override void Rollback() => throw new InvalidOperationException("The transaction is only passed, never used.");
}
