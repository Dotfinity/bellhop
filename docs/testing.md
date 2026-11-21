# Testing your jobs

Handlers are plain classes built by dependency injection, so most of them are tested like any class: construct one with fakes and call `HandleAsync`. To test what happens around them, enqueuing, scheduling, retries and recurring jobs, use the `Bellhop.Testing` package:

```bash
dotnet add package Bellhop.Testing --prerelease
```

`BellhopTestHarness` is a Bellhop node with an in-memory store of its own and a fake clock, where nothing runs in the background: jobs run only when the test calls `RunPendingAsync` or `AdvanceTimeAsync`, one at a time and in a fixed order, and a retry waits exactly its configured delay. The same test runs the same jobs with the same outcomes every time, and two harnesses share no job, time or service, so tests run in parallel. One exception: a metrics listener on the `Bellhop` meter hears every harness in the process, so run tests that read metrics on their own.

<!-- snippet: tests/Bellhop.Docs.Tests/TestingPageTests.cs#harness-test -->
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

Register the jobs and the test's fakes as in `AddBellhop`. Assert on what was enqueued with `Enqueued<TJob>()`, on the jobs and their states with `Jobs<TJob>()`, or on the harness's `Store`. A job that fails stays on its normal path, failed until its retry is due on the harness's clock, and its exception is in its history rather than thrown at the test.

`UseInlineExecution()` in the harness's configuration runs each job inside the enqueue call instead, for tests that want the job done the moment the code under test returns.
