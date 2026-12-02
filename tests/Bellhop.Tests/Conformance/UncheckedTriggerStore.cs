using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store whose trigger has no compare-and-set: it reads the recurring job as it is now and writes the trigger over it,
/// whatever version the caller read, so a trigger from a stale read lands too.
/// </summary>
internal sealed class UncheckedTriggerStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override async Task<RecurringJobWriteResult?> WriteRecurringJobAsync(RecurringJobWrite write, string node, CancellationToken ct)
    {
        if (write.IsTrigger &&
            (await Inner.GetRecurringJobsAsync(ct)).SingleOrDefault(j => j.Name == write.Read.Name) is { State: RecurringJobState.Active, NextRunAt: not null } current)
        {
            write = RecurringJobWrite.Trigger(current, write.Replacement!.NextRunAt, write.LandsBefore, write.Occurrences, write.Missed);
        }

        return await base.WriteRecurringJobAsync(write, node, ct);
    }
}
