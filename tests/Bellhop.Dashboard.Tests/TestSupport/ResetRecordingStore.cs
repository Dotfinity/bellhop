using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// Passes every store call to the store it wraps and records store resets as <see cref="IResetRecordingStore"/> says:
/// one record, which a later reset replaces unacknowledged, and an acknowledgement that names the reset it is for, by
/// the wrapped store's clock. <see cref="Decorate"/> puts it around a node's store, so the dashboard's store reset can
/// be tested over the in-memory store.
/// </summary>
internal sealed class ResetRecordingStore(IJobStore inner) : ForwardingJobStore(inner), IResetRecordingStore
{
    private readonly Lock _gate = new();
    private StoreReset? _reset;
    private int _acknowledgeCalls;

    /// <summary>The record as it stands; null when none is recorded.</summary>
    public StoreReset? Reset
    {
        get
        {
            lock (_gate)
            {
                return _reset;
            }
        }
    }

    /// <summary>The acknowledgements that reached this store, refused ones included.</summary>
    public int AcknowledgeCalls => Volatile.Read(ref _acknowledgeCalls);

    /// <summary>When set, both reset calls throw it, before the record is read or changed.</summary>
    public Exception? Failure { get; set; }

    /// <summary>Applied to what an acknowledgement answers, such as an outcome a newer store might give.</summary>
    public Func<StoreResetAcknowledgement, StoreResetAcknowledgement>? ChangeAcknowledgement { get; set; }

    /// <summary>Wraps the node's store in one, so the node and the dashboard use it.</summary>
    public static BellhopBuilder Decorate(BellhopBuilder bellhop) =>
        bellhop.DecorateStore((_, store, _) => new ResetRecordingStore(store), "a store that records resets");

    /// <summary>The store of <paramref name="app"/>'s node, which <see cref="Decorate"/> must have wrapped.</summary>
    public static ResetRecordingStore Of(TestApp app) => Of(app.App.Services);

    /// <summary>The store of the node in <paramref name="services"/>, which <see cref="Decorate"/> must have wrapped.</summary>
    public static ResetRecordingStore Of(IServiceProvider services) =>
        services.GetRequiredService<IJobStore>() as ResetRecordingStore
        ?? throw new InvalidOperationException($"The node's store records no resets; register it with {nameof(ResetRecordingStore)}.{nameof(Decorate)}.");

    /// <summary>Records a reset detected at <paramref name="resetAt"/> as unacknowledged, replacing the record, as a node detecting one does.</summary>
    public void Record(DateTimeOffset resetAt)
    {
        lock (_gate)
        {
            _reset = new StoreReset(resetAt, Acknowledged: false, AcknowledgedAt: null);
        }
    }

    public Task<StoreReset?> ReadResetAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Failure is { } failure ? Task.FromException<StoreReset?>(failure) : Task.FromResult(Reset);
    }

    public async Task<StoreResetAcknowledgement> AcknowledgeResetAsync(DateTimeOffset resetAt, CancellationToken ct)
    {
        Interlocked.Increment(ref _acknowledgeCalls);
        ct.ThrowIfCancellationRequested();
        if (Failure is { } failure)
        {
            throw failure;
        }

        var now = await Inner.GetUtcNowAsync(ct);
        StoreResetAcknowledgement answer;
        lock (_gate)
        {
            answer = _reset switch
            {
                null => new(StoreResetAcknowledgementOutcome.NoneRecorded, null),
                { } recorded when recorded.ResetAt != resetAt => new(StoreResetAcknowledgementOutcome.AnotherRecorded, recorded),
                { Acknowledged: true } recorded => new(StoreResetAcknowledgementOutcome.AlreadyAcknowledged, recorded),
                { } recorded => new(
                    StoreResetAcknowledgementOutcome.Acknowledged,
                    _reset = recorded with { Acknowledged = true, AcknowledgedAt = now }),
            };
        }

        return ChangeAcknowledgement?.Invoke(answer) ?? answer;
    }
}
