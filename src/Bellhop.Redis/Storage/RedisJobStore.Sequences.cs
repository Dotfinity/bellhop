namespace Bellhop.Redis.Storage;

// Where a namespace's job and occurrence counters start once a reset erased them, so a new id never repeats one given
// before the reset, which a run that survived it may still hold.
internal sealed partial class RedisJobStore
{
    // The highest job sequence number this store has read or given.
    private long _sequenceFloor;

    /// <summary>
    /// The number a missing job or occurrence counter starts from at a call of time <paramref name="now"/>: the call's
    /// time in microseconds, which no counter of the namespace reaches before that time unless it gave more than one
    /// number per microsecond, or more when this store has seen a higher job sequence number or generation marker, as
    /// after a second reset soon after the first or a failover to a server whose clock is behind.
    /// </summary>
    /// <remarks>
    /// The server's time in microseconds stays below <see cref="RedisJobIds.MaxSequence"/> (2^53) until the year 2255,
    /// and ids keep their 19 digits, so their ordinal order is still their order of creation.
    /// </remarks>
    private long SequenceStart(long now) =>
        Math.Max(Math.Max(now, Volatile.Read(ref _sequenceFloor) + 1), _generation.LastSeen ?? 0);

    /// <summary>Takes in a job sequence number this store read or gave; returns it.</summary>
    private long NoteSequence(long sequence)
    {
        var floor = Volatile.Read(ref _sequenceFloor);
        while (sequence > floor)
        {
            var seen = Interlocked.CompareExchange(ref _sequenceFloor, sequence, floor);
            if (seen == floor)
            {
                break;
            }

            floor = seen;
        }

        return sequence;
    }
}
