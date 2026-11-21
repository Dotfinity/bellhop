using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests;

/// <summary>
/// An open <c>GET {path}/api/events</c> response, read message by message as an EventSource would: every line read is
/// scanned for the canary secrets, since the test client leaves stream bodies to their reader. Disposing it closes the
/// response, as a browser closing the page does. The PostgreSQL tests share it.
/// </summary>
internal sealed class EventStream : IAsyncDisposable
{
    public const string ContentType = "text/event-stream";

    /// <summary>How long a read waits, in real time, before the test fails instead of hanging.</summary>
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    private readonly StreamReader _reader;
    private readonly string _what;

    private EventStream(HttpResponseMessage response, Stream body, string what)
    {
        Response = response;
        _reader = new StreamReader(body, Encoding.UTF8);
        _what = what;
    }

    public HttpResponseMessage Response { get; }

    /// <summary>Reads a response that must be a stream: 200 with the event-stream content type, its headers only read so far.</summary>
    public static async Task<EventStream> FromAsync(HttpResponseMessage response, string path)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"GET {path} opens the stream");
        response.Content.Headers.ContentType!.MediaType.Should().Be(ContentType);
        var body = await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
        return new EventStream(response, body, $"The event stream at {path}");
    }

    /// <summary>The next message: a comment, or an event with its name and data.</summary>
    /// <exception cref="EndOfStreamException">The stream ended first.</exception>
    public async Task<Message> ReadAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(ReadTimeout);
        var lines = new List<string>();
        while (await _reader.ReadLineAsync(timeout.Token) is { } line)
        {
            SecretScan.Scan(line, _what);
            if (line.Length > 0)
            {
                lines.Add(line);
                continue;
            }

            if (lines.Count > 0)
            {
                return Message.Parse(lines);
            }
        }

        throw new EndOfStreamException($"{_what} ended.");
    }

    /// <summary>The next event, which must be an overview, skipping comments; its data parsed.</summary>
    public async Task<JsonElement> NextOverviewAsync()
    {
        while (true)
        {
            var message = await ReadAsync();
            if (message.IsComment)
            {
                continue;
            }

            message.Event.Should().Be("overview");
            using var document = JsonDocument.Parse(message.Data!);
            return document.RootElement.Clone();
        }
    }

    /// <summary>Whether the server has ended the stream: true once the body ends.</summary>
    public async Task<bool> EndedAsync()
    {
        try
        {
            while (true)
            {
                _ = await ReadAsync();
            }
        }
        catch (EndOfStreamException)
        {
            return true;
        }
        catch (IOException)
        {
            return true;
        }
    }

    public ValueTask DisposeAsync()
    {
        _reader.Dispose();
        Response.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>One Server-Sent Events message: a comment when <see cref="Comment"/> is set, else an event.</summary>
    public sealed record Message(string? Event, string? Data, string? Comment)
    {
        public bool IsComment => Comment is not null;

        public static Message Parse(IReadOnlyList<string> lines)
        {
            if (lines.All(l => l.StartsWith(':')))
            {
                return new Message(null, null, string.Join('\n', lines.Select(l => l[1..].TrimStart())));
            }

            string? name = null;
            var data = new List<string>();
            foreach (var line in lines.Where(l => !l.StartsWith(':')))
            {
                var colon = line.IndexOf(':', StringComparison.Ordinal);
                var field = colon < 0 ? line : line[..colon];
                var value = colon < 0 ? "" : line[(colon + 1)..];
                value = value.StartsWith(' ') ? value[1..] : value;
                switch (field)
                {
                    case "event":
                        name = value;
                        break;
                    case "data":
                        data.Add(value);
                        break;
                }
            }

            return new Message(name ?? "message", string.Join('\n', data), null);
        }
    }
}
