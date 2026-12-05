namespace Bellhop.Tests.TestSupport;

/// <summary>
/// An application's correlation-id source whose answer the test sets: <see cref="Value"/>, or a new value from
/// <see cref="Next"/> on every read, or <see cref="Failure"/> thrown. It counts its reads.
/// </summary>
public sealed class FakeCorrelationIdAccessor : ICorrelationIdAccessor
{
    private int _reads;

    public string? Value { get; set; }

    /// <summary>When set, each read answers what it returns for the read's number, from 1, instead of <see cref="Value"/>.</summary>
    public Func<int, string?>? Next { get; set; }

    public Exception? Failure { get; set; }

    public int Reads => Volatile.Read(ref _reads);

    public string? CorrelationId
    {
        get
        {
            var read = Interlocked.Increment(ref _reads);
            if (Failure is { } failure)
            {
                throw failure;
            }

            return Next is { } next ? next(read) : Value;
        }
    }
}
