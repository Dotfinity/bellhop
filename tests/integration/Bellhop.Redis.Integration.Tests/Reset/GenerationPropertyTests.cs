using System.Globalization;
using Bellhop.Nodes;
using Bellhop.Redis.Server;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// Random runs of three worker stores and a client store on one namespace, from an empty server, over a fixed set of
/// seeds: claims alone and all at once, heartbeats, re-seeded passes, time passing on the server's clock, restarts (a new
/// store instance, which remembers nothing) and reconnections. With no flush and no rollback no node reports a reset;
/// with one flush or one rollback written into the store, exactly one is reported, by the worker the run lets read the
/// marker next. Throughout, the writes the server recorded on the generation hash, replayed in order, never advance a
/// flagged marker, advance each value at most once, and without a loss only ever move the marker forward. Every failure
/// names its seed, and a failure inside a run its step.
/// </summary>
public sealed class GenerationPropertyTests(RedisServer server) : RedisTest(server), IDisposable
{
    private const int _steps = 40;

    private static readonly int[] _seeds = [11, 23, 37, 41, 59];

    private static readonly TimeSpan[] _passes =
        [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(70), TimeSpan.FromMinutes(6)];

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

    private readonly CapturingLoggerProvider _logs = new();

    [Theory]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-528")]
    [Trait("Req", "REQ-530")]
    [Trait("Req", "REQ-527")]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-529")]
    [InlineData("none")]
    [InlineData("flush")]
    [InlineData("rollback")]
    public async Task RandomRuns_ReportOneResetPerDetectedLoss_AndNoneWithout_AndAdvanceOnlyUnflaggedValuesOnce(string loss)
    {
        using var factory = LoggerFactory.Create(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var seed in _seeds)
        {
            var namespaceName = $"p{seed}_{loss}";
            var run = new Run(this, factory, namespaceName, seed, seen);
            await run.ExecuteAsync(loss);
            var resets = _logs.Entries.Count(e => e.EventId.Name == "StoreWasReset" && Equals(e.Value("Namespace"), namespaceName));
            resets.Should().Be(loss == "none" ? 0 : 1, $"seed {seed}: {Describe(seen)}");
        }

        foreach (var move in new[] { "initialised", "joined", "cleared", "advanced", "restart", "reconnect", "burst", "settle", "client claim" })
        {
            seen.GetValueOrDefault(move).Should().BePositive($"the runs of seeds {string.Join(", ", _seeds)} must exercise '{move}': {Describe(seen)}");
        }

        if (loss != "none")
        {
            seen.GetValueOrDefault("reset").Should().Be(_seeds.Length, $"each of seeds {string.Join(", ", _seeds)} reports one reset: {Describe(seen)}");
        }
    }

    public void Dispose() => _logs.Dispose();

