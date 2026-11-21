using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A minimal HTTP/1.1 server on the loopback addresses, IPv4 and IPv6 on one port, so <c>127.0.0.1</c> and
/// <c>localhost</c> are two host names of the same server. It answers each request as the test scripts and records
/// what arrived; nothing leaves the machine.
/// </summary>
internal sealed class LocalHttpServer : IAsyncDisposable
{
    private readonly List<TcpListener> _listeners;
    private readonly Func<Stream, CancellationToken, Task>? _raw;
    private readonly Func<ServerExchange, Task>? _serve;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<Task> _work = new();
    private long _bodyBytes;
    private int _connections;
    private int _closedByClient;

    private LocalHttpServer(List<TcpListener> listeners, Func<ServerExchange, Task>? serve, Func<Stream, CancellationToken, Task>? raw)
    {
        _listeners = listeners;
        _serve = serve;
        _raw = raw;
        Port = ((IPEndPoint)listeners[0].LocalEndpoint).Port;
        foreach (var listener in listeners)
        {
            _work.Enqueue(Task.Run(() => AcceptAsync(listener)));
        }
    }

    public int Port { get; }

    /// <summary>The requests read, in the order they arrived.</summary>
    public ConcurrentQueue<ServerRequest> Requests { get; } = new();

    /// <summary>The body bytes the server has written, in every response.</summary>
    public long BodyBytesWritten => Interlocked.Read(ref _bodyBytes);

    /// <summary>How many connections were accepted.</summary>
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>How many held exchanges the client ended by closing its connection.</summary>
    public int ClosedByClient => Volatile.Read(ref _closedByClient);

    /// <summary>Starts a server that answers each request with <paramref name="serve"/>.</summary>
    public static LocalHttpServer Start(Func<ServerExchange, Task> serve) => new(Listen(), serve, null);

    /// <summary>Starts a server that hands each connection's raw stream to <paramref name="raw"/>, before any HTTP.</summary>
    public static LocalHttpServer StartRaw(Func<Stream, CancellationToken, Task> raw) => new(Listen(), null, raw);

    /// <summary>A port nothing listens on, so a connection to it is refused.</summary>
    public static int ClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public Uri Url(string pathAndQuery = "/", string host = "127.0.0.1", string scheme = "http") =>
        new(string.Create(CultureInfo.InvariantCulture, $"{scheme}://{host}:{Port}{pathAndQuery}"));

    internal void AddBodyBytes(long count) => Interlocked.Add(ref _bodyBytes, count);

    internal void ClientClosed() => Interlocked.Increment(ref _closedByClient);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        foreach (var listener in _listeners)
        {
            listener.Stop();
        }

        while (_work.TryDequeue(out var task))
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
        }

        _stop.Dispose();
    }

    private static List<TcpListener> Listen()
    {
        for (var tries = 0; ; tries++)
        {
            var v4 = new TcpListener(IPAddress.Loopback, 0);
            v4.Start();
            if (!Socket.OSSupportsIPv6)
            {
                return [v4];
            }

            // localhost resolves to ::1 first on most machines; without a listener there the client waits for a refusal.
            var v6 = new TcpListener(IPAddress.IPv6Loopback, ((IPEndPoint)v4.LocalEndpoint).Port);
            try
            {
                v6.Start();
                return [v4, v6];
            }
            catch (SocketException) when (tries < 20)
            {
                v4.Stop();
            }
        }
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            Interlocked.Increment(ref _connections);
            _work.Enqueue(Task.Run(() => ServeAsync(client)));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            try
            {
                if (_raw is not null)
                {
                    await _raw(stream, _stop.Token);
                    return;
                }

                var request = await ReadRequestAsync(stream, _stop.Token);
                if (request is null)
                {
                    return;
                }

                int number;
                lock (Requests)
                {
                    number = Requests.Count;
                    Requests.Enqueue(request);
                }

                await _serve!(new ServerExchange(request, number, stream, this, _stop.Token));
                await stream.FlushAsync(_stop.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
                // The client went away, or the server is stopping.
            }
        }
    }

    private static async Task<ServerRequest?> ReadRequestAsync(Stream stream, CancellationToken ct)
    {
        var head = new List<byte>();
        var one = new byte[1];
        while (head.Count < 4 || !(head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n'))
        {
            if (await stream.ReadAsync(one, ct) == 0)
            {
                return null;
            }

            head.Add(one[0]);
        }

        var lines = Encoding.ASCII.GetString([.. head]).Split("\r\n");
        var start = lines[0].Split(' ');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1).Where(l => l.Length > 0))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            var name = line[..colon];
            var value = line[(colon + 1)..].Trim();
            headers[name] = headers.TryGetValue(name, out var earlier) ? $"{earlier}, {value}" : value;
        }

        var body = Array.Empty<byte>();
        if (headers.TryGetValue("Content-Length", out var length) && int.Parse(length, CultureInfo.InvariantCulture) is > 0 and var size)
        {
            body = new byte[size];
            await stream.ReadExactlyAsync(body, ct);
        }

        return new ServerRequest(start[0], start[1], headers, Encoding.UTF8.GetString(body));
    }
}
