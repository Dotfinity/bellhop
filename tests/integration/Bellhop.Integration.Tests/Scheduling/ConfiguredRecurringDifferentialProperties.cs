using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using static Bellhop.Tests.Scheduling.RecurringConfiguration;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// A differential test of INV-209: the same seeded random sequence of node starts and stops, definition changes,
/// operator edits, pauses, resumes and removals, and scheduler passes, on two worker nodes over the in-memory store, run
/// once with job r defined in code (AddRecurring) and once in configuration, in lockstep. In the code run a definition
/// change restarts that node on the changed code; in the configuration run it reloads that node's configuration. The
/// node then runs a scheduler pass in both, so the runs stay comparable. Nodes are built in process, without a host, so
/// only the test moves them; each publishes its heartbeat at each of its passes.
/// </summary>
public sealed class ConfiguredRecurringDifferentialProperties
{
    private const string _name = "r";

    private static readonly DateTimeOffset _storeNow = At(2026, 11, 10, 12, 30);

    private static readonly Definition[] _definitions =
    [
        new("0 * * * *", new PlainJob("ops", 1), new RecurringJobOptions()),
        new("0 * * * *", new PlainJob("ops", 2), new RecurringJobOptions()),
        new("*/20 * * * *", new PlainJob("ops", 1), new RecurringJobOptions { AllowRuntimeOverride = true }),
        new("0 3 * * *", null, new RecurringJobOptions { OrphanPolicy = OrphanPolicy.Delete }),
        new("0 * * * *", new PlainJob("ops", 1), new RecurringJobOptions { AllowRuntimeOverride = true, OrphanPolicy = OrphanPolicy.Delete }),
        new("@every 00:45:00", new PlainJob("ops", 3), new RecurringJobOptions
        {
            MisfirePolicy = MisfirePolicy.Skip,
            OverlapPolicy = OverlapPolicy.Allow,
            ActiveFrom = At(2026, 11, 10, 14),
            ActiveUntil = At(2026, 11, 11, 6),
        }),
    ];

