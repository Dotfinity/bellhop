namespace Bellhop.MeasuredNode;

/// <summary>How many held jobs' handlers are running now.</summary>
public sealed class HeldJobs
{
    private int _running;

    public int Running => Volatile.Read(ref _running);

    public void Enter() => Interlocked.Increment(ref _running);

    public void Leave() => Interlocked.Decrement(ref _running);
}
