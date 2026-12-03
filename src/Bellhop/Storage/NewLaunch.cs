using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>
/// A dashboard launch for <see cref="IJobStore.RecordLaunchAsync"/> to record: what an operator launched, who, and when.
/// </summary>
public sealed class NewLaunch
{
    /// <summary>The longest <see cref="LaunchedBy"/> every store keeps, in UTF-16 characters.</summary>
    public const int MaxLaunchedByLength = 1000;

    /// <summary>The most launches a namespace keeps that <see cref="IJobStore.RecordLaunchAsync"/> may be asked to keep.</summary>
    public const int MaxKeep = 10_000;

    /// <summary>Gets what the launch created.</summary>
    public required LaunchKind Kind { get; init; }

    /// <summary>
    /// Gets the name of the job type launched, a job name as <see cref="NewJob.Name"/> allows: 1 to
    /// <see cref="NewJob.MaxNameLength"/> characters, with no control character and no white space at either end.
    /// </summary>
    public required string JobName { get; init; }

    /// <summary>
    /// Gets the id of the job a <see cref="LaunchKind.RunNow"/> or <see cref="LaunchKind.Schedule"/> launch created, as the
    /// store gave it; required for those kinds and null for <see cref="LaunchKind.Recurring"/>.
    /// </summary>
    public JobId? JobId { get; init; }

    /// <summary>
    /// Gets the name of the recurring job a <see cref="LaunchKind.Recurring"/> launch added, under the rules of recurring job
    /// names (those of a job name); required for that kind and null for the others.
    /// </summary>
    public string? RecurringJobName { get; init; }

    /// <summary>
    /// Gets the principal name of the operator who launched it: not empty, at most <see cref="MaxLaunchedByLength"/>
    /// characters, with no NUL character or unpaired surrogate. Stores keep it exactly.
    /// </summary>
    public required string LaunchedBy { get; init; }

    /// <summary>Gets when it was launched, by the launching node's clock.</summary>
    public required DateTimeOffset LaunchedAt { get; init; }

    /// <exception cref="ArgumentOutOfRangeException"><paramref name="keep"/> is less than 1 or more than <see cref="MaxKeep"/>.</exception>
    internal static void RequireKeep(int keep, string parameterName)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(keep, 1, parameterName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(keep, MaxKeep, parameterName);
    }

    /// <exception cref="ArgumentNullException"><paramref name="launch"/>, its job name or its launcher is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The kind is not one of <see cref="LaunchKind"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The job name, the recurring job name or the launcher is not valid, or the job id or the recurring job name is
    /// missing for the kind or given for a kind that has none. The message never quotes them.
    /// </exception>
    internal static void Validate(NewLaunch launch, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(launch, parameterName);
        if (!Enum.IsDefined(launch.Kind))
        {
            throw new ArgumentOutOfRangeException(parameterName, launch.Kind, "A launch's kind is run now, schedule or recurring.");
        }

        ArgumentNullException.ThrowIfNull(launch.JobName, parameterName);
        if (NewJob.FindIdentifierProblem(launch.JobName, NewJob.MaxNameLength) is { } nameProblem)
        {
            throw new ArgumentException($"The launch's job name is not valid. {nameProblem}", parameterName);
        }

        if (launch.Kind == LaunchKind.Recurring)
        {
            if (launch.JobId is not null)
            {
                throw new ArgumentException("A recurring launch names the recurring job it added, not a job.", parameterName);
            }

            if (launch.RecurringJobName is null)
            {
                throw new ArgumentException("A recurring launch names the recurring job it added.", parameterName);
            }

            if (NewJob.FindIdentifierProblem(launch.RecurringJobName, NewJob.MaxNameLength) is { } recurringProblem)
            {
                throw new ArgumentException($"The launch's recurring job name is not valid. {recurringProblem}", parameterName);
            }
        }
        else
        {
            if (launch.JobId is null)
            {
                throw new ArgumentException("A run-now or scheduled launch names the job it created.", parameterName);
            }

            if (launch.RecurringJobName is not null)
            {
                throw new ArgumentException("A run-now or scheduled launch names a job, not a recurring job.", parameterName);
            }
        }

        ArgumentNullException.ThrowIfNull(launch.LaunchedBy, parameterName);
        if (StoreText.FindProblem(launch.LaunchedBy, MaxLaunchedByLength, allowBlank: true) is { } launcherProblem)
        {
            throw new ArgumentException($"The launch's launcher is not valid. {launcherProblem}", parameterName);
        }
    }

    /// <summary>An exception for a job id of a form the store never gives its jobs; the message never quotes it.</summary>
    internal static ArgumentException ForeignJobId(string parameterName) =>
        new("The launch's job id is not one this store gives its jobs.", parameterName);
}
