namespace Bellhop;

/// <summary>
/// The contract every Bellhop store implements, and the only way the engine, the client and the dashboard reach
/// stored state. It includes the secondary index, <see cref="IJobIndex"/>, so a store implements this one interface.
/// </summary>
/// <remarks>
/// <para>
/// Every member is asynchronous and takes a <see cref="CancellationToken"/> last. Each member's documentation states
/// what it reads and changes, what it returns and what it does when it fails.
/// </para>
/// <para>
/// Unless a member says otherwise, a call makes its whole change or none, and calls from several threads or nodes at
/// once are safe. A store that cannot be reached throws its own exception and the caller decides whether to retry. A
/// call cancelled before it starts throws <see cref="OperationCanceledException"/> and changes nothing; one that fails
/// or is cancelled after it started may have made its change.
/// </para>
/// </remarks>
public interface IJobStore : IJobIndex
{
    /// <summary>
    /// Reads the store's clock: the time against which due times, claims and lease expiry are decided, rather than
    /// a node's clock. Changes nothing.
    /// </summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The store's current time, with a zero offset.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct);

    /// <summary>
    /// Reads the stored schema version, with the version this store expects and where its migration script is.
    /// Changes nothing, and works on a store that has no Bellhop schema yet, which reports version 0.
    /// </summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The schema versions.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<StoreSchema> GetSchemaAsync(CancellationToken ct);

    /// <summary>
    /// Applies the embedded migrations from the stored schema version up to the expected one, in order. It never
    /// migrates past the expected version, and changes nothing when the stored version is the expected one or newer.
    /// </summary>
    /// <remarks>
    /// A migration that fails throws; the migrations applied before it stay applied, and the stored version says how
    /// far the store got.
    /// </remarks>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The migrations applied, in order; empty when none was needed.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct);

    /// <summary>
    /// Reads which optional capabilities the store has. Changes nothing. Bellhop reads it before it relies on one, so
    /// the answer, not the store's type, decides; it must not change while the store is in use.
    /// </summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The store's capabilities; <see cref="StoreCapabilities.None"/> when it has none.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct);

    /// <summary>
    /// Stores a new job and gives it a new id. Reads the store's clock once and changes nothing but the new job.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Without a time or a delay the job is stored <see cref="JobState.Enqueued"/>, with no scheduledAt. With one, the
    /// requested time is <see cref="NewJob.ScheduledAt"/>, or the store's current time plus <see cref="NewJob.Delay"/>,
    /// and it is recorded as scheduledAt. The job is stored <see cref="JobState.Scheduled"/> when that time is later than
    /// the store's current time, and <see cref="JobState.Enqueued"/> at once when it is not. The decision and the write
    /// are one atomic step against the store's clock, never the caller's.
    /// </para>
    /// <para>
    /// Calls from several threads or nodes at once each store their own job under an id no other job has. A call whose
    /// outcome is unknown, such as one that timed out, may have stored the job; repeating it can store a second one.
    /// </para>
    /// </remarks>
    /// <param name="job">The job to store.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The new job's id, once the job is stored.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The store's current time plus the delay is not a representable time.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobId> CreateJobAsync(NewJob job, CancellationToken ct);

    /// <summary>Reads one job. Changes nothing.</summary>
    /// <param name="jobId">The job's id.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The job, or null when the store has no job with that id.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<JobInfo?> GetJobAsync(JobId jobId, CancellationToken ct);

    /// <summary>
    /// Moves due jobs to <see cref="JobState.Enqueued"/>: <see cref="JobState.Scheduled"/> jobs whose scheduledAt, and
    /// <see cref="JobState.Failed"/> jobs whose retryAt, is not later than the store's current time. Reads the store's
    /// clock once; changes only the state and retryAt of the jobs it moves.
    /// </summary>
    /// <remarks>
    /// The earliest due jobs move first. Each job moves in one atomic step that first checks it is still in the state
    /// it was found in, so callers on any number of nodes at once move each due job exactly once and never copy it; no
    /// caller has to be chosen to promote. A call that fails or is cancelled after it started may have moved some jobs.
    /// </remarks>
    /// <param name="maxCount">The most jobs to move, at least 1.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The ids of the jobs this call moved; fewer than <paramref name="maxCount"/>, possibly none, when no more were due.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is less than 1.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<JobId>> PromoteDueJobsAsync(int maxCount, CancellationToken ct);
}
