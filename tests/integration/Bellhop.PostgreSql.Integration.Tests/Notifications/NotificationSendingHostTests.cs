using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Bellhop.Notifications;
using Bellhop.Storage;
using Bellhop.Storage.Conformance.Checks;

namespace Bellhop.PostgreSql.Tests.Notifications;

/// <summary>
/// Two alerts nodes on one PostgreSQL database sending one delivery to a webhook on the loopback address: the attempts
/// one holder counted are continued by the next, and a holder that crashed mid-delivery leaves the attempt counted, so
/// the next holder sends it again with the same delivery id. The database's clock cannot be moved, so a test lets a
/// backoff pass by moving the delivery's due time back, as if that much of the store's time had passed.
/// </summary>
public sealed class NotificationSendingHostTests(PostgresServer server)
{
    private const string _rule = "dead-letters";

    private static readonly TimeSpan _poll = NotificationSender.PollInterval;
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(20);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "TECH-51")]
    public async Task AttemptsOneHolderCounted_AreContinuedByTheNextAfterAHandover_SoTheDeliveryGetsNotificationMaxAttemptsInAll()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var calls = new ConcurrentQueue<(long DeliveryId, int Attempt)>();
        await using var webhook = LocalHttpServer.Start(e =>
        {
            calls.Enqueue(Read(e.Request.Body));
            return e.RespondAsync(500);
        });
        var a1 = await StartAsync(store, webhook);
        await using var a2 = await StartAsync(store, webhook);
        try
        {
            var lease = (await store.GetNotificationLeaseAsync(Ct))!;
            lease.Node.Should().Be(a1.Id, "a1 started first");
            var delivery = (await store.CreateNotificationDeliveryAsync(lease.Token, new NewNotificationDelivery { Rule = _rule, Subject = "job-1" }, Ct))!;

            await PollUntilAsync(a1, store, delivery.Id, d => d is { Attempts: 1, LastError: not null }, "a1's first attempt was rejected");
            await a1.DisposeAsync();
            await Eventually.Async(() => store.GetNotificationLeaseAsync(Ct).Result?.Node == a2.Id, "a2 took the lease", () => a2.Clock.Advance(_interval));

            await PollTwiceAsync(a2);
            calls.Should().ContainSingle("a2 waits out the backoff a1's attempt set");
            await DueAsync(db, delivery.Id);
            await PollAsync(a2);
            await Eventually.Async(() => a2.Store.DeliveryUpdates.Any(u => u.Update is { Attempts: 2, LastError: not null } && u.Written is not null), "a2's second attempt was rejected");
            await DueAsync(db, delivery.Id);
            await PollUntilAsync(a2, store, delivery.Id, d => d.State == NotificationDeliveryState.Failed, "a2's third attempt failed the delivery");
            await DueAsync(db, delivery.Id);
            await PollTwiceAsync(a2);

            calls.Should().Equal((delivery.Id, 1), (delivery.Id, 2), (delivery.Id, 3));
            var failed = await ReadAsync(store, delivery.Id);
            (failed.Attempts, failed.Node, failed.LastError).Should().Be((3, a2.Id, "The channel answered 500."));
            a2.Logged("NotificationDeliveryFailed").Should().ContainSingle().Which.Value("Attempts").Should().Be(3);
        }
        finally
        {
            await a1.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "TECH-51")]
    public async Task AHolderThatCrashesAfterTheSendBeforeItsOutcomeIsWritten_LeavesTheAttemptCounted_AndTheNextHolderSendsTheSameDeliveryAgain()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var calls = new ConcurrentQueue<(long DeliveryId, int Attempt)>();
        await using var webhook = LocalHttpServer.Start(e =>
        {
            calls.Enqueue(Read(e.Request.Body));
            return e.RespondAsync(200);
        });
        var a1 = await StartAsync(store, webhook);
        var a1Id = a1.Id;
        await using var a2 = await StartAsync(store, webhook);
        var writing = new TaskCompletionSource();
        var crash = new TaskCompletionSource();
        a1.Store.HoldDeliveryUpdate = u =>
        {
            if (u.State != NotificationDeliveryState.Sent)
            {
                return Task.CompletedTask;
            }

            writing.TrySetResult();
            return crash.Task;
        };
        try
        {
            var lease = (await store.GetNotificationLeaseAsync(Ct))!;
            var delivery = (await store.CreateNotificationDeliveryAsync(lease.Token, new NewNotificationDelivery { Rule = _rule, Subject = "job-1" }, Ct))!;
            await PollAsync(a1);
            await Eventually.Async(() => writing.Task.IsCompleted, "a1 sent the delivery and is writing its outcome");

            a1.Store.NotificationFailure = new IOException("a1 crashed");
            crash.SetResult();
            await a1.DisposeAsync();
            a1.Logged("NotificationDeliveryWriteFailed").Should().ContainSingle();
            var claimed = await ReadAsync(store, delivery.Id);
            (claimed.State, claimed.Attempts, claimed.Node).Should().Be((NotificationDeliveryState.Pending, 1, a1Id), "the claim landed before the send");

            // The crashed node's lease is ended as its expiry would end it, LeaseDuration later.
            (await store.ReleaseNotificationLeaseAsync(lease.Token, Ct)).Should().BeTrue("the crashed node could not release its lease");
            await Eventually.Async(() => store.GetNotificationLeaseAsync(Ct).Result?.Node == a2.Id, "a2 took the lease", () => a2.Clock.Advance(_interval));
            await PollTwiceAsync(a2);
            calls.Should().ContainSingle("a2 waits out the backoff a1's claim set");

            await DueAsync(db, delivery.Id);
            await PollUntilAsync(a2, store, delivery.Id, d => d.State == NotificationDeliveryState.Sent, "a2 sent the delivery");

            calls.Should().Equal([(delivery.Id, 1), (delivery.Id, 2)], "the channel gets the delivery twice, under one id it can dedupe by");
            var sent = await ReadAsync(store, delivery.Id);
            (sent.Attempts, sent.Node).Should().Be((2, a2.Id));
        }
        finally
        {
            crash.TrySetResult();
            await a1.DisposeAsync();
        }
    }

    /// <summary>Starts an alerts node whose clock only the test moves, and waits for its first notification check.</summary>
    private static async Task<JobNode> StartAsync(IJobStore store, LocalHttpServer webhook)
    {
        var node = JobNode.Create(
            store,
            client: false,
            configure: b => b
                .Configure(o =>
                {
                    o.DestinationAllowlist = ["127.0.0.1"];
                    o.NotificationMaxAttempts = 3;
                })
                .AddAlerts(a => a
                    .AddRule(new NotificationRule { Name = _rule, Trigger = NotificationTrigger.DeadLettered, Channel = "hook" })
                    .AddChannel(new NotificationChannel { Name = "hook", Type = NotificationChannelType.Webhook, Url = webhook.Url("/hooks/pg") })),
            recordTimers: true);
        await node.Host.StartAsync(Ct);
        await Eventually.Async(() => node.Timers!.StartsOf(_interval).Count >= 1, "the node's first notification check was done");
        return node;
    }

    /// <summary>
    /// Lets the node's sender poll once, and waits, without moving the node's clock again, until the delivery is as
    /// <paramref name="done"/> says by the database: a moved clock would cut short the pass's request and writes.
    /// </summary>
    private static async Task PollUntilAsync(JobNode node, IJobStore store, long id, Func<NotificationDelivery, bool> done, string what)
    {
        await PollAsync(node);
        await Eventually.Async(() => done(ReadAsync(store, id).GetAwaiter().GetResult()), what);
    }

    /// <summary>
    /// Lets the node's sender read the due deliveries twice, so the first pass has ended with all it sent and wrote: a
    /// pass reads only once the one before it has ended.
    /// </summary>
    private static async Task PollTwiceAsync(JobNode node)
    {
        await PollAsync(node);
        await PollAsync(node);
    }

    /// <summary>Moves the node's clock on a poll at a time until its sender has started to read the due deliveries.</summary>
    private static Task PollAsync(JobNode node)
    {
        var reads = node.Store.DueDeliveryReads;
        return Eventually.Async(() => node.Store.DueDeliveryReads > reads, "the node read the due deliveries", () => node.Clock.Advance(_poll));
    }

    private static Task DueAsync(TestDatabase db, long id) =>
        db.ExecuteAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"UPDATE bellhop.notification_deliveries SET next_attempt_at = next_attempt_at - interval '1 hour' WHERE id = {id}"));

    private static async Task<NotificationDelivery> ReadAsync(IJobStore store, long id) =>
        (await store.AllDeliveriesAsync(CancellationToken.None)).Single(delivery => delivery.Id == id);

    private static (long DeliveryId, int Attempt) Read(string body)
    {
        using var json = JsonDocument.Parse(body);
        return (json.RootElement.GetProperty("deliveryId").GetInt64(), json.RootElement.GetProperty("attempt").GetInt32());
    }
}