    private static readonly string[] _editSchedules = ["*/10 * * * *", "30 * * * *", "0 4 * * *"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private enum Kind
    {
        Start,
        Stop,
        Change,
        Edit,
        Pause,
        Resume,
        Remove,
        Pass,
    }

    [Fact]
    [Trait("Req", "INV-209")]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-202")]
    [Trait("Req", "REQ-203")]
    [Trait("Req", "REQ-204")]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "REQ-206")]
    [Trait("Req", "REQ-207")]
    [Trait("Req", "REQ-211")]
    [Trait("Req", "INV-206")]
    [Trait("Req", "REQ-241")]
    public async Task AJobDefinedInConfiguration_GoesThroughTheSameStatesDefinitionsAndNextRuns_AsTheSameJobDefinedInCode_OnlyItsOriginDiffers()
    {
        var reached = new Dictionary<string, int>(StringComparer.Ordinal);
        await RandomCases.ForAllAsync(60, async random =>
        {
            var steps = Enumerable.Range(0, 80).Select(_ => RandomStep(random)).ToList();
            var code = new Run(inConfiguration: false);
            var configured = new Run(inConfiguration: true);
            for (var i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                var codeOutcome = await code.ApplyAsync(step);
                var configuredOutcome = await configured.ApplyAsync(step);
                var because = $"step {i}: {step}";

                configuredOutcome.Should().Be(codeOutcome, because);
                var (codeJob, codeOccurrences) = await code.ObserveAsync();
                var (configuredJob, configuredOccurrences) = await configured.ObserveAsync();
                if (codeJob is null)
                {
                    configuredJob.Should().BeNull(because);
                }
                else
                {
                    configuredJob.Should().NotBeNull(because);
                    configuredJob!.Origin.Should().Be(RecurringJobOrigin.Configuration, because);
                    codeJob.Origin.Should().Be(RecurringJobOrigin.Code, because);
                    Comparable(configuredJob).Should().Be(Comparable(codeJob), $"{because}: only the origin differs");
                    configuredJob.DefinitionHash.Should().Be(DeclaredRecurringJob.ConfigurationHashPrefix + codeJob.DefinitionHash, because);
                    Count(reached, codeJob.State.ToString());
                }

                configuredOccurrences.Should().Equal(codeOccurrences, because);
                Count(reached, codeOutcome);
            }
        });

        foreach (var outcome in new[]
        {
            "Orphaned", "Paused", "Active", "edit: accepted", "edit: DefinedInCode", "remove: removed", "remove: WouldBeRecreated",
            "pause: True", "resume: True", "change", "start",
        })
        {
            reached.GetValueOrDefault(outcome).Should().BeGreaterThan(
                10, $"the runs must often reach \"{outcome}\" for the comparison to say anything; they reached {string.Join(", ", reached.Select(r => $"{r.Key} {r.Value}"))}");
        }
    }

    private static Step RandomStep(Random random) => random.Next(16) switch
    {
        0 or 1 => new Step(Kind.Start, random.Next(2), RandomDefinition(random)),
        2 => new Step(Kind.Stop, random.Next(2)),
        3 or 4 => new Step(Kind.Change, random.Next(2), RandomDefinition(random)),
        5 or 6 => new Step(Kind.Edit, Schedule: random.Pick(_editSchedules), Count: random.Next(10, 20)),
        7 => new Step(Kind.Pause),
        8 => new Step(Kind.Resume),
        9 or 10 => new Step(Kind.Remove),
        _ => new Step(Kind.Pass, random.Next(2), Minutes: random.Pick([1, 2, 4, 7, 40])),
    };

    /// <summary>One of the definitions of r, or none, for a node that does not declare it.</summary>
    private static int? RandomDefinition(Random random) => random.Next(_definitions.Length + 1) is var i && i == _definitions.Length ? null : i;

    /// <summary>The stored job as both runs must have it: everything but where it was defined, its hash and its version.</summary>
    private static RecurringJobRecord Comparable(RecurringJobRecord job) =>
        job with { Origin = RecurringJobOrigin.Runtime, DefinitionHash = null, Version = 0 };

    private static void Count(Dictionary<string, int> reached, string what)
    {
        var key = what.StartsWith("change", StringComparison.Ordinal) ? "change" : what.StartsWith("start", StringComparison.Ordinal) ? "start" : what;
        reached[key] = reached.GetValueOrDefault(key) + 1;
    }

    /// <summary>One step of a run: what it is, the node it is on, and its arguments.</summary>
    private sealed record Step(Kind Kind, int Node = 0, int? Definition = null, string? Schedule = null, int Count = 0, int Minutes = 0)
    {
        public override string ToString() => Kind switch
        {
            Kind.Start or Kind.Change => $"{Kind} node {Node} on definition {(Definition is { } d ? d.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none")}",
            Kind.Stop => $"Stop node {Node}",
            Kind.Edit => $"Edit to \"{Schedule}\", payload {Count}",
            Kind.Pass => $"Pass of every running node after {Minutes} minutes",
            _ => Kind.ToString(),
        };
    }

    /// <summary>A definition of r, as AddRecurring declares it in code and as its entry declares it in configuration.</summary>
    private sealed record Definition(string Schedule, PlainJob? Job, RecurringJobOptions Options)
    {
        public Release Code() => new((_name, Bellhop.Scheduling.Schedule.Parse(Schedule), Job, Options));

        public Dictionary<string, string?> Entry() => Plain(
            _name,
            Schedule,
            ("MisfirePolicy", Options.MisfirePolicy.ToString()),
            ("OverlapPolicy", Options.OverlapPolicy.ToString()),
            ("OrphanPolicy", Options.OrphanPolicy.ToString()),
            ("AllowRuntimeOverride", Options.AllowRuntimeOverride ? "true" : "false"),
            ("ActiveFrom", Options.ActiveFrom?.ToString("O", System.Globalization.CultureInfo.InvariantCulture)),
            ("ActiveUntil", Options.ActiveUntil?.ToString("O", System.Globalization.CultureInfo.InvariantCulture)),
            ("Payload", Job is null ? null : RecurringTesting.PayloadOf(Job)));
    }

    /// <summary>One run: a store, an operator's node, and two worker nodes whose declarations of r are in code or in configuration.</summary>
    private sealed class Run
    {
        private readonly bool _inConfiguration;
        private readonly ManualClock _clock = new(_storeNow);
        private readonly IJobStore _store;
        private readonly RecurringWriters _operator;
        private readonly Node[] _nodes = [new("node-a"), new("node-b")];

        public Run(bool inConfiguration)
        {
            _inConfiguration = inConfiguration;
            _store = new InMemoryJobStore(_clock);
            _operator = new Release().Writers(_store);
        }

        private IRecurringJobManager Manager => _operator.Manager;

        /// <summary>Applies the step; what it did, in words both runs must share.</summary>
        public async Task<string> ApplyAsync(Step step)
        {
            var node = _nodes[step.Node];
            switch (step.Kind)
            {
                case Kind.Start when !node.Live:
                    await StartAsync(node, step.Definition, publish: true);
                    await node.Writers!.ReconcileAsync(Ct);
                    return "start";
                case Kind.Stop when node.Live:
                    node.Live = false;
                    return "stop";
                case Kind.Change when node.Live && node.Definition != step.Definition:
                    if (_inConfiguration)
                    {
                        node.Definition = step.Definition;
                        node.Configuration!.Set(Read(EntryOf(step.Definition)));
                    }
                    else
                    {
                        // Its heartbeat record stays the one from before until its next pass, as it does after a reload.
                        await StartAsync(node, step.Definition, publish: false);
                    }

                    await node.Writers!.ReconcileAsync(Ct);
                    return "change";
                case Kind.Edit when await _store.RecurringAsync(_name) is not null:
                    return await OutcomeAsync("edit", async () =>
                    {
                        await Manager.AddOrUpdateAsync(_name, step.Schedule!, new PlainJob("ops", step.Count), ct: Ct);
                        return "accepted";
                    });
                case Kind.Pause:
                    return await OutcomeAsync("pause", async () => (await Manager.PauseAsync(_name, Ct)).ToString());
                case Kind.Resume:
                    return await OutcomeAsync("resume", async () => (await Manager.ResumeAsync(_name, Ct)).ToString());
                case Kind.Remove:
                    return await OutcomeAsync("remove", async () => await Manager.RemoveAsync(_name, Ct) ? "removed" : "not stored");
                case Kind.Pass:
                    _clock.Now += TimeSpan.FromMinutes(step.Minutes);
                    foreach (var live in _nodes.Where(n => n.Live))
                    {
                        await _store.RecordHeartbeatAsync(new NodeHeartbeat(live.Id, [], live.Writers!.Declared.Hashes()), Ct);
                    }

                    foreach (var live in _nodes.Where(n => n.Live))
                    {
                        await live.Writers!.TriggerAsync(Ct);
                        await live.Writers.ReconcileAsync(Ct);
                    }

                    return "pass";
                default:
                    return "nothing";
            }
        }

        /// <summary>The stored job and its occurrences.</summary>
        public async Task<(RecurringJobRecord? Job, IReadOnlyList<(DateTimeOffset, RecurringOccurrenceState)> Occurrences)> ObserveAsync() =>
            (await _store.RecurringAsync(_name), [.. (await _store.AllOccurrencesAsync(_name, Ct)).Select(o => (o.ScheduledFor, o.State))]);

        /// <summary>
        /// Starts the node on the definition: it reconciles what it declares, as a worker node's start does, and
        /// publishes its heartbeat when <paramref name="publish"/> is true.
        /// </summary>
        private async Task StartAsync(Node node, int? definition, bool publish)
        {
            node.Definition = definition;
            if (_inConfiguration)
            {
                node.Configuration = new FakeOptionsMonitor<RecurringJobsConfiguration>(Read(EntryOf(definition)));
                node.Writers = new Release().Writers(_store, configuration: node.Configuration);
            }
            else
            {
                node.Writers = (definition is { } d ? _definitions[d].Code() : new Release()).Writers(_store);
            }

            node.Live = true;
            await node.Writers.StartAsync(Ct);
            if (publish)
            {
                await _store.RecordHeartbeatAsync(new NodeHeartbeat(node.Id, [], node.Writers.Declared.Hashes()), Ct);
            }
        }

        private static Dictionary<string, string?> EntryOf(int? definition) => definition is { } d ? _definitions[d].Entry() : [];

        /// <summary>What the operator's call answered; a rejection by its reason, the two origins' edit refusals alike.</summary>
        private static async Task<string> OutcomeAsync(string call, Func<Task<string>> act)
        {
            try
            {
                return $"{call}: {await act()}";
            }
            catch (RecurringJobRejectedException rejected)
            {
                var reason = rejected.Reason == RecurringJobRejection.DefinedInConfiguration ? RecurringJobRejection.DefinedInCode : rejected.Reason;
                return $"{call}: {reason}";
            }
        }
    }

    /// <summary>A worker node of a run: whether it runs, what it declares and its writers while it runs.</summary>
    private sealed class Node(string id)
    {
        public string Id => id;

        public bool Live { get; set; }

        public int? Definition { get; set; }

        public RecurringWriters? Writers { get; set; }

        public FakeOptionsMonitor<RecurringJobsConfiguration>? Configuration { get; set; }
    }
}
