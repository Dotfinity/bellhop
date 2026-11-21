using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Bellhop.Http;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// Name resolution under the test's control: each host answers with the addresses set for it, call by call, and a host
/// with none set does not resolve. Every call is recorded.
/// </summary>
internal sealed class FakeHostResolver : IHostResolver
{
    private readonly ConcurrentDictionary<string, Func<int, IPAddress[]>> _answers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);

    /// <summary>The hosts asked for, in order.</summary>
    public ConcurrentQueue<string> Asked { get; } = new();

    /// <summary>The host resolves to the addresses at every call.</summary>
    public FakeHostResolver Answer(string host, params string[] addresses) => AnswerInTurn(host, addresses);

    /// <summary>The host's n-th call gets the n-th answer, and every later call the last.</summary>
    public FakeHostResolver AnswerInTurn(string host, params string[][] answers)
    {
        _answers[host] = call => [.. answers[Math.Min(call, answers.Length - 1)].Select(IPAddress.Parse)];
        return this;
    }

    /// <summary>The host's resolution fails with the socket error.</summary>
    public FakeHostResolver Fail(string host, SocketError error = SocketError.HostNotFound)
    {
        _answers[host] = _ => throw new SocketException((int)error);
        return this;
    }

    public int CallsFor(string host) => _calls.GetValueOrDefault(host);

    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Asked.Enqueue(host);
        var call = _calls.AddOrUpdate(host, 1, (_, n) => n + 1) - 1;
        return _answers.TryGetValue(host, out var answer)
            ? Task.FromResult(answer(call))
            : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
    }
}
