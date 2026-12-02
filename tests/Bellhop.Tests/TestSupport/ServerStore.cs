using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A store on a server it checks (<see cref="IServerStore"/>), over an <see cref="ObservedStore"/> whose controls still
/// apply: the test sets the server it describes, what each health-check run reads, and a refusal its migration throws,
/// and sees when the node told it that it runs.
/// </summary>
internal sealed class ServerStore(ObservedStore inner) : ForwardingJobStore(inner), IServerStore
{
    private readonly Lock _gate = new();
    private StoreServerReading _reading = new(new Dictionary<string, object>(StringComparer.Ordinal), null);
    private Exception? _readingFailure;
    private Exception? _migrateFailure;
    private int _readings;
    private int _nodeRunningCalls;

    /// <summary>The store it passes calls to, whose schema failures, clock failures and counts the test controls.</summary>
    public ObservedStore Observed => inner;

    /// <summary>What <see cref="DescribeServer"/> gives; null, as before a store checked its server, by default.</summary>
    public string? Described { get; set; }

    /// <summary>What every health-check run reads; no data and no reason by default.</summary>
    public StoreServerReading Reading
    {
        get
        {
            lock (_gate)
            {
                return _reading;
            }
        }

        set
        {
            lock (_gate)
            {
                _reading = value;
            }
        }
    }

    /// <summary>Thrown by <see cref="ReadServerAsync"/> instead of a reading; null lets it read again.</summary>
    public Exception? ReadingFailure
    {
        get => Volatile.Read(ref _readingFailure);
        set => Volatile.Write(ref _readingFailure, value);
    }

    /// <summary>Thrown by MigrateAsync before it reaches the inner store; null lets it through.</summary>
    public Exception? MigrateFailure
    {
        get => Volatile.Read(ref _migrateFailure);
        set => Volatile.Write(ref _migrateFailure, value);
    }

    /// <summary>The health-check runs that read the server, failed ones included.</summary>
    public int Readings => Volatile.Read(ref _readings);

    /// <summary>How many times the node called <see cref="NodeRunning"/>.</summary>
    public int NodeRunningCalls => Volatile.Read(ref _nodeRunningCalls);

    /// <summary>Run inside <see cref="NodeRunning"/>, so a test can see what the node had done when it called it.</summary>
    public Action? OnNodeRunning { get; set; }

    public string? DescribeServer() => Described;

    public Task<StoreServerReading> ReadServerAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _readings);
        return ReadingFailure is { } failure ? Task.FromException<StoreServerReading>(failure) : Task.FromResult(Reading);
    }

    public void NodeRunning()
    {
        Interlocked.Increment(ref _nodeRunningCalls);
        OnNodeRunning?.Invoke();
    }

    public override Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct) =>
        MigrateFailure is { } failure ? Task.FromException<IReadOnlyList<SchemaMigration>>(failure) : base.MigrateAsync(ct);
}
