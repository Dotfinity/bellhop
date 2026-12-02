using System.Data;
using System.Data.Common;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// A database transaction of no provider, only ever passed: a store that writes through its own provider's transactions
/// has to refuse it, and a test double takes it as the caller's.
/// </summary>
internal sealed class ForeignTransaction : DbTransaction
{
    public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

    protected override DbConnection? DbConnection => null;

    public override void Commit() => throw new InvalidOperationException("The transaction is only passed, never used.");

    public override void Rollback() => throw new InvalidOperationException("The transaction is only passed, never used.");
}
