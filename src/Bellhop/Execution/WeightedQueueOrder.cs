namespace Bellhop.Execution;

/// <summary>
/// The order a worker with queue weights asks for its queues in, claim by claim: smooth weighted round-robin, where each
/// queue's credit grows by its weight at each turn it is offered and the queue claimed from pays the turn back.
/// </summary>
/// <remarks>
/// A queue offered ahead of the one a claim landed in had nothing claimable, so it builds no credit for that turn: with
/// every queue claimable, each run of claims as long as the weights' sum gives each queue exactly its weight, and a queue
/// that has nothing to claim takes no share from the others when it has jobs again. Not thread-safe: only the claim loop
/// uses it, one claim at a time.
/// </remarks>
internal sealed class WeightedQueueOrder
{
    private readonly string[] _queues;
    private readonly int[] _weights;
    private readonly long[] _credit;
    private readonly long[] _offered;
    private readonly int[] _ranked;

    /// <param name="queues">The queues in their configured order, which breaks ties.</param>
    /// <param name="weights">A weight of at least 1 for each queue.</param>
    public WeightedQueueOrder(IReadOnlyList<string> queues, IReadOnlyDictionary<string, int> weights)
    {
        _queues = [.. queues];
        _weights = [.. _queues.Select(queue => weights[queue])];
        _credit = new long[_queues.Length];
        _offered = new long[_queues.Length];
        _ranked = new int[_queues.Length];
    }

    /// <summary>The queues in the order the next claim asks for them: the most credit with this turn's weight first.</summary>
    public IReadOnlyList<string> Next()
    {
        for (var i = 0; i < _queues.Length; i++)
        {
            _offered[i] = _credit[i] + _weights[i];
            _ranked[i] = i;
        }

        Array.Sort(_ranked, (x, y) => _offered[x] != _offered[y] ? _offered[y].CompareTo(_offered[x]) : x.CompareTo(y));
        return [.. _ranked.Select(i => _queues[i])];
    }

    /// <summary>
    /// Settles the turn <see cref="Next"/> offered once its claim landed in <paramref name="queue"/>; a turn whose claim
    /// found nothing, or failed, is not settled, so it changes no credit.
    /// </summary>
    public void Claimed(string queue)
    {
        var rank = Array.FindIndex(_ranked, i => string.Equals(_queues[i], queue, StringComparison.Ordinal));
        if (rank < 0)
        {
            return;
        }

        long paid = 0;
        for (var r = rank; r < _ranked.Length; r++)
        {
            var i = _ranked[r];
            _credit[i] = _offered[i];
            paid += _weights[i];
        }

        _credit[_ranked[rank]] -= paid;
    }
}
