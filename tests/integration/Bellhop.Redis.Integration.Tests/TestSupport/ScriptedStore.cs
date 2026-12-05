using System.Collections.Concurrent;
using System.Reflection;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// A store, as Redis notifications wrap one, whose answers the test scripts: a member given an answer returns it once
/// without reaching the inner store, the wait for work is the test's when it sets one, and every other call goes to the
/// inner store. It records the name of every member called, in order.
/// </summary>
/// <remarks>A <see cref="DispatchProxy"/>, so every member of the store is covered, those added later included.</remarks>
#pragma warning disable CA1852 // DispatchProxy derives the proxy type from it at run time.
internal class ScriptedStore : DispatchProxy
#pragma warning restore CA1852
{
    private readonly ConcurrentDictionary<string, object?> _answers = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _calls = new();
    private IJobStore _inner = null!;

    /// <summary>The store's member names, called so far, in order.</summary>
    public IReadOnlyList<string> Calls => [.. _calls];

    /// <summary>Ends the waits for work in place of the inner store's; the inner store's when null.</summary>
    public Func<CancellationToken, Task>? WaitForWork { get; set; }

    /// <summary>Scripts the inner store <paramref name="inner"/>; returns the store and its script.</summary>
    public static (IJobStore Store, ScriptedStore Script) Over(IJobStore inner)
    {
        var proxy = Create<IJobStore, ScriptedStore>();
        var script = (ScriptedStore)(object)proxy;
        script._inner = inner;
        return (proxy, script);
    }

    /// <summary>The next call of <paramref name="member"/> returns <paramref name="result"/> without reaching the inner store.</summary>
    public void Answer(string member, object? result) => _answers[member] = result;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var method = targetMethod!;
        _calls.Enqueue(method.Name);
        if (method.Name == nameof(IJobStore.WaitForWorkAsync) && WaitForWork is { } wait)
        {
            return wait((CancellationToken)args![0]!);
        }

        if (_answers.TryRemove(method.Name, out var answer))
        {
            return method.ReturnType == typeof(Task)
                ? Task.CompletedTask
                : typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(method.ReturnType.GetGenericArguments()[0]).Invoke(null, [answer]);
        }

        return HookedMultiplexer.Forward(_inner, method, args);
    }
}
