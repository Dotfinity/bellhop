using System.Diagnostics.CodeAnalysis;

namespace Bellhop.Execution;

/// <summary>Runs the rest of an execution's pipeline.</summary>
/// <param name="ctx">The execution.</param>
/// <returns>A task that completes when the rest of the pipeline is done.</returns>
[SuppressMessage("Naming", "CA1711", Justification = "The specification names it, after ASP.NET Core's RequestDelegate.")]
public delegate Task JobExecutionDelegate(JobExecutionContext ctx);
