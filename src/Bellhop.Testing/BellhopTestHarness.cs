using Bellhop.Execution;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Testing;

/// <summary>
/// A Bellhop node for tests, with no infrastructure and nothing running in the background: jobs are stored in an
/// <see cref="InMemoryJobStore"/> of its own, all of Bellhop's time comes from a <see cref="FakeTimeProvider"/> the test
/// moves, and jobs run only in the test's own calls to <see cref="RunPendingAsync"/> and <see cref="AdvanceTimeAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// Create it with <see cref="StartAsync"/>, giving the jobs and their handlers as in AddBellhop, and the test's services.
/// Enqueue through <see cref="Client"/>, or through application code resolved from <see cref="Services"/>, and assert
/// with <see cref="Enqueued{TJob}"/> and <see cref="Jobs{TJob}"/>. Two harnesses share no job, no time and no service.
/// </para>
/// <para>
/// Jobs run one at a time, in a fixed order, and a retry waits exactly its configured delay, without jitter, so the same
/// test runs the same jobs in the same order with the same outcomes every time. The harness always uses its in-memory
/// store, and the worker options do not apply: it drains every queue. Code-defined recurring jobs are stored when it
/// starts, and triggered by its drains when they fall due on its clock.
/// </para>
/// <para>
/// Not thread-safe: make one call at a time, and never call <see cref="RunPendingAsync"/> or
/// <see cref="AdvanceTimeAsync"/> from a job's handler.
/// </para>
/// </remarks>
public sealed class BellhopTestHarness : IAsyncDisposable
{
    /// <summary>
    /// The most jobs one drain runs beyond those enqueued or due when it began, so jobs that keep enqueuing jobs cannot
    /// make it run forever.
    /// </summary>
    public const int MaxRunsBeyondPending = 10_000;

    // Bounds a drain's trigger passes as the worker's trigger duty does.
    private const int _maxTriggerPassesAtOnce = 10;

    private const int _promotionBatchSize = 1000;

    // Any positive span: the harness moves its clock by the store's own next due time, not by the promotion's.
    private static readonly TimeSpan _promotionLookAhead = TimeSpan.FromSeconds(1);

    private readonly ServiceProvider _provider;
    private readonly BellhopHostedService _node;
    private readonly JobRegistry _jobs;
    private readonly JobPayloads _payloads;
    private readonly InlineRunner _runner;
    private readonly RecurringTrigger _trigger;
    private readonly RecurringOccurrences _occurrences;
    private readonly string _nodeId;
    private readonly TimeSpan _leaseDuration;
    private readonly bool _inline;
    private int _busy;
    private int _disposed;

    private BellhopTestHarness(ServiceProvider provider, InMemoryJobStore store, FakeTimeProvider time)
    {
        var options = provider.GetRequiredService<IOptions<BellhopOptions>>().Value;
        _provider = provider;

        // The store the node works in, which is the container's IJobStore: the harness's store in the node's namespace.
        Store = store.ForNamespace(options.Namespace);
        Time = time;
        _node = provider.GetServices<IHostedService>().OfType<BellhopHostedService>().Single();
        _jobs = provider.GetRequiredService<JobRegistry>();
        _payloads = provider.GetRequiredService<JobPayloads>();
        _runner = provider.GetRequiredService<InlineRunner>();
        _trigger = provider.GetRequiredService<RecurringTrigger>();
        _occurrences = provider.GetRequiredService<RecurringOccurrences>();
        _nodeId = provider.GetRequiredService<NodeIdentity>().Id;
        _leaseDuration = options.LeaseDuration;
        _inline = provider.GetRequiredService<BellhopRegistration>().RunsJobsInline;
    }

    /// <summary>The node's services: the client, Bellhop's managers and the services the test registered.</summary>
    public IServiceProvider Services => _provider;

    /// <summary>The client, which creates, reads, cancels, requeues and deletes jobs in the harness's store.</summary>
    public IJobClient Client => _provider.GetRequiredService<IJobClient>();

