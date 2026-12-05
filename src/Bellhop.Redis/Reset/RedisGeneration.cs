using Bellhop.Redis.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Redis.Reset;

/// <summary>
/// What this node knows of its namespace's generation marker, which reveals a flush or a rollback of the server, and of
/// the reconciliation it runs after one: whether the worker runs here, the last marker value the node saw, the value it
/// reconciles and when its re-seeding last started, and whether that start recorded the layout version again; and the
/// reset it detected, until it finds the reset acknowledged.
/// </summary>
/// <remarks>
/// <para>
/// Only a worker node detects, joins and reconciles; a store without the worker only remembers the latest value it read
/// and never writes the marker. Every script that reads the marker answers with what it read and wrote (Scripts/Parts/
/// generation.lua), and <see cref="Observe"/> decides on that, in the same step for every caller: a marker the script
/// replaced is a reset, which this node alone reports; the first marker, which a node that saw none writes on an empty
/// server, is an initialisation; a flagged marker no older than the last value seen, whose reconciliation this node is
/// not running, is joined. Each of the three starts re-seeding anew, which restarts the wait.
/// </para>
/// <para>
/// The wait is timed by the server's clock: re-seeding starts at the time of the call that detected or joined, and a
/// call clears the flag once the node re-seeded and one LeaseDuration has passed since, both by its own call time.
/// </para>
/// <para>
/// Thread-safe: claims, lease renewals and heartbeats run at once, and their replies are taken in at once. Each decision
/// reads the store's state and switches it to Reconciling, or back to Ready, under this type's lock, so a reply taken in
/// just after another one started re-seeding sees the store Reconciling, and a reset taken in during the end of a
/// reconciliation either ends before it or keeps the store Reconciling.
/// </para>
/// <para>
/// A reply is also judged by what the node knew when its call was built (<see cref="RedisGenerationStamp"/>), as it can
/// cross replies taken in since: a flagged value the node finished, read by a call built before that end, is the flag the
/// end cleared, not a rollback; and a flagged value read while another call of the node that may have written it is still
/// out, one sent with an older value seen or, for the first marker, with none, is left to that call's reply, which reports
/// its own write. Replies are taken in on the thread pool in any order, so the reply of a call that ran just behind a reset
/// can come first. A reply left so is not joined; the last reply of such calls, or the next call, joins a real rollback
/// or another node's reset.
/// </para>
/// </remarks>
internal sealed class RedisGeneration
{
    private readonly Lock _gate = new();
    private readonly IReconcilingState _store;
    private readonly ILogger _logger;
    private readonly string _namespace;
    private readonly long _leaseDuration;
    private readonly long _reconcileInterval;
    private readonly TimeSpan _wait;

    // The worker calls sent and not yet taken in, by sequence, with the value each sent as seen.
    private readonly Dictionary<long, long?> _sending = [];
    private bool _worker;
    private long? _lastSeen;
    private long? _reconciling;
    private long _reseedStart;

    // Each start of re-seeding is a new epoch; a heartbeat pass re-seeds only the epoch it began in.
    private long _epoch;

    // The reset this node detected and has not yet found acknowledged: the marker value its replacement wrote.
    private long? _remembered;
    private long _reseeded = -1;

    // The latest epoch whose start recorded the layout version again; 0, the epoch before any start, needs none.
    private long _layoutRestored;
    private int _duty;

    // Bumped on every start and every end of a reconciliation; a stamp carries it.
    private long _turn;
    private long? _finished;
    private long _finishedTurn;

    // The stamps handed out.
    private long _sequence;

    /// <param name="logger">The store's logger.</param>
    /// <param name="namespaceName">The store's namespace, which the events name.</param>
    /// <param name="leaseDuration">How long the node waits after its re-seeding starts before it clears the flag.</param>
    /// <param name="reconcileInterval">How long an unflagged marker goes before a worker advances it.</param>
    /// <param name="store">The store's state, which this node's decisions switch between Ready and Reconciling.</param>
    public RedisGeneration(ILogger logger, string namespaceName, TimeSpan leaseDuration, TimeSpan reconcileInterval, IReconcilingState store)
    {
        _store = store;
        _logger = logger;
        _namespace = namespaceName;
        _wait = leaseDuration;
        _leaseDuration = RedisText.Microseconds(leaseDuration);
        _reconcileInterval = RedisText.Microseconds(reconcileInterval);
    }

    /// <summary>Whether the worker runs on this node, so its store detects resets and writes the marker.</summary>
    public bool IsWorker
    {
        get
        {
            lock (_gate)
            {
                return _worker;
            }
        }
    }

