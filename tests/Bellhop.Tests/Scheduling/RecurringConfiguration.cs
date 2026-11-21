using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// Recurring jobs defined in configuration section Bellhop:RecurringJobs: the settings of an entry, worker nodes whose
/// configuration the test reloads while they run, and the definitions an entry builds, as a node builds them.
/// </summary>
internal static class RecurringConfiguration
{
    public const string Section = "Bellhop:RecurringJobs";

    /// <summary>The settings of one entry, by their configuration keys; a null value leaves the setting out.</summary>
    public static Dictionary<string, string?> Entry(string name, params (string Key, string? Value)[] settings)
    {
        var entry = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in settings)
        {
            if (value is not null)
            {
                entry[$"{Section}:{name}:{key}"] = value;
            }
        }

        return entry;
    }

    /// <summary>An entry of <see cref="PlainJob"/> with the schedule and any other settings.</summary>
    public static Dictionary<string, string?> Plain(string name, string schedule, params (string Key, string? Value)[] settings) =>
        Entry(name, [("Job", "PlainJob"), ("Schedule", schedule), .. settings]);

    /// <summary>The entries together, as one configuration.</summary>
    public static Dictionary<string, string?> Of(params IEnumerable<KeyValuePair<string, string?>>[] entries)
    {
        var all = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            foreach (var (key, value) in entry)
            {
                all[key] = value;
            }
        }

        return all;
    }

    /// <summary>The payload setting of a <see cref="PlainJob"/>: its JSON text.</summary>
    public static (string Key, string? Value) Payload(PlainJob job) => ("Payload", RecurringTesting.PayloadOf(job));

    /// <summary>
    /// Builds a worker node that claims no job and reads <paramref name="configuration"/>, which the test reloads while
    /// it runs, as well as the suite's fixed configuration.
    /// </summary>
    public static JobNode Create(IJobStore store, ReloadableConfiguration configuration, Action<BellhopBuilder>? configure = null)
    {
        var node = JobNode.Create(store, worker: true, claims: false, configure: configure);
        ((IConfigurationBuilder)node.Host.Services.GetRequiredService<IConfiguration>()).Add(configuration);
        return node;
    }

    /// <summary>
    /// Starts a node of <see cref="Create"/> and waits until its heartbeat is published and the passes its start began
    /// are over, so it is idle until the test moves its clock.
    /// </summary>
    public static async Task<JobNode> StartAsync(IJobStore store, ReloadableConfiguration configuration, Action<BellhopBuilder>? configure = null)
    {
        var node = Create(store, configuration, configure);
        await node.Host.StartAsync(TestContext.Current.CancellationToken);
        await node.RunHeartbeatsAsync();
        return node;
    }

    /// <summary>The recurring jobs configuration section of the settings, as the node reads it.</summary>
    public static RecurringJobsConfiguration Read(IDictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var read = new RecurringJobsConfiguration();
        new KeyedConfigurationSource<RecurringJobsConfiguration>(configuration, RecurringJobsConfiguration.SectionPath).Configure(read);
        return read;
    }

    /// <summary>The registered job types of the tests' nodes that configuration names: PlainJob and the welcome email.</summary>
    public static JobRegistry Registry()
    {
        var registry = new JobRegistry();
        registry.Register(typeof(PlainJob), typeof(PlainJobHandler));
        registry.Register(typeof(SendWelcomeEmail), typeof(NoopHandler<SendWelcomeEmail>));
        return registry;
    }

    public static JobPayloads Payloads() => new(new SystemTextJsonJobSerializer());

    /// <summary>The job an entry of the settings declares, as a node with the tests' job types builds it.</summary>
    public static DeclaredRecurringJob Declared(IDictionary<string, string?> settings, string name) =>
        new DeclaredRecurringJobs(Registry(), Payloads(), new FakeOptionsMonitor<RecurringJobsConfiguration>(Read(settings))).Declared[name];
}
