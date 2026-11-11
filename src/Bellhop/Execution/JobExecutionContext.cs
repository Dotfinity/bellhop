using Bellhop.Jobs;

namespace Bellhop.Execution;

/// <summary>One execution of a job, as execution middleware sees it.</summary>
public sealed class JobExecutionContext
{
    internal JobExecutionContext(JobContext context, Type jobType, object job, IServiceProvider services, CancellationToken cancellationToken)
    {
        Context = context;
        JobType = jobType;
        Job = job;
        Services = services;
        CancellationToken = cancellationToken;
    }

    /// <summary>Gets the context the handler receives.</summary>
    public JobContext Context { get; }

    /// <summary>Gets the job's per-job parameters, the same instance the handler reads through its context.</summary>
    public JobParameters Parameters => Context.Parameters;

    /// <summary>Gets the registered job type, the one middleware is filtered by.</summary>
    public Type JobType { get; }

    /// <summary>Gets the job, read from its stored payload.</summary>
    public object Job { get; }

    /// <summary>Gets the services of the execution's dependency-injection scope, which the handler is resolved from.</summary>
    public IServiceProvider Services { get; }

    /// <summary>Gets the token the handler receives.</summary>
    public CancellationToken CancellationToken { get; }
}
