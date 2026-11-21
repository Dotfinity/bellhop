using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>The job the time-zone snippet declares a recurring job of.</summary>
[JobName("nightly-report")]
public sealed record NightlyReport : IJob;
