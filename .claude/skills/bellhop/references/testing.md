# Testing code that uses Bellhop

Pick the lightest level that proves the behaviour:

| What to prove | How |
|---|---|
| What a handler does | Construct it with fakes, call `HandleAsync`. No Bellhop infrastructure. |
| That code enqueues or schedules the right jobs, retries, delays, recurring jobs, continuations | `BellhopTestHarness` |
| That a job is done by the time the code under test returns | The harness with `UseInlineExecution()` |
| Behaviour that depends on the real store (transactional enqueue, SQL) | An integration test against the real database, such as Testcontainers; see `samples/Bellhop.Samples.IntegrationTests` |

Do not test with a real worker and `Task.Delay` or polling loops: such tests are slow and flaky,
and the harness makes them unnecessary.

## A handler on its own

A handler is a plain class. Build a context with `JobContext.CreateForTest`; every parameter is
optional (`jobId`, `jobName`, `attempt`, `maxAttempts`, `enqueuedAt`, `scheduledAt`, `queue`,
`tags`, `parentId`, `batchId`, `correlationId`, `logger`, `onProgress`, ...).

```csharp
var handler = new SendWelcomeEmailHandler(email);

await handler.HandleAsync(new SendWelcomeEmail(userId), JobContext.CreateForTest(), ct);
```

Use `JobContext.CreateForTest(attempt: 5, maxAttempts: 5)` to test last-attempt behaviour, and
`onProgress:` to capture `ReportProgressAsync` calls. Call the handler twice with the same job to
prove it is idempotent.

## The harness

```bash
dotnet add package Bellhop.Testing --prerelease
```

`BellhopTestHarness` (namespace `Bellhop.Testing`; the package brings `FakeTimeProvider` with it)
is a Bellhop node with its own in-memory store and a `FakeTimeProvider`, where
nothing runs in the background. Jobs run only when the test calls `RunPendingAsync` or
`AdvanceTimeAsync`, one at a time in a fixed order, and a retry waits exactly its configured delay.

```csharp
[Fact]
public async Task RegisteringAUser_SendsTheWelcomeEmail_AndTheFollowUpThreeDaysLater()
{
    var ct = TestContext.Current.CancellationToken;
    var email = new RecordingEmailSender();
    await using var harness = await BellhopTestHarness.StartAsync(
        bellhop => bellhop
            .AddJob<SendWelcomeEmail, SendWelcomeEmailHandler>()
            .AddJob<SendFollowUpEmail, SendFollowUpEmailHandler>(),
        services => services.AddSingleton<IEmailSender>(email),
        ct: ct);
    var userId = Guid.NewGuid();

    await new RegisterUser(harness.Client).RegisterAsync(new User(userId));
    await harness.RunPendingAsync(ct);

    email.Welcomed.Should().Equal(userId);
    harness.Jobs<SendFollowUpEmail>().Should().ContainSingle().Which.State.Should().Be(JobState.Scheduled);

    await harness.AdvanceTimeAsync(TimeSpan.FromDays(3), ct);

    harness.Jobs<SendFollowUpEmail>().Should().ContainSingle().Which.State.Should().Be(JobState.Succeeded);
}
```

(The example uses xUnit v3 and AwesomeAssertions; the harness needs neither.)

```csharp
public static Task<BellhopTestHarness> StartAsync(
    Action<BellhopBuilder> configure,
    Action<IServiceCollection>? services = null,
    FakeTimeProvider? time = null,
    CancellationToken ct = default)
```

| Member | Use |
|---|---|
| `Client` | The `IJobClient` to hand to the code under test. |
| `Services` | The node's service provider, for `IRecurringJobManager` and the like. |
| `Time` | The `FakeTimeProvider`. Advance it through `AdvanceTimeAsync`, not directly. |
| `Store` | The `InMemoryJobStore`, for assertions the helpers do not cover. |
| `RunPendingAsync(ct)` | Runs everything due now, including what those jobs enqueue. |
| `AdvanceTimeAsync(by, ct)` | Moves the clock and runs what becomes due: scheduled jobs, retries, recurring occurrences. |
| `Enqueued<TJob>()` | The payloads of every stored job of the type, whatever its state (enqueued, scheduled, awaiting, finished), in creation order. |
| `Jobs<TJob>()` | The jobs as `JobInfo`, for asserting on `State`, attempts and outcomes. |

Rules:

- In `configure`, register jobs as in `AddBellhop`. Do **not** call a `Use…` store method (it
  throws); the harness supplies the store and a worker that the test drives, so leave `AddWorker` out.
  That worker drains every queue; worker options do not apply.
- In `services`, register the handlers' dependencies (usually fakes). Do **not** register a
  `TimeProvider` or a job store there: `StartAsync` throws.
- A failing job does not throw at the test. It goes to `Failed`, retries when the clock reaches its
  delay, and ends `DeadLettered`. Assert on the state, and advance time to walk through retries.
- A harness is not thread-safe, and must not be called from inside a handler. Each test starts its
  own; two harnesses share nothing, so tests can run in parallel.
- Dispose it (`await using`).

Testing a retry:

```csharp
await harness.Client.EnqueueAsync(new ChargeOrder(orderId), ct: ct);
await harness.RunPendingAsync(ct);                       // first attempt fails
harness.Jobs<ChargeOrder>().Single().State.Should().Be(JobState.Failed);

await harness.AdvanceTimeAsync(TimeSpan.FromSeconds(10), ct);   // the first retry delay
harness.Jobs<ChargeOrder>().Single().State.Should().Be(JobState.Succeeded);
```

Testing a recurring job: register it in `configure` (or rely on its `[Recurring]` attribute), then
`AdvanceTimeAsync` past its next occurrence and assert on `Jobs<TJob>()`.

## Inline execution

`bellhop.UseInlineExecution()` in the harness's `configure` runs each job inside the enqueue call,
with its continuations and chain steps, so the work is done when the code under test returns.

- A job that throws is dead-lettered, never retried, and the enqueue call rethrows the exception.
- `ScheduleAsync` only stores its job; run it with `AdvanceTimeAsync`.
- It is for tests. Do not use it to make production code "synchronous".

`docs/testing.md` covers the edge cases (concurrency keys, rate limits, nesting depth).
