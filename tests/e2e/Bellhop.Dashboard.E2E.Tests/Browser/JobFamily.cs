using Bellhop.Jobs;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// A job a browser test opens the detail page of, with its parent, its children, and the batch it is a member of with
/// <see cref="Sibling"/>, as <see cref="BrowserHost.FamilyAsync"/> stored them.
/// </summary>
internal sealed record JobFamily(JobId Parent, JobId Job, IReadOnlyList<JobId> Children, string BatchId, JobId Sibling);
