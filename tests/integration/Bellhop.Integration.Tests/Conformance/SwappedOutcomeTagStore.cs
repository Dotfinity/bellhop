using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store whose tag summaries count the succeeded jobs as dead-lettered and the dead-lettered as succeeded, as a query
/// that mixes up the two states does.
/// </summary>
internal sealed class SwappedOutcomeTagStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override async Task<TagSummaryList> GetTagSummariesAsync(TagSummaryPage page, CancellationToken ct)
    {
        var read = await base.GetTagSummariesAsync(page, ct);
        return new TagSummaryList
        {
            Tags = [.. read.Tags.Select(t => new TagSummary { Tag = t.Tag, Jobs = t.Jobs, Succeeded = t.DeadLettered, DeadLettered = t.Succeeded })],
            Next = read.Next,
        };
    }
}
