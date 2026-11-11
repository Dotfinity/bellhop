using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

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
    public CodeRecurringJobs Code()
    {
        var registry = new JobRegistry();
        registry.Register(typeof(PlainJob), typeof(PlainJobHandler));
        foreach (var (name, schedule, job, options) in jobs)
        {
            registry.Configure(typeof(PlainJob)).Recurring(name, schedule, job, options);
        }

        return new CodeRecurringJobs(registry, new JobPayloads(new SystemTextJsonJobSerializer()));
    }

    public CodeRecurringJob this[string name] => Code().Declared[name];

    public string HashOf(string name) => this[name].DefinitionHash;

    /// <summary>A reconciler running this release's code, as a worker node on it runs one.</summary>
    public RecurringReconciler Reconciler(ILoggerFactory? logs = null) =>
        new(Code(), Options.Create(new BellhopOptions()), (logs ?? NullLoggerFactory.Instance).CreateLogger<RecurringReconciler>());

    /// <summary>The heartbeat a worker node on this release publishes, for a node the test only stands in for.</summary>
    public NodeHeartbeat Heartbeat(string node) => new(node, [], Code().Hashes());
}
