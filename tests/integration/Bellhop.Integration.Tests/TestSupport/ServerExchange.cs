using System.Globalization;
using System.Text;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// One request on <see cref="LocalHttpServer"/> and the ways to answer it. Every answer closes the connection after
/// it, so each request arrives on a connection of its own.
/// </summary>
internal sealed class ServerExchange
{
    private const int _chunk = 64 * 1024;

    private readonly Stream _stream;
    private readonly LocalHttpServer _server;
    private readonly CancellationToken _stopping;

    internal ServerExchange(ServerRequest request, int number, Stream stream, LocalHttpServer server, CancellationToken stopping)
    {
        Request = request;
        Number = number;
        _stream = stream;
        _server = server;
        _stopping = stopping;
    }

    public ServerRequest Request { get; }

    /// <summary>How many requests the server read before this one.</summary>
    public int Number { get; }

    /// <summary>Answers with the status, a UTF-8 body of known length and the headers.</summary>
    public async Task RespondAsync(int status, string body = "", params (string Name, string Value)[] headers)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        await WriteHeadAsync(status, [.. headers, ("Content-Length", bytes.Length.ToString(CultureInfo.InvariantCulture))]);
        await _stream.WriteAsync(bytes, _stopping);
        _server.AddBodyBytes(bytes.Length);
    }

    /// <summary>A redirect to <paramref name="location"/>.</summary>
    public Task RedirectAsync(int status, string location) => RespondAsync(status, "", ("Location", location));

    /// <summary>
    /// Answers 200 with a body of up to <paramref name="total"/> bytes of 'a' and no length, ended by closing the
    /// connection, written a chunk at a time until the client stops reading; the server counts what it wrote.
    /// </summary>
    public async Task StreamAsync(long total)
    {
        await WriteHeadAsync(200, ("Content-Type", "text/plain"));
        var chunk = Encoding.ASCII.GetBytes(new string('a', _chunk));
        try
        {
            for (long written = 0; written < total; written += _chunk)
            {
                var size = (int)Math.Min(_chunk, total - written);
                await _stream.WriteAsync(chunk.AsMemory(0, size), _stopping);
                _server.AddBodyBytes(size);
            }
        }
        catch (IOException)
        {
            // The client closed the connection: it read all it wanted.
        }
    }

    /// <summary>Sends nothing until the client closes the connection or the server stops; true when the client closed it.</summary>
    public async Task<bool> HoldAsync()
    {
        var buffer = new byte[256];
        try
        {
            while (await _stream.ReadAsync(buffer, _stopping) > 0)
            {
            }

            _server.ClientClosed();
            return true;
        }
        catch (IOException)
        {
            _server.ClientClosed();
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Waits <paramref name="delay"/> in real time, then answers.</summary>
    public async Task RespondLaterAsync(TimeSpan delay, int status, string body = "")
    {
        await Task.Delay(delay, _stopping);
        await RespondAsync(status, body);
    }

    private async Task WriteHeadAsync(int status, params (string Name, string Value)[] headers)
    {
        var head = new StringBuilder().Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {status} Status\r\n");
        foreach (var (name, value) in headers)
        {
            head.Append(CultureInfo.InvariantCulture, $"{name}: {value}\r\n");
        }

        head.Append("Connection: close\r\n\r\n");
        await _stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), _stopping);
    }
}
