using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Namespaces;

/// <summary>
/// Namespaces under concurrency on one PostgreSQL schema: worker slots of three namespaces, the default one and two
/// others, each slot on a store of its own and so on a connection pool of its own, create and claim jobs of one name on
/// one queue at random and end their runs at random, while a maintainer of each namespace promotes the retries and
/// recovers the leases that run out. Each payload names the namespace that created it, and the jobs table records it.
/// </summary>
public sealed class NamespaceRaceTests(PostgresServer server)
{
    private const string _queue = "q";
    private const string _name = "n";
    private const int _jobsPerNamespace = 250;
    private const int _nodesPerNamespace = 2;
    private const int _slotsPerNode = 3;

    private static readonly string[] _namespaces = [StoreNamespace.Default, "a", "b"];

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(90);

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1251)]
    [InlineData(1252)]
    [InlineData(1253)]
    [Trait("Req", "INV-125")]
    [Trait("Req", "INV-103")]
    [Trait("Req", "TECH-37")]
    public async Task SlotsOfThreeNamespacesOnOneSchema_CreatingAndClaimingOneJobNameOnOneQueueAtRandom_ClaimOnlyTheirOwnNamespacesJobs_AndNoJobHasTwoUnexpiredClaims(int seed)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var run = await Run.StartAsync(db, seed);

        var finished = await run.RunAsync(_timeout);

        var because = $"seed {seed}";
        run.Violations.Should().BeEmpty("{0}: no slot claims another namespace's job or a job that holds an unexpired claim", because);
        finished.Should().BeTrue("{0}: every job of every namespace ends within the time", because);
        var stored = await StoredNamespacesAsync(db);
        stored.Should().HaveCount(_jobsPerNamespace * _namespaces.Length, "{0}: every job created is stored once", because);
        foreach (var ns in _namespaces)
        {
            var claims = run.Claims.Where(c => c.Namespace == ns).ToList();
            var created = run.Created[ns];
            created.Should().HaveCount(_jobsPerNamespace, "{0}: {1} created all its jobs", because, ns);
            created.Keys.Should().OnlyContain(id => stored[PostgresJobs.Number(id)] == ns, "{0}: the jobs table records {1} on every job {1} created", because, ns);
            claims.Should().OnlyContain(
                c => created.ContainsKey(c.Id) && created[c.Id] == c.Payload,
                "{0}: every job {1}'s slots claimed is one {1} created, by its id and its payload", because, ns);
            claims.Select(c => c.Token).Should().OnlyHaveUniqueItems("{0}: every claim has a lease token of its own", because);
            (await db.ScalarAsync<long>(
                    $"SELECT count(*) FROM bellhop.job_transitions AS t JOIN bellhop.jobs AS j ON j.id = t.job_id " +
                    $"WHERE j.namespace = '{ns}' AND t.reason = {(int)JobTransitionReason.Claimed}"))
                .Should().Be(claims.Count, "{0}: every claim of a job of {1} was made by one of {1}'s slots", because, ns);
            (await db.ScalarAsync<long>(
                    $"SELECT count(DISTINCT t.node) FROM bellhop.job_transitions AS t JOIN bellhop.jobs AS j ON j.id = t.job_id " +
                    $"WHERE j.namespace = '{ns}' AND t.reason = {(int)JobTransitionReason.Claimed}"))
                .Should().Be(_nodesPerNamespace, "{0}: both of {1}'s nodes claimed", because, ns);
            claims.Count.Should().BeGreaterThan(_jobsPerNamespace, "{0}: {1}'s retries, releases and recovered leases were claimed again", because, ns);
        }

        run.Created.Values.SelectMany(c => c.Keys).Should().OnlyHaveUniqueItems("{0}: job ids are unique across the namespaces", because);
        (await db.ScalarAsync<long>(
                "SELECT count(*) FROM bellhop.job_transitions AS t JOIN bellhop.jobs AS j ON j.id = t.job_id WHERE t.node NOT LIKE j.namespace || '-%'"))
            .Should().Be(0, "{0}: only a namespace's own slots and maintainer created, claimed, ended, promoted or recovered its jobs", because);
        (await db.ScalarAsync<long>(
                $"SELECT count(*) FROM (SELECT lease_token FROM bellhop.job_transitions WHERE reason = {(int)JobTransitionReason.Claimed} GROUP BY lease_token HAVING count(*) > 1) AS twice"))
            .Should().Be(0, "{0}: the store gave every claim a lease token of its own", because);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"seed {seed}: {run.Claims.Count} claims, {run.EmptyClaims} empty; " +
            string.Join(", ", _namespaces.Select(ns => $"{ns} {run.Claims.Count(c => c.Namespace == ns)}")));
    }

    /// <summary>The namespace the jobs table records for each job, by the id's number.</summary>
    private static async Task<Dictionary<string, string>> StoredNamespacesAsync(TestDatabase db)
    {
        await using var connection = await db.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("SELECT id, namespace FROM bellhop.jobs", connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var stored = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(Ct))
        {
            stored.Add(reader.GetInt64(0).ToString(CultureInfo.InvariantCulture), reader.GetString(1));
        }

        return stored;
    }

    /// <summary>One claim a slot made: its namespace, and the job's id, payload and lease token.</summary>
    private sealed record Claimed(string Namespace, string Node, JobId Id, string Payload, string Token);

    /// <summary>One slot of one node of one namespace, on a store of its own.</summary>
    private sealed record Slot(string Namespace, string Node, PostgreSqlJobStore Store, Random Random);

    /// <summary>
    /// The slots and maintainers of every namespace, the jobs each namespace created, the claims each slot made, and
    /// every claim of another namespace's job or of a job with an unexpired claim that the slots saw, recorded rather
    /// than thrown so every loop keeps going.
    /// </summary>
    private sealed class Run : IAsyncDisposable
    {
        private readonly TestDatabase _db;
        private readonly List<PostgreSqlJobStore> _stores;
        private readonly List<Slot> _slots;
        private readonly Dictionary<string, PostgreSqlJobStore> _maintainers;
        private readonly ConcurrentDictionary<JobId, string> _held = new();
        private readonly ConcurrentDictionary<string, int> _numbers = new(StringComparer.Ordinal);
        private int _emptyClaims;

        private Run(TestDatabase db, List<PostgreSqlJobStore> stores, List<Slot> slots, Dictionary<string, PostgreSqlJobStore> maintainers)
        {
            _db = db;
            _stores = stores;
            _slots = slots;
            _maintainers = maintainers;
            Created = _namespaces.ToDictionary(ns => ns, _ => new ConcurrentDictionary<JobId, string>(), StringComparer.Ordinal);
        }

        /// <summary>Each namespace's jobs by id, with the payload each was created with.</summary>
        public Dictionary<string, ConcurrentDictionary<JobId, string>> Created { get; }

        public ConcurrentQueue<Claimed> Claims { get; } = new();

        public ConcurrentQueue<string> Violations { get; } = new();

        public int EmptyClaims => Volatile.Read(ref _emptyClaims);

        public static async Task<Run> StartAsync(TestDatabase db, int seed)
        {
            var stores = new List<PostgreSqlJobStore>();
            var slots = new List<Slot>();
            var maintainers = new Dictionary<string, PostgreSqlJobStore>(StringComparer.Ordinal);
            try
            {
                foreach (var ns in _namespaces)
                {
                    var maintainer = db.CreateStore(namespaceName: ns);
                    stores.Add(maintainer);
                    await maintainer.MigrateAsync(Ct);
                    maintainers.Add(ns, maintainer);
                }

                for (var node = 0; node < _nodesPerNamespace; node++)
                {
                    for (var slot = 0; slot < _slotsPerNode; slot++)
                    {
                        foreach (var ns in _namespaces)
                        {
                            var store = db.CreateStore(namespaceName: ns);
                            stores.Add(store);
                            slots.Add(new Slot(ns, $"{ns}-node-{node}", store, new Random((seed * 1000) + slots.Count)));
                        }
                    }
                }
            }
            catch
            {
                foreach (var store in stores)
                {
                    await store.DisposeAsync();
                }

                throw;
            }

            return new Run(db, stores, slots, maintainers);
        }

        /// <summary>Runs every slot and maintainer until every namespace created and ended all its jobs, or the time ran out.</summary>
        public async Task<bool> RunAsync(TimeSpan timeout)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var loops = _slots.Select(slot => Task.Run(() => SlotLoopAsync(slot, stop.Token), Ct))
                .Concat(_maintainers.Select(m => Task.Run(() => MaintainLoopAsync(m.Key, m.Value, stop.Token), Ct)))
                .ToList();
            var deadline = DateTime.UtcNow + timeout;
            var done = false;
            try
            {
                while (!(done = await AllEndedAsync()) && DateTime.UtcNow < deadline && !loops.Any(l => l.IsFaulted))
                {
                    await Task.Delay(50, Ct);
                }
            }
            finally
            {
                await stop.CancelAsync();
                await Task.WhenAll(loops);
            }

            return done;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var store in _stores)
            {
                await store.DisposeAsync();
            }
        }

        private async Task<bool> AllEndedAsync() =>
            Created.Values.All(c => c.Count >= _jobsPerNamespace) &&
            await _db.ScalarAsync<long>(
                $"SELECT count(*) FROM bellhop.jobs WHERE state NOT IN ({(int)JobState.Succeeded}, {(int)JobState.DeadLettered})") == 0;

        private async Task SlotLoopAsync(Slot slot, CancellationToken ct)
        {
            var claim = new JobClaim(slot.Node, [_queue], [_name], _lease);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (slot.Random.Next(3) == 0 && await TryCreateAsync(slot, ct))
                    {
                        continue;
                    }

                    if (await slot.Store.ClaimJobAsync(claim, ct) is { } claimed)
                    {
                        await EndAtRandomAsync(slot, claimed, ct);
                    }
                    else
                    {
                        Interlocked.Increment(ref _emptyClaims);
                        await Task.Delay(slot.Random.Next(0, 3), ct);
                    }
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        /// <summary>Creates the namespace's next job, tagged with the namespace and its number; false once all are created.</summary>
        private async Task<bool> TryCreateAsync(Slot slot, CancellationToken ct)
        {
            var number = _numbers.AddOrUpdate(slot.Namespace, 1, (_, n) => n + 1);
            if (number > _jobsPerNamespace)
            {
                return false;
            }

            var payload = string.Create(CultureInfo.InvariantCulture, $"{{\"ns\":\"{slot.Namespace}\",\"n\":{number}}}");
            var creation = await slot.Store.CreateJobAsync(new NewJob(_name, payload, _queue, priority: slot.Random.Next(3), maxAttempts: 100), slot.Node, ct);
            if (!Created[slot.Namespace].TryAdd(creation.JobId, payload))
            {
                Violations.Enqueue($"{slot.Node} created job {creation.JobId} of {slot.Namespace}, an id {slot.Namespace} already had");
            }

            return true;
        }

        private async Task EndAtRandomAsync(Slot slot, ClaimedJob claimed, CancellationToken ct)
        {
            var (id, token, node, store) = (claimed.Job.Id, claimed.LeaseToken, slot.Node, slot.Store);
            Claims.Enqueue(new Claimed(slot.Namespace, node, id, claimed.Job.Payload, token));
            var tagged = JsonDocument.Parse(claimed.Job.Payload).RootElement.GetProperty("ns").GetString();
            if (tagged != slot.Namespace)
            {
                Violations.Enqueue($"{node} of {slot.Namespace} claimed job {id} of {tagged}");
            }

            if (!_held.TryAdd(id, token))
            {
                Violations.Enqueue($"{node} claimed job {id} of {slot.Namespace} while claim {_held[id]} of it was unexpired");
            }

            await Task.Delay(slot.Random.Next(0, 3), ct);

            // The claim ends before the call that ends it commits, so a claim the call makes room for never finds it held.
            _held.TryRemove(id, out _);
            var choice = claimed.Job.Attempt >= 4 ? 0 : slot.Random.Next(100);
            switch (choice)
            {
                case < 45:
                    await store.EndRunAsync(id, token, node, RunOutcome.Succeeded(), ct);
                    break;
                case < 70:
                    await store.EndRunAsync(id, token, node, RunOutcome.Failed(_failure, TimeSpan.Zero, JobTransitionReason.Failed), ct);
                    break;
                case < 82:
                    await store.EndRunAsync(id, token, node, RunOutcome.HandedBack, ct);
                    break;
                case < 92:
                    // The lease runs out while the handler goes on; the namespace's maintainer takes the job back, and the
                    // handler's late end then finds its lease gone, or comes first.
                    await _db.ExecuteAsync(string.Create(
                        CultureInfo.InvariantCulture,
                        $"UPDATE bellhop.jobs SET lease_expires_at = now() - interval '1 second' WHERE id = {PostgresJobs.Number(id)} AND lease_token = '{token}'"));
                    await Task.Delay(slot.Random.Next(0, 10), ct);
                    await store.EndRunAsync(id, token, node, RunOutcome.Succeeded(), ct);
                    break;
                default:
                    await store.EndRunAsync(id, token, node, RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), ct);
                    break;
            }
        }

        /// <summary>Promotion and lease recovery of one namespace, as its worker nodes' duties run them.</summary>
        private static async Task MaintainLoopAsync(string ns, PostgreSqlJobStore store, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), $"{ns}-maintainer", ct);
                    await store.RecoverExpiredLeasesAsync(100, $"{ns}-maintainer", ct);
                    await Task.Delay(5, ct);
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    return;
                }
            }
        }
    }
}
