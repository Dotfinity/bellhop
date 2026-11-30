using System.Collections.Concurrent;

namespace Bellhop.Tests.TestSupport;

/// <summary>The headers of the request an application is handling now, as the test sets them; or a reader that fails.</summary>
public sealed class FakeRequestHeaders : IRequestHeaders
{
    private readonly ConcurrentQueue<string> _reads = new();

    public ConcurrentDictionary<string, string?> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Exception? Failure { get; set; }

    /// <summary>The names asked for, in order.</summary>
    public IReadOnlyList<string> Reads => [.. _reads];

    public string? GetValue(string name)
    {
        _reads.Enqueue(name);
        if (Failure is { } failure)
        {
            throw failure;
        }

        return Headers.GetValueOrDefault(name);
    }
}
