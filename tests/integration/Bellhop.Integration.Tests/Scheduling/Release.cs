using System.Diagnostics.Metrics;
using Bellhop.Events;
using Bellhop.Execution;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Telemetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// The recurring jobs one release's code declares, all of <see cref="PlainJob"/>: as a node's configuration, as the
/// definitions that code builds and as the heartbeat a node on it publishes, so a test can run nodes of several
/// releases on one store, or stand in for a node that runs elsewhere.
/// </summary>
internal sealed class Release(params (string Name, ISchedule Schedule, PlainJob? Job, RecurringJobOptions? Options)[] jobs)
{
    /// <summary>Declares the release's jobs on a node.</summary>
    public void Configure(BellhopBuilder bellhop)
    {
        foreach (var (name, schedule, job, options) in jobs)
        {
            bellhop.AddRecurring(name, schedule, job, options);
        }
    }

    /// <summary>The definitions the release's code builds, as a node on it builds them.</summary>
    public DeclaredRecurringJobs Code() => new(Registry(), Payloads());

    public DeclaredRecurringJob this[string name] => Code().Declared[name];

    public string HashOf(string name) => this[name].DefinitionHash;

    /// <summary>A reconciler running this release's code, as a worker node on it runs one, with no event observer.</summary>
    public RecurringReconciler Reconciler(ILoggerFactory? logs = null)
    {
        var factory = logs ?? NullLoggerFactory.Instance;
        return new(Code(), Misses(factory), Options.Create(new BellhopOptions()), factory.CreateLogger<RecurringReconciler>());
    }

    /// <summary>
    /// The recurring writers a worker node on this release has, on <paramref name="store"/>: its manager, its trigger and
    /// its reconciler, with no event observer, built without a host so no duty runs on its own.
    /// </summary>
    /// <param name="configuration">
    /// The node's configuration section Bellhop:RecurringJobs, whose jobs it declares besides the release's code; none when null.
    /// </param>
    /// <param name="bellhop">The node's options, such as its MisfireThreshold; the defaults when null.</param>
    /// <param name="time">The node's clock, which the trigger maps its next due instant to; a fake clock of its own when null.</param>
    public RecurringWriters Writers(
        IJobStore store,
        ILoggerFactory? logs = null,
        IOptionsMonitor<RecurringJobsConfiguration>? configuration = null,
        BellhopOptions? bellhop = null,
        TimeProvider? time = null)
    {
        var factory = logs ?? NullLoggerFactory.Instance;
        var registry = Registry();
        var payloads = Payloads();
        var code = new DeclaredRecurringJobs(registry, payloads, configuration);
        var options = Options.Create(bellhop ?? new BellhopOptions());
        var identity = new NodeIdentity();
        var misses = Misses(factory, identity);
        var node = new NodeStore();
        node.Running(store);
        var metrics = new BellhopMetrics(
            new QueueDepths(node, new FakeTimeProvider(), options, factory.CreateLogger<QueueDepths>()),
            new ListenerFailures(factory.CreateLogger<ListenerFailures>()),
            new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());
        var occurrences = new RecurringOccurrences(
            registry, payloads, identity, misses.Events, metrics,
            new CorrelationCapture(new ServiceCollection().BuildServiceProvider(), options, factory.CreateLogger<CorrelationCapture>()),
            options, factory.CreateLogger<RecurringOccurrences>());
        var manager = new RecurringJobManager(
            registry, payloads, code, occurrences, misses.Reports, node, identity, options, new BellhopRegistration(),
            new ServiceCollection().BuildServiceProvider(), factory.CreateLogger<RecurringJobManager>());
        var trigger = new RecurringTrigger(code, occurrences, misses.Reports, options, time ?? new FakeTimeProvider(), factory.CreateLogger<RecurringTrigger>());
        var reconciler = new RecurringReconciler(code, misses.Reports, options, factory.CreateLogger<RecurringReconciler>());
        return new RecurringWriters(store, manager, trigger, reconciler, code);
    }

    /// <summary>The heartbeat a worker node on this release publishes, for a node the test only stands in for.</summary>
    public NodeHeartbeat Heartbeat(string node) => new(node, [], Code().Hashes());

    private static JobPayloads Payloads() => new(new SystemTextJsonJobSerializer());

    private static RecurringMissReports Misses(ILoggerFactory logs) => Misses(logs, new NodeIdentity()).Reports;

    private static (RecurringMissReports Reports, JobEventDispatcher Events) Misses(ILoggerFactory logs, NodeIdentity identity)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var events = new JobEventDispatcher(
            services, services.GetRequiredService<IServiceScopeFactory>(), new JobContextAccessor(), new JobCompletions(), logs.CreateLogger<JobEventDispatcher>());
        return (new RecurringMissReports(events, identity, logs.CreateLogger<RecurringMissReports>()), events);
    }

    private JobRegistry Registry()
    {
        var registry = new JobRegistry();
        registry.Register(typeof(PlainJob), typeof(PlainJobHandler));
        foreach (var (name, schedule, job, options) in jobs)
        {
            registry.Configure(typeof(PlainJob)).Recurring(name, schedule, job, options);
        }

        return registry;
    }
}
