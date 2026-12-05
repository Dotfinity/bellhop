namespace Bellhop.RedisNotifications.Tests.TestSupport;

/// <summary>
/// What a Redis server's MONITOR recorded from now on, each line with its client's name. Disposing it lets the server
/// drop the lines no other recording needs.
/// </summary>
internal sealed class RedisRecording : IDisposable
{
    private readonly RedisServer _server;
    private int _start;

    public RedisRecording(RedisServer server)
    {
        _server = server;
        _start = server.OpenScope();
    }

    /// <summary>Every line recorded so far, the commands that completed before the call included.</summary>
    public async Task<IReadOnlyList<AttributedLine>> LinesAsync()
    {
        var end = await _server.SyncAsync();
        return RecordingChecks.Attribute(_server.Recorder.Range(_start, end));
    }

    /// <summary>
    /// Every line the recorder has so far, without waiting for the commands in flight: for a server that was just
    /// stopped, whose recorder ended with it, all it will ever have.
    /// </summary>
    public IReadOnlyList<AttributedLine> RecordedSoFar() => RecordingChecks.Attribute(_server.Recorder.Range(_start, _server.Recorder.Count));

    /// <summary>
    /// The server came back from a stop or a restart with a new recorder: what is read from now on starts there, and what
    /// was recorded before is no longer read.
    /// </summary>
    public void Restarted() => _start = _server.ReopenScope(_start);

    public void Dispose() => _server.CloseScope(_start);
}
