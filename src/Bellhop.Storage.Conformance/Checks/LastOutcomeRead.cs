using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>One recurring job's last outcome, for the checks and tests that follow a single name.</summary>
internal static class LastOutcomeRead
{
    /// <summary>The last outcome of the recurring job named; null when it has none.</summary>
    public static async Task<RecurringJobOutcome?> LastOutcomeAsync(this IJobStore store, string recurringJobName, CancellationToken ct) =>
        (await store.GetLastOutcomesAsync([recurringJobName], ct)).GetValueOrDefault(recurringJobName);
}
