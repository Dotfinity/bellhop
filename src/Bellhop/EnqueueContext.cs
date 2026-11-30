using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop;

/// <summary>
/// One job as <see cref="IEnqueueMiddleware"/> sees it before it is stored: what it is, where it goes, and the tags and
/// parameters it will be stored with, which the middleware can add to.
/// </summary>
/// <remarks>
/// The middleware registered for the call share one context per job, one after another; it is not meant for use from
/// several threads at once.
/// </remarks>
public sealed class EnqueueContext
{
    private readonly List<string> _tags;
    private readonly IReadOnlyList<string> _tagsView;

    internal EnqueueContext(
        object job,
        Type jobType,
        string jobName,
        string queue,
        JobId? parentId,
        string correlationId,
        IReadOnlyList<string> tags,
        JobParameters parameters)
    {
        Job = job;
        JobType = jobType;
        JobName = jobName;
        Queue = queue;
        ParentId = parentId;
        CorrelationId = correlationId;
        _tags = [.. tags];
        _tagsView = _tags.AsReadOnly();
        Parameters = parameters;
    }

    /// <summary>Gets the job object the application passed.</summary>
    public object Job { get; }

    /// <summary>Gets the registered job type the job is stored as.</summary>
    public Type JobType { get; }

    /// <summary>Gets the job's stable name, as it is stored.</summary>
    public string JobName { get; }

    /// <summary>Gets the queue the job goes to, as the call's options and the job type resolved it.</summary>
    public string Queue { get; }

    /// <summary>
    /// Gets the parent the job is stored with: the running job for a job created during an execution, or the job a
    /// continuation continues; null for any other job, and for a chain step after the first, whose parent is the step
    /// before it.
    /// </summary>
    public JobId? ParentId { get; }

    /// <summary>
    /// Gets the correlation id the job is stored with: for a continuation, that of the job it continues; for a job created
    /// during an execution, the running job's; and otherwise the one the call captured. The one exception is a chain step
    /// whose step before was not created because an active job held its unique key: the store gives it that job's
    /// correlation id instead. Read-only: no middleware can change a job's correlation id.
    /// </summary>
    public string CorrelationId { get; }

    /// <summary>
    /// Gets the job's tags so far: those of the call's <see cref="EnqueueOptions.Tags"/>, then of the job type's
    /// <see cref="Attributes.TagAttribute"/>, then those added by the middleware that ran before.
    /// </summary>
    public IReadOnlyList<string> Tags => _tagsView;

    /// <summary>
    /// Gets the job's per-job parameters, which start empty: values set here are stored with the job when it is created,
    /// and its handler reads them back through <see cref="JobContext.Parameters"/>.
    /// </summary>
    public JobParameters Parameters { get; }

    /// <summary>The tags to store, in the order they were first set.</summary>
    internal IReadOnlyList<string> TagsToStore => _tags;

    /// <summary>
    /// Adds a tag to the job, as <see cref="EnqueueOptions.Tags"/> describes one. A tag the job already has is kept once.
    /// </summary>
    /// <param name="tag">The tag, <c>key</c> or <c>key:value</c>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="tag"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The tag is not valid. A job left with more than <see cref="NewJob.MaxTagCount"/> distinct tags once every
    /// middleware has run fails the call with ArgumentException too, and nothing is stored.
    /// </exception>
    public void AddTag(string tag)
    {
        ArgumentNullException.ThrowIfNull(tag);
        if (JobTags.FindProblem(tag) is { } problem)
        {
            throw new ArgumentException($"The tag is not valid. {problem} {JobTags.Shape}", nameof(tag));
        }

        if (!_tags.Contains(tag, StringComparer.Ordinal))
        {
            _tags.Add(tag);
        }
    }
}