    private static string Describe(Dictionary<string, int> seen) => string.Join(", ", seen.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"));

    private static JobClaim IdleClaim(string node) => new(node, ["idle"], ["PlainJob"], _lease);

    /// <summary>One seed's run on a namespace of its own.</summary>
    private sealed class Run(GenerationPropertyTests test, ILoggerFactory factory, string namespaceName, int seed, Dictionary<string, int> seen)
    {
        private readonly Random _random = new(seed);
        private readonly List<(RedisJobStore Store, string Name)> _workers = [];
        private readonly HashSet<long> _advancedFrom = [];
        private RedisJobStore _client = null!;
        private bool _lost;
        private int _reconnections;
        private int _step;
        private string _action = "";

        private RedisTestScope Scope => test.Scope;

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        public async Task ExecuteAsync(string loss)
        {
            for (var i = 0; i < 3; i++)
            {
                _workers.Add(Worker());
            }

            _client = Scope.Own(new RedisJobStore(
                new RedisConnection(Scope.ConnectionString()), Scope.Options(), new FakeTimeProvider(), factory, namespaceName, timeOffset: Scope.TimeOffset));
            var lossAt = loss == "none" ? int.MaxValue : _random.Next(10, 25);
            for (_step = 0; _step < _steps; _step++)
            {
                try
                {
                    if (_step >= lossAt && !_lost && await LoseAsync(loss))
                    {
                        continue;
                    }

                    await StepAsync();
                }
                catch (Exception exception)
                {
                    throw new InvalidOperationException($"Seed {seed}, step {_step} ({_action}): {exception.Message}", exception);
                }
            }

            if (loss != "none")
            {
                _lost.Should().BeTrue($"seed {seed}: the run on {namespaceName} found a worker to detect its loss");
            }
        }

        /// <summary>
        /// Loses the marker, by a flush or a rollback below the latest value a worker saw, and lets that worker read the
        /// marker next; false when no worker has seen a value yet.
        /// </summary>
        private async Task<bool> LoseAsync(string loss)
        {
            // A rollback needs a value below the one seen; a flush needs only a value seen.
            var detector = _workers.Where(w => w.Store.Generation.LastSeen is { } seen && (loss == "flush" || seen > 0))
                .OrderByDescending(w => w.Store.Generation.LastSeen).FirstOrDefault();
            if (detector.Store is null)
            {
                _action = $"settle before the {loss}";
                // Lets the reconciliations end and the interval pass, so a worker advances the first marker's lowest value.
                foreach (var (store, _) in _workers)
                {
                    store.Reseeded(store.ReseedPassStarting());
                }

                Scope.PassTime(TimeSpan.FromMinutes(6));
                await RecordedAsync(() => Task.WhenAll(_workers.Select(w => w.Store.ClaimJobAsync(IdleClaim(w.Name), Ct))));
                return false;
            }

            _action = $"{loss}, detected by {detector.Name}";
            if (loss == "flush")
            {
                await Scope.RemoveGenerationAsync(namespaceName);
            }
            else
            {
                var older = detector.Store.Generation.LastSeen!.Value - 1_000_000;
                await Scope.WriteGenerationAsync(older, _random.Next(2) == 0 ? older : null, older, namespaceName);
            }

            _lost = true;
            await RecordedAsync(() => detector.Store.ClaimJobAsync(IdleClaim(detector.Name), Ct));
            return true;
        }

        private async Task StepAsync()
        {
            var roll = _random.Next(100);
            var index = _random.Next(_workers.Count);
            var (store, name) = _workers[index];
            switch (roll)
            {
                case < 35:
                    _action = $"claim on {name}";
                    await RecordedAsync(() => store.ClaimJobAsync(IdleClaim(name), Ct));
                    break;
                case < 43:
                    _action = "burst";
                    Count("burst");
                    await RecordedAsync(() => Task.WhenAll(_workers.Select(w => Task.Run(() => w.Store.ClaimJobAsync(IdleClaim(w.Name), Ct), Ct))));
                    break;
                case < 58:
                    _action = $"re-seeded pass of {name}";
                    store.Reseeded(store.ReseedPassStarting());
                    break;
                case < 68:
                    _action = $"heartbeat of {name}";
                    var pass = store.ReseedPassStarting();
                    await RecordedAsync(() => store.RecordHeartbeatAsync(new NodeHeartbeat(name, ["PlainJob"]), Ct));
                    store.Reseeded(pass);
                    break;
                case < 82:
                    var time = _passes[_random.Next(_passes.Length)];
                    _action = $"pass {time}";
                    Scope.PassTime(time);
                    break;
                case < 89:
                    _action = $"restart of {name}";
                    Count("restart");
                    await store.DisposeAsync();
                    _workers[index] = Worker();
                    break;
                case < 92 when _reconnections < 1:
                    _action = $"reconnect of {name}";
                    Count("reconnect");
                    _reconnections++;
                    await Reconnections.KillAndReconnectAsync(test.Server.AdminServer, name, await store.Connection.GetMultiplexerAsync(Ct));
                    await Reconnections.UntilAnsweredAsync(store);
                    break;
                case >= 92 and < 97:
                    // Ends the reconciliations and lets the interval pass, then every worker claims at once: clears and
                    // advances race.
                    _action = "settle";
                    Count("settle");
                    foreach (var (worker, _) in _workers)
                    {
                        worker.Reseeded(worker.ReseedPassStarting());
                    }

                    Scope.PassTime(TimeSpan.FromMinutes(6));
                    await RecordedAsync(() => Task.WhenAll(_workers.Select(w => Task.Run(() => w.Store.ClaimJobAsync(IdleClaim(w.Name), Ct), Ct))));
                    await RecordedAsync(() => Task.WhenAll(_workers.Select(w => Task.Run(() => w.Store.ClaimJobAsync(IdleClaim(w.Name), Ct), Ct))));
                    break;
                default:
                    _action = "client claim";
                    Count("client claim");
                    var job = (await _client.CreateJobAsync(new NewJob("PlainJob", "{}", "client"), "client", Ct)).JobId;
                    await RecordedAsync(() => _client.ClaimJobByIdAsync(job, "client", _lease, Ct));
                    break;
            }
        }

        private (RedisJobStore Store, string Name) Worker()
        {
            var connectionString = Scope.ConnectionString();
            var store = Scope.Own(new RedisJobStore(
                new RedisConnection(connectionString), Scope.Options(), new FakeTimeProvider(), factory, namespaceName, timeOffset: Scope.TimeOffset));
            store.WorkerStarting();
            return (store, Reconnections.ClientName(connectionString));
        }

        /// <summary>
        /// Runs the action and replays the writes it made to the generation hash on the hash as it was before, checking
        /// each advance against the replayed state; counts the moves the action's logs and writes show.
        /// </summary>
        private async Task RecordedAsync(Func<Task> action)
        {
            var before = await Scope.GenerationAsync(namespaceName);
            var logged = test._logs.Entries.Count;
            var lines = await CallRecording.RecordAsync(Scope, action);
            var key = Scope.GenerationKey(namespaceName).ToString();
            var state = before;
            foreach (var line in lines.Where(l => l.Line.IsLua && l.Line.Arguments.Count > 1 && l.Line.Arguments[1] == key))
            {
                var arguments = line.Line.Arguments;
                switch (line.Line.Command)
                {
                    case "HSET" when arguments.Count == 4 && arguments[2] == "marker":
                        Count("advanced");
                        state.IsFlagged.Should().BeFalse($"a flagged marker is never advanced ({namespaceName})");
                        var to = long.Parse(arguments[3], CultureInfo.InvariantCulture);
                        to.Should().BeGreaterThan(state.Marker!.Value, "an advance moves the marker forward");
                        _advancedFrom.Add(state.Marker!.Value).Should().BeTrue($"the value {state.Marker} is advanced at most once ({namespaceName})");
                        state = state with { Marker = to };
                        break;
                    case "HSET":
                        var marker = long.Parse(arguments[3], CultureInfo.InvariantCulture);
                        if (!_lost)
                        {
                            (state.Marker is null ? marker == 0 : marker > state.Marker).Should().BeTrue(
                                $"without a loss only the first marker is written over none, and a marker only moves forward ({namespaceName})");
                        }

                        state = new GenerationHash(marker, long.Parse(arguments[5], CultureInfo.InvariantCulture), long.Parse(arguments[7], CultureInfo.InvariantCulture));
                        break;
                    case "HDEL":
                        state = state with { Reconciling = null };
                        break;
                }
            }

            (await Scope.GenerationAsync(namespaceName)).Should().Be(state, "the replayed writes give the hash the server holds");
            foreach (var entry in test._logs.Entries.Skip(logged).Where(e => Equals(e.Value("Namespace"), namespaceName)))
            {
                switch (entry.EventId.Name)
                {
                    case "StoreWasReset":
                        Count("reset");
                        break;
                    case "StoreInitialised":
                        Count("initialised");
                        break;
                    case "StoreReconciliationJoined":
                        Count("joined");
                        break;
                    case "StoreReconciled":
                        Count("cleared");
                        break;
                }
            }
        }

        private void Count(string move) => seen[move] = seen.GetValueOrDefault(move) + 1;
    }
}
