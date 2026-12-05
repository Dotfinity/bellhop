using System.Collections.Concurrent;
using System.Text.Json;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A generic JSON webhook on <see cref="LocalHttpServer"/> that records each delivery it receives, stamped with the time
/// of the nodes' clock when it arrived, and answers as <see cref="Answer"/> says, 200 unless the test changes it.
/// </summary>
internal sealed class LifecycleWebhook : IAsyncDisposable
{
    private readonly TimeProvider _clock;
    private Func<WebhookCall, ServerExchange, Task> _answer = (_, e) => e.RespondAsync(200);

    private LifecycleWebhook(TimeProvider clock)
    {
        _clock = clock;
        Server = LocalHttpServer.Start(ServeAsync);
    }

    public LocalHttpServer Server { get; }

    /// <summary>The deliveries received, in the order they arrived.</summary>
    public ConcurrentQueue<WebhookCall> Calls { get; } = new();

    /// <summary>How each call is answered; it may wait, as a slow or hung channel does.</summary>
    public Func<WebhookCall, ServerExchange, Task> Answer
    {
        get => Volatile.Read(ref _answer);
        set => Volatile.Write(ref _answer, value);
    }

    /// <summary>The webhook's URL on the loopback address the nodes' allowlist names.</summary>
    public Uri Url => Server.Url("/hooks/lifecycle");

    public static LifecycleWebhook Start(TimeProvider clock) => new(clock);

    /// <summary>Answers every call with <paramref name="status"/>.</summary>
    public LifecycleWebhook AnswerWith(int status)
    {
        Answer = (_, e) => e.RespondAsync(status);
        return this;
    }

    /// <summary>Answers the call of each attempt with the status for it, and later ones with the last status.</summary>
    public LifecycleWebhook AnswerInTurn(params int[] statuses)
    {
        Answer = (call, e) => e.RespondAsync(statuses[Math.Min(call.Attempt, statuses.Length) - 1]);
        return this;
    }

    public ValueTask DisposeAsync() => Server.DisposeAsync();

    private async Task ServeAsync(ServerExchange exchange)
    {
        var at = _clock.GetUtcNow();
        using var body = JsonDocument.Parse(exchange.Request.Body);
        var root = body.RootElement;
        var call = new WebhookCall(
            at,
            root.GetProperty("deliveryId").GetInt64(),
            root.GetProperty("attempt").GetInt32(),
            root.GetProperty("rule").GetString()!,
            root.GetProperty("subject").GetString()!,
            root.GetProperty("isTest").GetBoolean(),
            root.GetProperty("isDigest").GetBoolean(),
            root.GetProperty("message").GetString()!);
        Calls.Enqueue(call);
        await Answer(call, exchange);
    }
}
