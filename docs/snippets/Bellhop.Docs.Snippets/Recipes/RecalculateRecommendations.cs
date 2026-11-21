using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Recipes;

/// <summary>The job the carbon-aware snippet declares a recurring job of.</summary>
[JobName("recalculate-recommendations")]
public sealed record RecalculateRecommendations : IJob;
