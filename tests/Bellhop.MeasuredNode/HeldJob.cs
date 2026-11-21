using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.MeasuredNode;

/// <summary>A job whose handler holds it until the node stops; its 30-day timeout never ends a measurement.</summary>
[JobName("measured-held")]
[Timeout(2_592_000)]
public sealed record HeldJob : IJob;
