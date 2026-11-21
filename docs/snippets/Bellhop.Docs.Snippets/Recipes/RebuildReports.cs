using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Recipes;

#region lock-usage
[JobName("rebuild-reports")]
[Lock("reports")]
public sealed record RebuildReports : IJob;
#endregion
