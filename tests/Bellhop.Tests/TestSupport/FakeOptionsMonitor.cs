using Microsoft.Extensions.Options;

namespace Bellhop.Tests.TestSupport;

/// <summary>An options monitor whose value the test sets; <see cref="Set"/> tells every listener, as a reload does.</summary>
internal sealed class FakeOptionsMonitor<TOptions>(TOptions value) : IOptionsMonitor<TOptions>
    where TOptions : class
{
    private readonly List<Action<TOptions, string?>> _listeners = [];
    private TOptions _value = value;

    public TOptions CurrentValue => Volatile.Read(ref _value);

    /// <summary>How many listeners are subscribed now.</summary>
    public int Listeners
    {
        get
        {
            lock (_listeners)
            {
                return _listeners.Count;
            }
        }
    }

    public TOptions Get(string? name) => CurrentValue;

    public IDisposable OnChange(Action<TOptions, string?> listener)
    {
        lock (_listeners)
        {
            _listeners.Add(listener);
        }

        return new Subscription(this, listener);
    }

    public void Set(TOptions value)
    {
        Volatile.Write(ref _value, value);
        Action<TOptions, string?>[] listeners;
        lock (_listeners)
        {
            listeners = [.. _listeners];
        }

        foreach (var listener in listeners)
        {
            listener(value, Options.DefaultName);
        }
    }

    private sealed class Subscription(FakeOptionsMonitor<TOptions> monitor, Action<TOptions, string?> listener) : IDisposable
    {
        public void Dispose()
        {
            lock (monitor._listeners)
            {
                monitor._listeners.Remove(listener);
            }
        }
    }
}
