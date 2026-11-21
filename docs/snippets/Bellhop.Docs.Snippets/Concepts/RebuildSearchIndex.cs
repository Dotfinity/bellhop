using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Concepts;

#region timeout-attribute
[JobName("rebuild-search-index")]
[Timeout(3600)]
public sealed record RebuildSearchIndex : IJob;
#endregion
