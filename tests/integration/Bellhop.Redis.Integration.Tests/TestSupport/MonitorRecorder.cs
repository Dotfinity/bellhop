using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// Records every command the server receives, from every client, in the order the server ran them: a connection of its
/// own, on a raw socket, that sends AUTH and MONITOR and then reads MONITOR's lines until it is disposed.
/// </summary>
/// <remarks>
/// Lines arrive a little after the commands ran; <see cref="RedisServer.SyncAsync"/> sends a marker and waits for it, so
/// every command that completed before the call is recorded by the time it returns. Lines are numbered from the start of
/// the recording; those no open scope reads any more are dropped (<see cref="TrimBefore"/>), so the recording of a whole
/// run never grows past what its open tests sent.
/// </remarks>
internal sealed class MonitorRecorder : IAsyncDisposable
{
    private readonly TcpClient _client;
    private readonly Stream _stream;
    private readonly List<MonitorLine> _lines = [];
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private Task _reading = Task.CompletedTask;
    private Exception? _failure;
    private int _trimmed;

    private MonitorRecorder(TcpClient client, Stream stream)
    {
        _client = client;
        _stream = stream;
    }

    /// <summary>How many lines it has recorded.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _trimmed + _lines.Count;
            }
        }
    }

    /// <summary>Connects, authenticates when a password is given, and starts MONITOR.</summary>
    public static Task<MonitorRecorder> StartAsync(string host, int port, string? password, CancellationToken ct) =>
        StartAsync(host, port, user: null, password, tls: null, ct);

    /// <summary>
    /// Connects, over TLS when <paramref name="tls"/> is given, authenticates as <paramref name="user"/> (the default user
    /// when null) when a password is given, and starts MONITOR.
    /// </summary>
    /// <param name="tls">The name the server's certificate must carry and the check of the certificate; null for no TLS.</param>
    public static async Task<MonitorRecorder> StartAsync(
        string host, int port, string? user, string? password, (string Host, RemoteCertificateValidationCallback? Validation)? tls, CancellationToken ct)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(host, port, ct);
            Stream stream = client.GetStream();
            if (tls is { } secure)
            {
                var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                stream = ssl;
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = secure.Host, RemoteCertificateValidationCallback = secure.Validation }, ct);
            }

            var recorder = new MonitorRecorder(client, stream);
            var reader = new StreamReader(stream, Encoding.Latin1, detectEncodingFromByteOrderMarks: false, bufferSize: 1 << 16);
            if (password is not null)
            {
                await SendAsync(stream, ct, user is null ? ["AUTH", password] : ["AUTH", user, password]);
                await ExpectOkAsync(reader, "AUTH", ct);
            }

            await SendAsync(stream, ct, "MONITOR");
            await ExpectOkAsync(reader, "MONITOR", ct);
            recorder._reading = Task.Run(() => recorder.ReadAsync(reader), CancellationToken.None);
            return recorder;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>The lines recorded from <paramref name="start"/> up to, not including, <paramref name="end"/>.</summary>
    /// <exception cref="InvalidOperationException">
    /// The recorder stopped reading, so the recording is not whole, or the lines were already dropped.
    /// </exception>
    public IReadOnlyList<MonitorLine> Range(int start, int end)
    {
        lock (_gate)
        {
            if (_failure is not null)
            {
                throw new InvalidOperationException("The MONITOR recorder stopped reading, so the recording is not whole.", _failure);
            }

            if (start < _trimmed)
            {
                throw new InvalidOperationException($"The lines from {start} were dropped; the recording keeps them from {_trimmed}.");
            }

            var from = start - _trimmed;
            return _lines.GetRange(from, Math.Clamp(end - start, 0, _lines.Count - from));
        }
    }

    /// <summary>Drops the lines before <paramref name="index"/>, which no reader needs any more.</summary>
    public void TrimBefore(int index)
    {
        lock (_gate)
        {
            var drop = Math.Clamp(index - _trimmed, 0, _lines.Count);
            _lines.RemoveRange(0, drop);
            _trimmed += drop;
        }
    }

    /// <summary>Waits until a line from <paramref name="from"/> on matches, and returns the index after it.</summary>
    /// <exception cref="TimeoutException">No such line was recorded within 30 seconds.</exception>
    public async Task<int> WaitForAsync(Func<MonitorLine, bool> match, int from, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        var next = from;
        while (true)
        {
            lock (_gate)
            {
                if (_failure is not null)
                {
                    throw new InvalidOperationException("The MONITOR recorder stopped reading.", _failure);
                }

                for (next = Math.Max(next, _trimmed); next < _trimmed + _lines.Count; next++)
                {
                    if (match(_lines[next - _trimmed]))
                    {
                        return next + 1;
                    }
                }
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("MONITOR did not report the awaited command within 30 seconds.");
            }

            await Task.Delay(2, ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _stream.DisposeAsync();
        _client.Dispose();
        try
        {
            await _reading;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or SocketException)
        {
        }

        _stop.Dispose();
    }

    private async Task ReadAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync(_stop.Token) is { } line)
            {
                if (MonitorLine.Parse(line) is { } parsed)
                {
                    lock (_gate)
                    {
                        _lines.Add(parsed);
                    }
                }
            }

            if (!_stop.IsCancellationRequested)
            {
                throw new IOException("The server closed the MONITOR connection.");
            }
        }
        catch (Exception exception) when (!_stop.IsCancellationRequested)
        {
            lock (_gate)
            {
                _failure = exception;
            }
        }
    }

    private static async Task SendAsync(Stream stream, CancellationToken ct, params string[] arguments)
    {
        var command = new StringBuilder();
        command.Append('*').Append(arguments.Length).Append("\r\n");
        foreach (var argument in arguments)
        {
            command.Append('$').Append(Encoding.UTF8.GetByteCount(argument)).Append("\r\n").Append(argument).Append("\r\n");
        }

        await stream.WriteAsync(Encoding.UTF8.GetBytes(command.ToString()), ct);
    }

    private static async Task ExpectOkAsync(StreamReader reader, string command, CancellationToken ct)
    {
        var reply = await reader.ReadLineAsync(ct);
        if (reply != "+OK")
        {
            throw new InvalidOperationException($"The server answered {command} with \"{reply}\" rather than OK.");
        }
    }
}
