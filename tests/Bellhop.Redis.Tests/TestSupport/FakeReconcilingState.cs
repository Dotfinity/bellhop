using Bellhop.Redis.Reset;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// A store's state for <see cref="RedisGeneration"/> without a server: Ready until a decision switches it, set by the
/// test at will, with a hook that runs inside each switch, under the generation's lock, to interleave another caller.
/// </summary>
internal sealed class FakeReconcilingState : IReconcilingState
{
    private readonly Lock _gate = new();
    private RedisStoreState _state = RedisStoreState.Ready;

    public RedisStoreState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }

        set
        {
            lock (_gate)
            {
                _state = value;
            }
        }
    }

    /// <summary>Runs inside every switch, before the state changes: the caller holds the generation's lock then.</summary>
    public Action? Switching { get; set; }

    public bool EnterReconciling() => Switch(RedisStoreState.Ready, RedisStoreState.Reconciling);

    public bool LeaveReconciling() => Switch(RedisStoreState.Reconciling, RedisStoreState.Ready);

    private bool Switch(RedisStoreState from, RedisStoreState to)
    {
        Switching?.Invoke();
        lock (_gate)
        {
            if (_state != from)
            {
                return false;
            }

            _state = to;
            return true;
        }
    }
}
