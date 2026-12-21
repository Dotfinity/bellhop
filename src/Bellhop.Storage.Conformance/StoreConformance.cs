using Bellhop.Storage.Conformance.Checks;

namespace Bellhop.Storage.Conformance;

/// <summary>
/// The base of every area suite of the conformance suite. A store's test project runs an area by deriving a sealed test
/// class from that area's suite and creating its store in <see cref="CreateStoreAsync"/>; every test then runs on a store
/// of its own.
/// </summary>
/// <remarks>
/// A test that needs a capability the store does not report is skipped, naming the capability; one that checks what a
/// store without a capability does is skipped for a store that reports it.
/// <para>
/// A class overrides a virtual test when its store keeps the contract but its engine legitimately differs, with a comment
/// that says why; a difference of clock or precision belongs in the <see cref="ConformanceStore"/> instead. The override
/// takes no test attribute: xUnit reads <c>[Fact]</c> or <c>[Theory]</c>, the data rows, the traits and the display name
/// from the suite's method, and runs the override once in its place. A theory's data attributes repeated on the override
/// run every row twice; a <c>[Trait]</c> on it adds to the suite's.
/// </para>
/// </remarks>
public abstract class StoreConformance
{
    /// <summary>
    /// How many rounds each race check runs: callers start at once on the stores <see cref="ConformanceStore.OpenNodeAsync"/>
    /// gives, and each round is judged on its own. A store whose calls are cheap raises it, so a rare interleaving is
    /// likelier to be met.
    /// </summary>
    protected virtual int RaceRounds => 15;

    /// <summary>
    /// How many seeded random runs each property check makes, each of a fixed number of steps checked after every step. A
    /// store whose calls are cheap raises it; a failure names the seed that reproduces it.
    /// </summary>
    protected virtual int RandomRuns => 8;

    /// <summary>Creates a store for one test: an empty storage with its schema in place, which the test disposes.</summary>
    /// <param name="ct">Cancels the creation.</param>
    protected abstract Task<ConformanceStore> CreateStoreAsync(CancellationToken ct);

    /// <summary>The cancellation of the running test, which every call of the suite takes.</summary>
    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary><see cref="RaceRounds"/>, failing the test when it is below one: a race check of no rounds proves nothing.</summary>
    private protected int RaceRoundCount => AtLeastOne(RaceRounds, nameof(RaceRounds));

    /// <summary><see cref="RandomRuns"/>, failing the test when it is below one: a property check of no runs proves nothing.</summary>
    private protected int RandomRunCount => AtLeastOne(RandomRuns, nameof(RandomRuns));

    /// <summary>
    /// Wraps each store <see cref="CreateStoreAsync"/> creates before a test uses it, so the repository's own tests can run
    /// the suite on a store whose calls are recorded or that is broken on purpose. The wrapper owns the store it wraps.
    /// </summary>
    internal Func<ConformanceStore, ConformanceStore>? StoreWrapper { get; set; }

    /// <summary>
    /// Skips the running test unless the store reports <paramref name="capability"/>, naming the store's type and what the
    /// test would have checked.
    /// </summary>
    /// <param name="store">The store under test.</param>
    /// <param name="capability">A single capability the test needs.</param>
    /// <param name="ct">Cancels the read of the store's capabilities.</param>
    private protected static async Task RequireAsync(ConformanceStore store, StoreCapabilities capability, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (!(await store.Store.GetCapabilitiesAsync(ct).ConfigureAwait(false)).HasFlag(capability))
        {
            var what = capability switch
            {
                StoreCapabilities.ResultStorage => "it keeps no job result for the result checks to read",
                StoreCapabilities.Namespaces => "it binds no other namespace for the namespace checks to use",
                StoreCapabilities.TransactionalEnqueue => "it enqueues in no caller's transaction for the transaction checks to use",
                StoreCapabilities.PushNotifications => "it pushes no new-job notification for the notification checks to wait for",
                _ => "the checks that need it do not apply",
            };
            Assert.Skip($"{store.Store.GetType().Name} does not report StoreCapabilities.{capability}, so {what}.");
        }
    }

    /// <summary>
    /// Skips the running test when the store reports <paramref name="capability"/>, naming the store's type: the test
    /// checks what a store without it does.
    /// </summary>
    /// <param name="store">The store under test.</param>
    /// <param name="capability">A single capability the test checks the absence of.</param>
    /// <param name="ct">Cancels the read of the store's capabilities.</param>
    private protected static async Task RequireWithoutAsync(ConformanceStore store, StoreCapabilities capability, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        if ((await store.Store.GetCapabilitiesAsync(ct).ConfigureAwait(false)).HasFlag(capability))
        {
            Assert.Skip($"{store.Store.GetType().Name} reports StoreCapabilities.{capability}, so the checks of a store without it do not apply.");
        }
    }

    /// <summary>Runs <paramref name="check"/> on a store of its own, once it reports every capability given.</summary>
    private protected async Task StoreCheckAsync(Func<ConformanceStore, Task> check, params StoreCapabilities[] needs)
    {
        var created = await CreateStoreAsync(Ct).ConfigureAwait(false);
        await using var store = StoreWrapper is { } wrap ? wrap(created) : created;
        foreach (var capability in needs)
        {
            await RequireAsync(store, capability, Ct).ConfigureAwait(false);
        }

        await check(store).ConfigureAwait(false);
    }

    /// <summary>Runs a continuation check on a store of its own, once it reports every capability given.</summary>
    private protected Task ContinuationCheckAsync(Func<ContinuationStore, Task> check, params StoreCapabilities[] needs) =>
        StoreCheckAsync(store => check(new ContinuationStore(store)), needs);

    /// <summary>Runs a jobs-list check on a store of its own.</summary>
    private protected Task QueryCheckAsync(Func<QueryStore, Task> check) =>
        StoreCheckAsync(store => check(new QueryStore(store)));

    /// <summary>Runs a rule-evaluation check on a store of its own, once it reports every capability given.</summary>
    private protected Task EvaluationCheckAsync(Func<EvaluationStore, Task> check, params StoreCapabilities[] needs) =>
        StoreCheckAsync(store => check(new EvaluationStore(store)), needs);

    /// <summary>Opens <paramref name="count"/> stores of the default namespace, the first <see cref="ConformanceStore.Store"/>.</summary>
    private protected static async Task<IReadOnlyList<IJobStore>> NodesAsync(ConformanceStore store, int count)
    {
        var nodes = new List<IJobStore> { store.Store };
        while (nodes.Count < count)
        {
            nodes.Add(await store.OpenNodeAsync(Ct).ConfigureAwait(false));
        }

        return nodes;
    }

    private int AtLeastOne(int value, string property)
    {
        if (value < 1)
        {
            Assert.Fail($"{GetType().Name} sets {property} to {value}; it must be 1 or more for the checks that read it to check anything.");
        }

        return value;
    }
}
