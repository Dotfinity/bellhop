using Bellhop.Jobs;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>A job a browser test opens the detail page of, with its parent and its children, as <see cref="BrowserHost.FamilyAsync"/> stored them.</summary>
internal sealed record JobFamily(JobId Parent, JobId Job, IReadOnlyList<JobId> Children);