    /// <summary>The clock of everything Bellhop does here. Move it with <see cref="AdvanceTimeAsync"/>, or directly.</summary>
    public FakeTimeProvider Time { get; }

    /// <summary>
    /// The harness's own store, in the node's namespace (<see cref="BellhopOptions.Namespace"/>), for reading jobs and
    /// their histories.
    /// </summary>
    public InMemoryJobStore Store { get; }

    /// <summary>
    /// Builds the node and starts it, as a host would: the jobs are checked and the code-defined recurring jobs stored.
    /// </summary>
    /// <param name="configure">
    /// Registers the jobs and their handlers, as in AddBellhop, and sets Bellhop's options. The store is the harness's
    /// own, so configuring another one throws; <c>UseInlineExecution()</c> selects Inline execution.
    /// </param>
    /// <param name="services">Registers the test's services, such as fakes the handlers use; null for none.</param>
    /// <param name="time">
    /// The test's clock, which must not advance by itself (<see cref="FakeTimeProvider.AutoAdvanceAmount"/> zero); null
    /// for a new one, at the FakeTimeProvider's default start.
    /// </param>
    /// <param name="ct">Cancels the start.</param>
    /// <returns>The started harness. Dispose it to stop the node.</returns>
    /// <remarks>
    /// The test's own hosted services are created with the node's services but not started: only Bellhop's node is.
    /// </remarks>
    /// <exception cref="ArgumentException">The clock advances by itself.</exception>
    /// <exception cref="InvalidOperationException">
    /// The test's services register a TimeProvider or a job store of their own, which would split the node from the
    /// harness's clock or store; the jobs are not registered correctly; or the node failed to start.
    /// </exception>
    public static async Task<BellhopTestHarness> StartAsync(
        Action<BellhopBuilder> configure,
        Action<IServiceCollection>? services = null,
        FakeTimeProvider? time = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(configure);
        time ??= new FakeTimeProvider();
        if (time.AutoAdvanceAmount != TimeSpan.Zero)
        {
            throw new ArgumentException(
                "The FakeTimeProvider advances by itself on every read (AutoAdvanceAmount), so the harness's runs would not " +
                "be repeatable and its clock could not be walked forward. Leave AutoAdvanceAmount at zero.",
                nameof(time));
        }

        var store = new InMemoryJobStore(time);

        var collection = new ServiceCollection();
        collection.AddSingleton<TimeProvider>(time);
        collection.AddSingleton(RetryJitter.CreateNone());

        // One id for every harness, so histories read the same on every run; harnesses share no store.
        collection.AddSingleton(new NodeIdentity("bellhop-test-harness", 0, Guid.Empty));
        services?.Invoke(collection);
        RejectOwnClockOrStore(collection, time);
        collection.AddBellhop(bellhop =>
        {
            bellhop.UseStore(store);
            configure(bellhop);
            bellhop.AddWorkerDrivenByCaller();
        });

        // A test that registers logging sees Bellhop's log; one that does not gets none.
        collection.TryAddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        collection.TryAdd(ServiceDescriptor.Singleton(typeof(ILogger<>), typeof(Logger<>)));

        var provider = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        BellhopTestHarness harness;
        try
        {
            harness = new BellhopTestHarness(provider, store, time);
            await harness._node.StartAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await provider.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (harness._node.State != NodeState.Running)
        {
            await harness.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException(
                $"The Bellhop node of the test harness did not start: it is {harness._node.State}. The in-memory store " +
                "always answers, so a check of its configuration failed; the node's log says which.");
        }

        return harness;
    }

    /// <summary>
    /// Runs every job that is pending: first the time-driven work a worker does, against the harness's clock (scheduled
    /// jobs and retries whose time has come are enqueued, waiting recurring occurrences started, and recurring jobs that
    /// are due triggered), then each enqueued job with a handler here, one at a time, until none is left. Jobs that the
    /// jobs enqueue run in the same call.
    /// </summary>
    /// <remarks>
    /// A job that fails stays on its normal path, as on a worker: failed until its retry is due on the clock, or
    /// dead-lettered; under Inline execution it is dead-lettered. Its exception is not thrown here; read it from the
    /// job's history. A handler that ends with OperationCanceledException because <paramref name="ct"/> was cancelled
    /// has failed that attempt too: the harness has no shutdown to hand the job back to. Jobs whose queue is paused, or
    /// that have no handler here, stay enqueued. Nothing runs once the task has completed.
    /// </remarks>
    /// <param name="ct">Cancels the call, and is the token each handler gets.</param>
    /// <returns>A task that completes once no pending job is left.</returns>
    /// <exception cref="InvalidOperationException">
    /// The jobs went on enqueuing jobs past <see cref="MaxRunsBeyondPending"/> runs, or the harness is already running
    /// jobs, from a handler or another thread.
    /// </exception>
    public async Task RunPendingAsync(CancellationToken ct = default)
    {
        using var busy = Enter();
        await DrainAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Moves the harness's clock forward by <paramref name="by"/>, stopping at each time something falls due on the way,
    /// a scheduled job, a retry or a recurring job's next run, to run what is pending there as
    /// <see cref="RunPendingAsync"/> does; and then once more at the end. So a recurring job runs once for each of its
    /// instants passed, each on time, and a retry runs at its own time.
    /// </summary>
    /// <param name="by">How far to move the clock; zero runs what is pending now.</param>
    /// <param name="ct">Cancels the call, and is the token each handler gets.</param>
    /// <returns>A task that completes once the clock has reached its new time and no pending job is left.</returns>
    /// <remarks>
    /// The run limit applies to each stop's drain, not to the walk: a recurring job due every second runs once for every
    /// second passed, so advance by what the test needs.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="by"/> is negative.</exception>
    /// <exception cref="InvalidOperationException">As for <see cref="RunPendingAsync"/>.</exception>
    public async Task AdvanceTimeAsync(TimeSpan by, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);
        using var busy = Enter();
        var target = Time.GetUtcNow() + by;
        await DrainAsync(ct).ConfigureAwait(false);

        // Each step moves the clock on, and only something that falls due later can stop it, so the walk ends.
        while (Store.FindNextDueTime(Time.GetUtcNow()) is { } next && next <= target)
        {
            Time.SetUtcNow(next);
            await DrainAsync(ct).ConfigureAwait(false);
        }

        // A handler may have moved the clock past the target itself; time never goes back.
        if (Time.GetUtcNow() < target)
        {
            Time.SetUtcNow(target);
            await DrainAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The jobs of <typeparamref name="TJob"/> in the harness's store, read from their payloads, in the order they were
    /// created: those enqueued or scheduled, and those recurring jobs created, whatever their state now. Deleted jobs
    /// are gone. Assert on the list with any assertion library, such as
    /// <c>harness.Enqueued&lt;SendWelcomeEmail&gt;().Should().ContainSingle(j => j.UserId == id)</c>.
    /// </summary>
    /// <typeparam name="TJob">The job type, or a type it derives from or implements.</typeparam>
    /// <returns>A snapshot: later jobs are not added to it.</returns>
    public IReadOnlyList<TJob> Enqueued<TJob>()
        where TJob : notnull =>
        [.. Find<TJob>().Select(found => found.Job)];

    /// <summary>
    /// The stored jobs of <typeparamref name="TJob"/>, with their state, attempts and times, in the order they were
    /// created, as <see cref="Enqueued{TJob}"/> finds them.
    /// </summary>
    /// <typeparam name="TJob">The job type, or a type it derives from or implements.</typeparam>
    /// <returns>A snapshot of each job as it is now.</returns>
    public IReadOnlyList<JobInfo> Jobs<TJob>()
        where TJob : notnull =>
        [.. Find<TJob>().Select(found => found.Info)];

    /// <summary>Stops the node and disposes its services.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        try
        {
            await _node.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            await _provider.DisposeAsync().ConfigureAwait(false);
        }
    }

    private IEnumerable<(JobInfo Info, TJob Job)> Find<TJob>()
        where TJob : notnull
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        foreach (var info in Store.ListJobs())
        {
            // A registered type's payload may hold a derived type, so a base type's jobs are read too.
            if (_jobs.TryResolve(info.Name, out var registration) &&
                (registration.JobType.IsAssignableTo(typeof(TJob)) || typeof(TJob).IsAssignableTo(registration.JobType)) &&
                _payloads.Read(registration, info.Payload) is TJob job)
            {
                yield return (info, job);
            }
        }
    }

    private async Task DrainAsync(CancellationToken ct)
    {
        var names = _jobs.HandledNames();
        await BringDueAsync(ct).ConfigureAwait(false);
        if (names.Count == 0)
        {
            return;
        }

        var limit = Store.CountEnqueuedJobs() + MaxRunsBeyondPending;
        for (var runs = 1; ; runs++)
        {
            ct.ThrowIfCancellationRequested();
            var queues = Store.ListQueuesWithEnqueuedJobs();
            if (queues.Count == 0)
            {
                return;
            }

            var claimed = await Store.ClaimJobAsync(new JobClaim(_nodeId, queues, names, _leaseDuration), ct).ConfigureAwait(false);
            if (claimed is null)
            {
                return;
            }

            await _runner.RunAsync(Store, claimed, retry: !_inline, ct).ConfigureAwait(false);
            await BringDueAsync(ct).ConfigureAwait(false);
            // A job left over that no claim can take (a paused queue, no handler) counts too: only the limit itself
            // matters, and reaching it exactly with nothing more to run is rare.
            if (runs >= limit && Store.ListQueuesWithEnqueuedJobs().Count > 0)
            {
                throw new InvalidOperationException(
                    $"The test harness ran {runs} jobs in one call and jobs are still enqueued: they went on enqueuing jobs, " +
                    $"{MaxRunsBeyondPending} more than were pending when the call began, as a job that enqueues itself does. " +
                    "Each job that ran is written as it ended; call RunPendingAsync again to run more.");
            }
        }
    }

    private static void RejectOwnClockOrStore(ServiceCollection services, FakeTimeProvider time)
    {
        if (services.Any(d => d.ServiceType == typeof(TimeProvider) && !ReferenceEquals(d.ImplementationInstance, time)))
        {
            throw new InvalidOperationException(
                "The test's services register a TimeProvider of their own, so the node would read another clock than the " +
                "harness moves. Pass the test's FakeTimeProvider to BellhopTestHarness.StartAsync as its time instead.");
        }

        if (services.Any(d => d.ServiceType == typeof(IJobStore) || d.ServiceType == typeof(IJobIndex)))
        {
            throw new InvalidOperationException(
                "The test's services register a job store of their own, so the node would use another store than the " +
                "harness drains. The harness always uses its own in-memory store; remove the registration.");
        }
    }

    /// <summary>What a worker's promotion and trigger duties do, once, against the clock as it is now.</summary>
    private async Task BringDueAsync(CancellationToken ct)
    {
        bool more;
        do
        {
            more = (await Store.PromoteDueJobsAsync(_promotionBatchSize, _promotionLookAhead, _nodeId, ct).ConfigureAwait(false)).Promoted.Count == _promotionBatchSize;
        }
        while (more);

        do
        {
            more = await _occurrences.StartWaitingAsync(Store, ct).ConfigureAwait(false) >= RecurringOccurrences.BatchSize;
        }
        while (more);

        var passes = 0;
        do
        {
            more = (await _trigger.TriggerDueAsync(Store, ct).ConfigureAwait(false)).RunAgain;
        }
        while (more && ++passes < _maxTriggerPassesAtOnce);
    }

    private Busy Enter()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            throw new InvalidOperationException(
                "The test harness is already running jobs: RunPendingAsync or AdvanceTimeAsync was called from a job's " +
                "handler, or from two threads at once. Make one call at a time, from the test.");
        }

        return new Busy(this);
    }

    private readonly struct Busy(BellhopTestHarness harness) : IDisposable
    {
        public void Dispose() => Volatile.Write(ref harness._busy, 0);
    }
}
