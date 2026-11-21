using Bellhop.Jobs;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>What <see cref="BrowserHost.ExamplesAsync"/> stores for the operate pages.</summary>
/// <param name="Recurring">The recurring job's name.</param>
/// <param name="DeadLettered">The dead-lettered job.</param>
internal sealed record OperatedExamples(string Recurring, JobId DeadLettered);
