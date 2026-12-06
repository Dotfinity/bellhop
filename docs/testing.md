# Testing your jobs

Handlers are plain classes built by dependency injection, so most of them are tested like any class: construct one with fakes and call `HandleAsync`. To test what happens around them (enqueueing, scheduling, retries and recurring jobs), use the `Bellhop.Testing` package:

```bash
dotnet add package Bellhop.Testing --prerelease
```

## The test harness

`BellhopTestHarness` is a Bellhop node with an in-memory store of its own and a fake clock, where nothing runs in the background. Jobs run only when the test calls `RunPendingAsync` or `AdvanceTimeAsync`, one at a time and in a fixed order, and a retry waits exactly its configured delay.

The same test runs the same jobs with the same outcomes every time, and two harnesses share no job, time or service, so tests run in parallel. One exception: a metrics listener on the `Bellhop` meter hears every harness in the process, so run tests that read metrics on their own.

This test uses the jobs of the [getting started](getting-started.md) application:

<!-- snippet: tests/integration/Bellhop.Docs.Integration.Tests/TestingPageTests.cs#harness-test -->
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

Register the jobs and the test's fakes as in `AddBellhop`. Here the fake is `RecordingEmailSender`, the test's own `IEmailSender`, which records whom it welcomed and sends nothing.

Assert on what was enqueued with `Enqueued<TJob>()`, on the jobs and their states with `Jobs<TJob>()`, or on the harness's `Store`.

A job that fails stays on its normal path: it is failed until its retry is due on the harness's clock. Its exception is in its history rather than thrown at the test.

## Inline execution

`UseInlineExecution()` in the harness's configuration runs each job inside the enqueue call instead, for tests that want the job done the moment the code under test returns.

### What runs in the call

`EnqueueAsync`, `EnqueueManyAsync`, `ChainAsync`, `ContinueWithAsync`, `CreateBatchAsync` and the recurring manager's `TriggerAsync` run every job they store enqueued, in the call's order.

After each job ends, the jobs its outcome releases run too: its [continuations](concepts.md#continuations-and-chains), the next step of a chain, and the [batch](concepts.md#batches) continuations its batch's last member releases. A continuation added to a finished parent runs in its own call when the parent's outcome released it.

`ScheduleAsync` only stores its job, and the other calls (cancel, requeue, delete) leave what they release to `RunPendingAsync`.

### Failures

A job that throws is dead-lettered, never retried, so its `OnFailure` and `OnCompletion` continuations run and its `OnSuccess` ones do not.

The call finishes its other work first, then throws the first exception, in run order. The later ones are logged and stored with their dead-lettered jobs.

A cancelled token stops the call before its next job with `OperationCanceledException`. What has not run stays enqueued.

### Concurrency keys

A job whose [concurrency key](concepts.md#throttles) is held by as many running jobs as its Max is deferred rather than failed or blocked. Its call returns without running it, and it runs on the call of the job holding the key, right after that job ends. A deferred job's exception reaches the holder's call.

So a handler that enqueues a job with its own key does not deadlock: the job runs once the handler has finished, before the outer call returns.

A job whose queue is also at its concurrency limit is not deferred: its call throws, as for any job enqueued into a full queue.

### Paused claims

A job no node may claim does not run. That is the case while the maintenance pause is on, or its queue is paused or at its concurrency limit. Then:

- the call that stored the job throws;
- a job an outcome released or a concurrency key deferred stays enqueued for `RunPendingAsync`.

On a Redis store the same holds while the store reconciles after a reset. It also holds until a worker node has initialised the store, because a harness worker never writes the generation marker (see [a new server](stores/redis-reset.md#a-new-server) in the page on Redis resets).

### Rate limits

A job whose rate limit is reached is not run and stays enqueued; `AdvanceTimeAsync` or `RunPendingAsync` runs it once its window allows. The LongRunning limit, a worker's option, does not apply.

### Nested enqueues

A handler's own enqueue runs its job nested in the handler's run. A call nested 32 deep throws `InvalidOperationException` and leaves its jobs enqueued. A job that enqueues itself recursively should schedule the next run instead, and the test should run it with `RunPendingAsync`.

## Next steps

- [Concepts](concepts.md): the retries, continuations, batches and throttles these tests exercise.
- [Getting started](getting-started.md): the application whose jobs the example tests.
- [Samples](https://github.com/Dotfinity/bellhop/blob/main/samples/README.md): projects that build with the code, tests among them.
