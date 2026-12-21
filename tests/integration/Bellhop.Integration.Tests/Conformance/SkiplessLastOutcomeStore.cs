using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>A store whose last outcomes come from the ends of jobs alone, so an occurrence that was skipped reports none.</summary>
internal sealed class SkiplessLastOutcomeStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override async Task<IReadOnlyDictionary<string, RecurringJobOutcome>> GetLastOutcomesAsync(
        IReadOnlyCollection<string> recurringJobNames, CancellationToken ct) =>
        (await base.GetLastOutcomesAsync(recurringJobNames, ct))
            .Where(o => o.Value.Kind != RecurringJobOutcomeKind.Skipped)
            .ToDictionary(o => o.Key, o => o.Value, StringComparer.Ordinal);
}