    /// <summary>The last marker value this node saw, or wrote or joined; null before it saw any.</summary>
    public long? LastSeen
    {
        get
        {
            lock (_gate)
            {
                return _lastSeen;
            }
        }
    }

    /// <summary>The value this node reconciles, or reconciled last; null before it started any reconciliation.</summary>
    public long? Reconciling
    {
        get
        {
            lock (_gate)
            {
                return _reconciling;
            }
        }
    }

    /// <summary>
    /// How many times this node started a reconciliation, by a reset, a first marker or a join; it only grows. A run
    /// that kept the count of its claim learns from a larger one that the store may have been reset since.
    /// </summary>
    public long Epoch
    {
        get
        {
            lock (_gate)
            {
                return _epoch;
            }
        }
    }

    /// <summary>
    /// The reset this node detected and has not found acknowledged since, as the marker value its replacement wrote; null
    /// when it remembers none. A reset whose reply was lost is remembered by no node.
    /// </summary>
    public long? RememberedReset
    {
        get
        {
            lock (_gate)
            {
                return _remembered;
            }
        }
    }

    /// <summary>
    /// Forgets the remembered reset, found acknowledged, when it is still <paramref name="reset"/>: a reset detected since
    /// is kept. Returns whether it forgot.
    /// </summary>
    public bool ForgetReset(long reset)
    {
        lock (_gate)
        {
            if (_remembered != reset)
            {
                return false;
            }

            _remembered = null;
            return true;
        }
    }

    /// <summary>The worker starts on this node.</summary>
    public void WorkerStarting()
    {
        lock (_gate)
        {
            _worker = true;
        }
    }

    /// <summary>A heartbeat pass begins; returns its stamp: the current epoch.</summary>
    public long ReseedPassStarting()
    {
        lock (_gate)
        {
            return _epoch;
        }
    }

    /// <summary>The pass stamped <paramref name="pass"/> re-seeded; one that began before the latest start is ignored.</summary>
    public void Reseeded(long pass)
    {
        lock (_gate)
        {
            if (pass == _epoch)
            {
                _reseeded = pass;
            }
        }
    }

    /// <summary>
    /// Stamps a call that reads the marker: what it sends as the generation part's arguments, which every such script takes
    /// last, and what its reply is judged by.
    /// </summary>
    public RedisGenerationStamp Arguments()
    {
        lock (_gate)
        {
            return new RedisGenerationStamp(++_sequence, _lastSeen, _worker, _turn);
        }
    }

    /// <summary>The call stamped <paramref name="stamp"/> is sent; it is out until <see cref="Settled"/>.</summary>
    public void Sending(RedisGenerationStamp stamp)
    {
        if (stamp.Worker)
        {
            lock (_gate)
            {
                _sending[stamp.Sequence] = stamp.Seen;
            }
        }
    }

    /// <summary>The call stamped <paramref name="stamp"/> failed, or was taken in, which <see cref="Observe"/> also marks.</summary>
    public void Settled(RedisGenerationStamp stamp)
    {
        if (stamp.Worker)
        {
            lock (_gate)
            {
                _sending.Remove(stamp.Sequence);
            }
        }
    }

    /// <summary>
    /// Takes in what a script read of the marker, at the call's time <paramref name="now"/>; logs a reset, a first marker or
    /// a join, and makes a Ready store Reconciling for it.
    /// </summary>
    /// <param name="read">What the script read and wrote.</param>
    /// <param name="now">The call's time, in microseconds by the server's clock.</param>
    /// <param name="stamp">The call's stamp, from <see cref="Arguments"/>.</param>
    /// <returns>Whether this node started re-seeding.</returns>
    public bool Observe(RedisGenerationRead read, long now, RedisGenerationStamp stamp)
    {
        long? lastSeen;
        lock (_gate)
        {
            _sending.Remove(stamp.Sequence);
            lastSeen = _lastSeen;
            var storeReconciling = _store.State == RedisStoreState.Reconciling;
            if (read.Initialised)
            {
                Start(0, now);
            }
            else if (read.Marker is not { } marker)
            {
                return false;
            }
            else if (read.Reset)
            {
                Start(marker, now);
                if (_remembered is not { } remembered || marker > remembered)
                {
                    _remembered = marker;
                }
            }

            // A flagged value older than the last seen comes from a reply that crossed a newer one; a worker's script
            // replaces a really older marker itself.
            else if (_worker && read.Flagged && marker >= (lastSeen ?? marker) && !(storeReconciling && _reconciling == marker) && !Crossed(marker, stamp))
            {
                Start(marker, now);
            }
            else
            {
                if (lastSeen is not { } seen || marker > seen)
                {
                    _lastSeen = marker;
                }

                return false;
            }

            // A store that is Connecting stays so: the reply of a call after its check reads the flag again.
            _store.EnterReconciling();
        }

        // Logged once the node's memory is right, so a logger that throws leaves no reset undecided.
        if (read.Initialised)
        {
            RedisLog.StoreInitialised(_logger, _namespace, _wait);
        }
        else if (read.Reset)
        {
            // The value the script judged by, which replies taken in since may have moved on.
            RedisLog.StoreWasReset(_logger, _namespace, stamp.Seen ?? 0, read.Marker!.Value, _wait);
            RedisLog.StoreResetStateLost(_logger, _namespace, RedisText.Time(read.Marker.Value));
        }
        else
        {
            RedisLog.StoreReconciliationJoined(_logger, _namespace, read.Marker!.Value, _wait);
        }

        return true;
    }

