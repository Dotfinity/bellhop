namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// A <see cref="ConformanceStore"/> seen as the rule-evaluation checks' <see cref="EvaluationStore"/>. The view owns the
/// store and disposes it.
/// </summary>
internal sealed class ConformanceEvaluationStore(ConformanceStore conformance) : EvaluationStore
{
    /// <summary>The store under test, for what a check needs beyond the view.</summary>
    public ConformanceStore Conformance => conformance;

    public override IJobStore Store => conformance.Store;

    public override Task<IJobStore> NamespaceAsync(string namespaceName) => conformance.ForNamespaceAsync(namespaceName, Ct);

    public override Task PassTimeAsync(TimeSpan time) => conformance.PassTimeAsync(time, Ct);

    public override Task RemoveOccurrencesAsync(string recurringName) => conformance.RemoveOccurrencesAsync(recurringName, Ct);

    public override Task SettleAsync() => conformance.SettleAsync(Ct);

    public override ValueTask DisposeAsync() => conformance.DisposeAsync();
}
