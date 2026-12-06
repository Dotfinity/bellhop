using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// An open <c>GET {path}/api/events</c> response, read message by message as an EventSource would: every line read is
/// scanned for the canary secrets, since the test client leaves stream bodies to their reader. Disposing it closes the
/// response, as a browser closing the page does. The PostgreSQL tests share it.
/// </summary>
internal sealed class EventStream : IAsyncDisposable
{
    public const string ContentType = "text/event-stream";

    /// <summary>How long a read waits, in real time, before the test fails instead of hanging.</summary>
    private static readonly TimeSpan _readTimeout = TimeSpan.FromSeconds(30);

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
        timeout.CancelAfter(_readTimeout);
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

    /// <summary>The next event, skipping comments.</summary>
    /// <exception cref="EndOfStreamException">The stream ended first.</exception>
    public async Task<Message> NextEventAsync()
    {
        while (true)
        {
            var message = await ReadAsync();
            if (!message.IsComment)
            {
                return message;
            }
        }
    }

    /// <summary>The next event, which must be named <paramref name="name"/>, skipping comments; its data parsed.</summary>
    public async Task<JsonElement> NextEventAsync(string name)
    {
        var message = await NextEventAsync();
        message.Event.Should().Be(name, "the next event of the stream is a {0} event: {1}", name, message.Data);
        using var document = JsonDocument.Parse(message.Data!);
        return document.RootElement.Clone();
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

    /// <summary>
    /// One Server-Sent Events message: a comment when <see cref="Comment"/> is set, else an event; with the reconnection
    /// time a retry field set, in milliseconds.
    /// </summary>
    public sealed record Message(string? Event, string? Data, string? Comment, int? Retry = null)
    {
        public bool IsComment => Comment is not null;

        /// <summary>
        /// One block, as an EventSource reads it: an event only when it has a data field. A block of comments and other
        /// fields, such as retry, dispatches no event, so it is read as a comment.
        /// </summary>
        public static Message Parse(IReadOnlyList<string> lines)
        {
            string? name = null;
            var data = new List<string>();
            var comments = new List<string>();
            int? retry = null;
            foreach (var line in lines)
            {
                if (line.StartsWith(':'))
                {
                    comments.Add(line[1..].TrimStart());
                    continue;
                }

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
                    case "retry" when int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var milliseconds):
                        retry = milliseconds;
                        break;
                }
            }

            return data.Count > 0
                ? new Message(name ?? "message", string.Join('\n', data), null, retry)
                : new Message(null, null, string.Join('\n', comments), retry);
        }
    }
}