    /// <summary>
    /// The value to clear and its epoch, once the worker re-seeded for the current start and LeaseDuration has passed
    /// since it; null otherwise. The store calls it only while Reconciling.
    /// </summary>
    public (long Value, long Epoch)? ClearDue(long now)
    {
        lock (_gate)
        {
            return _worker && _reconciling is { } value && _reseeded == _epoch && now - _reseedStart >= _leaseDuration
                ? (value, _epoch)
                : null;
        }
    }

    /// <summary>
    /// Ends the reconciliation the clear of <paramref name="epoch"/> was for, once the clear ran: when it is still the
    /// latest, the Reconciling store becomes Ready and StoreReconciled is logged. A reset or a join taken in since, the
    /// clear's own read's included, started another, which keeps the store Reconciling.
    /// </summary>
    /// <returns>Whether the store became Ready.</returns>
    public bool Finish(long epoch)
    {
        long value;
        lock (_gate)
        {
            if (_epoch != epoch || _reconciling is not { } reconciled)
            {
                return false;
            }

            // Finished even when the store is Connecting: the clear ran, and a reply that crosses it is judged so.
            value = reconciled;
            _finished = value;
            _finishedTurn = ++_turn;
            if (!_store.LeaveReconciling())
            {
                return false;
            }
        }

        RedisLog.StoreReconciled(_logger, _namespace, value);
        return true;
    }

    /// <summary>
    /// The value to advance from, once RecurringReconcileInterval has passed since the last value the worker saw; null
    /// otherwise. The store calls it only while Ready.
    /// </summary>
    public long? AdvanceDue(long now)
    {
        lock (_gate)
        {
            return _worker && _lastSeen is { } seen && now - seen >= _reconcileInterval ? seen : null;
        }
    }

    /// <summary>
    /// The epoch whose reconciliation still has to record the layout version again, as a reset may have erased it; null
    /// on a node that started none, or once the current one's restore succeeded. Calls that ask before it succeeded may
    /// each run it: the restore writes only a missing version.
    /// </summary>
    public long? LayoutRestoreDue()
    {
        lock (_gate)
        {
            return _worker && _epoch > _layoutRestored ? _epoch : null;
        }
    }

    /// <summary>The restore for <paramref name="epoch"/> succeeded; a later epoch stays due.</summary>
    public void LayoutRestored(long epoch)
    {
        lock (_gate)
        {
            _layoutRestored = Math.Max(_layoutRestored, epoch);
        }
    }

    /// <summary>Starts a duty's turn; false while another call runs one, which then does the work.</summary>
    public bool TryBeginDuty() => Interlocked.CompareExchange(ref _duty, 1, 0) == 0;

    /// <summary>Ends the turn <see cref="TryBeginDuty"/> started.</summary>
    public void EndDuty() => Volatile.Write(ref _duty, 0);

    /// <summary>Starts re-seeding for <paramref name="value"/> at <paramref name="now"/>; under the lock.</summary>
    private void Start(long value, long now)
    {
        _lastSeen = value;
        _reconciling = value;
        _reseedStart = now;
        _epoch++;
        _turn++;
    }

    /// <summary>
    /// Whether a flagged <paramref name="marker"/> may come from a reply that crossed another: it is the value this node
    /// finished, read by a call stamped before that end; or another call of this node that may have written it is still
    /// out. Under the lock.
    /// </summary>
    private bool Crossed(long marker, RedisGenerationStamp stamp)
    {
        if (marker == _finished && stamp.Turn < _finishedTurn)
        {
            return true;
        }

        // A worker's script writes the first marker, 0, when it saw none, and replaces a marker with a value above the
        // one it saw; once this reply moved the last value seen to the marker, calls stamped after it wait for nothing.
        foreach (var seen in _sending.Values)
        {
            if (seen is { } value ? value < marker : marker == 0)
            {
                return true;
            }
        }

        return false;
    }
}
