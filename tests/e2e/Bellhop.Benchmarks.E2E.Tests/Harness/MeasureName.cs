namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>What a measure is, known before it runs, so even a run that throws leaves a record under its name.</summary>
/// <param name="MeasureId">Names the measure and its variant, its requirement first; also the result files' name.</param>
/// <param name="Requirement">The requirement the measure checks.</param>
/// <param name="Title">The measure's title, as the result's heading shows it.</param>
public sealed record MeasureName(string MeasureId, string Requirement, string Title);
