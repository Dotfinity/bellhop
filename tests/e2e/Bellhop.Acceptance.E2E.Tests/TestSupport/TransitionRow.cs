using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>A row of the bellhop.job_transitions table: one change of a job's state.</summary>
internal sealed record TransitionRow(JobState? From, JobState To, JobTransitionReason Reason, string Node, DateTimeOffset At);
