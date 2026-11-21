using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// Worker slots of several nodes over one PostgreSQL database, each slot with a store of its own, so with its own
/// connection pool, as slots of separate processes would claim: each claims in a loop and hands what it claimed to the
/// test, while the test's side loops run beside them.
/// </summary>
internal sealed class ClaimingSlots : IAsyncDisposable
{
    private readonly List<ClaimingSlot> _slots;
    private int _claims;
    private int _emptyClaims;

    private ClaimingSlots(List<ClaimingSlot> slots) => _slots = slots;

    public IReadOnlyList<ClaimingSlot> Slots => _slots;

    /// <summary>How many claims returned a job.</summary>
    public int Claims => Volatile.Read(ref _claims);

    /// <summary>How many claims returned none.</summary>
    public int EmptyClaims => Volatile.Read(ref _emptyClaims);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Slots named node-a, node-b, ... with <paramref name="slotsPerNode"/> each, and a seeded random of their own.</summary>
    public static ClaimingSlots Create(TestDatabase db, int nodes, int slotsPerNode, int seed)
    {
        var slots = new List<ClaimingSlot>();
        for (var node = 0; node < nodes; node++)
        {
            for (var slot = 0; slot < slotsPerNode; slot++)
            {
                slots.Add(new ClaimingSlot($"node-{(char)('a' + node)}", db.CreateStore(), new Random((seed * 1000) + slots.Count)));
            }
        }

        return new ClaimingSlots(slots);
    }

    /// <summary>
    /// Runs every slot's claim loop, with <paramref name="claim"/>'s request for its node, and every side loop over and
    /// over, until <paramref name="until"/> holds or <paramref name="timeout"/> has passed; then stops them all.
    /// </summary>
    /// <returns>Whether <paramref name="until"/> held before the time ran out.</returns>
    public async Task<bool> RunAsync(
        Func<string, JobClaim> claim,
        Func<ClaimingSlot, ClaimedJob, CancellationToken, Task> handle,
        Func<Task<bool>> until,
        TimeSpan timeout,
        params Func<CancellationToken, Task>[] sideLoops)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var loops = _slots.Select(slot => Task.Run(() => ClaimLoopAsync(slot, claim(slot.Node), handle, stop.Token), Ct))
            .Concat(sideLoops.Select(loop => Task.Run(() => RepeatAsync(loop, stop.Token), Ct)))
            .ToList();
        var deadline = DateTime.UtcNow + timeout;
        var held = false;
        try
        {
            while (!(held = await until()) && DateTime.UtcNow < deadline && !loops.Any(l => l.IsFaulted))
            {
                await Task.Delay(20, Ct);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(loops);
        }

        return held;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var slot in _slots)
        {
            await slot.Store.DisposeAsync();
        }
    }

    private static async Task RepeatAsync(Func<CancellationToken, Task> loop, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await loop(ct);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task ClaimLoopAsync(ClaimingSlot slot, JobClaim claim, Func<ClaimingSlot, ClaimedJob, CancellationToken, Task> handle, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await slot.Store.ClaimJobAsync(claim, ct) is { } claimed)
                {
                    Interlocked.Increment(ref _claims);
                    await handle(slot, claimed, ct);
                }
                else
                {
                    Interlocked.Increment(ref _emptyClaims);
                    await Task.Delay(1, ct);
                }
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
