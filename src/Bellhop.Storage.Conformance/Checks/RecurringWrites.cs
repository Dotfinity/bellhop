using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>Recurring writes as most store tests make them: a plain compare-and-set, with no time limit and no record.</summary>
internal static class RecurringWrites
{
    /// <summary>The node id the tests' writes name.</summary>
    public const string Node = "test-node";

    /// <summary>Adds the job; false when its name is taken.</summary>
    public static async Task<bool> AddRecurringJobAsync(this IJobStore store, RecurringJobRecord job, CancellationToken ct) =>
        await store.WriteRecurringJobAsync(RecurringJobWrite.Add(job), Node, ct) is not null;

    /// <summary>Replaces or removes the job as it was read; whether the write landed.</summary>
    public static async Task<bool> ReplaceRecurringAsync(
        this IJobStore store, RecurringJobRecord read, RecurringJobRecord? replacement, CancellationToken ct) =>
        await store.WriteRecurringJobAsync(new RecurringJobWrite(read, replacement), Node, ct) is not null;
}
