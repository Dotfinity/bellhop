using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>The scenarios' report job: a [Required] email, a title with a length and copies with a range.</summary>
[JobName(Name)]
public sealed record SendReport(
    [Display(Name = "Email")][Required][EmailAddress] string Email,
    [Required][StringLength(80, MinimumLength = 3)] string Title,
    [Range(1, 10)] int Copies) : IJob
{
    public const string Name = "SendReport";
}

/// <summary>What a node's <see cref="SendReportHandler"/> ran: each job with its payload and who launched it.</summary>
public sealed class LaunchRuns
{
    private readonly ConcurrentQueue<LaunchRun> _runs = new();

    public IReadOnlyList<LaunchRun> Runs => [.. _runs];

    public void Add(LaunchRun run) => _runs.Enqueue(run);
}

/// <summary>A run of a <see cref="SendReport"/> job; <paramref name="LaunchedBy"/> is null where the job has no launcher.</summary>
public sealed record LaunchRun(JobId Id, SendReport Job, string? LaunchedBy);

/// <summary>Records every report it runs, with the launcher's name the job's parameters carry.</summary>
public sealed class SendReportHandler(LaunchRuns runs) : IJobHandler<SendReport>
{
    public Task HandleAsync(SendReport job, JobContext ctx, CancellationToken ct)
    {
        runs.Add(new LaunchRun(ctx.JobId, job, ctx.Parameters.TryGet<string>(JobParameters.LaunchedByKey, out var by) ? by : null));
        return Task.CompletedTask;
    }
}
