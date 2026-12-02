# ST-096 — Make the core tests independent of the tests running beside them

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-095 · **Kind:** bug

## Context

After ST-095, gates passed clean for a while. Then the gates of ST-055 and ST-056 (2026-12-02) failed one to two core `Bellhop.Tests` cases per run, in code neither branch touches. Each case passed when its class ran alone. ST-055 merged without a clean gate because of them.

The cases seen, with the gate log that shows each one:

| Test | Failure | Seen in |
|---|---|---|
| `Http.HttpJobSensitiveHeaderTests.ARegistrationThatTurnedRedactionOffBeforeOptingIn_StillLogsNoHeaderValue` | `transport.Requests` held 2 requests where 1 was expected | ST-055 gates 3 and 4 |
| `Http.RefusalWordingTests.ARedirectHopRefusedByThePrivateAddressRule_AfterTheFirstHopWasSent_IsLoggedAndDeadLetteredAtOnce` | Attempt was 2, expected 1. The reason and the exception were as expected | ST-055 gate 2 |
| `Jobs.ParentAndTraceTests.TraceContextStoredInvalidByAnotherWriter_IsLogged_AndTheJobRunsWithout` | the spawned job carried a trace context where none was expected | ST-055 gate 2 |
| `Jobs.ParentAndTraceTests.JobAnObserverEnqueuesWhenAHandlersChildIsEnqueued_HasNoParent_AndTheHandlerKeepsItsContext` | TraceParent `00-0af7651916cd43dd8448eb211c80319c-2c81b374424d07ec-01` where null was expected; ParentId null as expected | ST-055 gate 3 |
| `Execution.ShutdownCancellationTests.RequestedJob_WhoseHandlerIsStillRunningAtTheCheck_IsAbandonedAndCancelled_AndTheNodeStopsOnlyOnceThatWriteWasAttempted(attempt: 1, timedOut: False)` | "Expected stop.IsCompleted to be False because the node does not stop before the cancellation was attempted, but found True" | ST-055 gate 4 |
| `Execution.ShutdownReleaseTests.HandlerThatReturnsOrThrowsAnotherExceptionBeforeTheCheck_IsNotReleased_AndTakesItsOwnPath_WithTheAttemptCounted(ThrowsOtherBeforeItsTokenCallbackEnds, 5, DeadLettered, AttemptsExhausted)` | "Timed out waiting until the run wrote DeadLettered before the node checked it" (30 s) | ST-056 gate 1 |

The gate logs are in `E:/Projects/bellhop/.claude/worktrees/st-055/artifacts/gate-final-{2,3,4}.log` and `E:/Projects/bellhop/.claude/worktrees/st-056/artifacts/gate-final.log`. These worktrees sit outside this branch, and nothing should be written there.

**Leads, not established:**
- The trace ID `0af7651916cd43dd8448eb211c80319c` is the W3C trace-context specification's example. So a value one test sets reached another test's job.
- `ActivityListener`s are process-wide (`RecordingActivityListener`, the listeners in `TracingTests`), and xUnit runs test classes in parallel. Either a listener alive in one class makes the `Bellhop` source create activities in another class's node, or a captured `ExecutionContext` carries an `Activity.Current` across tests (a timer, a shared server or a static started under an activity).
- The two HTTP cases saw a second attempt or request. That points to a shared transport, a server or a recording that another test also uses, or to a first attempt that failed for a reason the test doesn't see.
- ST-056 read ShutdownReleaseTests and found none of the ST-094 race shapes. Interference from another test was not ruled out.

A cause in the product is possible: for example, the node picking up an ambient activity it should ignore. The specs decide which reading is right.

## Acceptance criteria

- For each test in the table, the Notes record the root cause as observed, how it was reproduced, and the fix. The reproduction is deterministic: for example, the test run beside the interfering test or with the interfering state forced, or a delay or hold injected at the point the cause names.
- A cause in the product is fixed in the product, with a regression test that fails without the fix. A test is never loosened to hide a product bug.
- A cause in the tests is fixed by making the test independent of the tests beside it: own the state it reads, or isolate the shared global state. Retries, longer timeouts and turning off parallelism for the whole assembly are not fixes. A narrow non-parallel collection for tests that must observe process-wide state is acceptable when the Notes say why.
- Each fixed test passes 20 runs in a row on its own, and its class passes 5 runs in a row. Where the cause is interference, the reproduction that forces it passes after the fix.
- Other tests with the same cause are found by searching for it, not by waiting for them to fail, and fixed the same way.
- After every fix lands, one full gate on the branch passes with no failures.

## Notes

Status: done (2026-12-02)

### Outcome

The six failures had three causes, all in the tests or their helpers. No product code changed. Only the trace cases came from a test running beside them. The two HTTP cases came from a helper that let fake time pass while an attempt did real work, so load anywhere on the machine could trigger them. The two shutdown cases were a race inside their own helper, and one Release run of their two classes alone hit it. Each cause has its own commit, whose body records the cause, the reproduction and the result. The review's findings have commits of their own.

As in ST-094, each cause was proved by forcing it: the interfering state held, or a delay or wait injected at the point the cause names. With the injection, the old code failed with the gates' messages. The fixed code passed under the same injection. All injections were removed before the commits.

### Each case and its cause

| Case | Cause |
|---|---|
| `Http.HttpJobSensitiveHeaderTests.ARegistrationThatTurnedRedactionOffBeforeOptingIn_StillLogsNoHeaderValue` | The HTTP node's clock moved while the attempt ran: attempt 1 timed out, and the retry sent a second request. |
| `Http.RefusalWordingTests.ARedirectHopRefusedByThePrivateAddressRule_AfterTheFirstHopWasSent_…` | The HTTP node's clock, as above: attempt 1 timed out after its first hop, and attempt 2 was refused. |
| `Jobs.ParentAndTraceTests.TraceContextStoredInvalidByAnotherWriter_IsLogged_AndTheJobRunsWithout` | The parallel listener: the execution span's random trace became the job's context. |
| `Jobs.ParentAndTraceTests.JobAnObserverEnqueuesWhenAHandlersChildIsEnqueued_HasNoParent_AndTheHandlerKeepsItsContext` | The parallel listener: the observer's job joined the child's producer span. |
| `Execution.ShutdownCancellationTests.RequestedJob_WhoseHandlerIsStillRunningAtTheCheck_…(attempt: 1, timedOut: False)` | The stop helper took the heartbeat's 5 s limit timer for the drain's wait, and the host's 30 s limit ended the stop. |
| `Execution.ShutdownReleaseTests.HandlerThatReturnsOrThrowsAnotherExceptionBeforeTheCheck_…(ThrowsOtherBeforeItsTokenCallbackEnds, 5, …)` | The same timer mix-up: the drain's wait never ended, so the handler was never signalled and never wrote DeadLettered. The injection failed this theory's other cases the same way. |

Every case fits one of the three causes.

### Root causes and fixes

| Test | Cause | Reproduced by | Fix |
|---|---|---|---|
| `Jobs.ParentAndTraceTests.TraceContextStoredInvalidByAnotherWriter_…`, `…JobAnObserverEnqueuesWhenAHandlersChildIsEnqueued_…` | `CorrelationIdTests.TheCapture_IsMadeBeforeBellhopsProducerSpanStarts_…` (ST-044) held a `RecordingActivityListener` while running in parallel. A listener is process-wide, so every node made Bellhop spans while it lived. A running job's `JobContext.TraceContext` became its execution span, which is the random trace with the Recorded flag. A job created inside a span stored that span's context: the observer ran inside the child's producer span, so the audit job carried the parent's own W3C example trace id with a new span id. `TracingTests` asserts this as the designed behaviour with a listener. The trace id was the victim test's own constant, not a leak from another test. | The listener test holding its listener 15 s, and each `ParentAndTraceTests` case first waiting up to 5 s for a Bellhop listener: 8 of 16 cases failed with both classes run together, the two seen in the gates among them. A listener forced on `ParentAndTraceTests` alone failed the same 8. | The test moves unchanged to `Telemetry/CorrelationCaptureSpanTests`, in the existing non-parallel `TelemetryListeners` collection. With the same injection, all 56 cases of the three classes pass. |
| `Http.HttpJobSensitiveHeaderTests.ARegistrationThatTurnedRedactionOffBeforeOptingIn_…`, `Http.RefusalWordingTests.ARedirectHopRefusedByThePrivateAddressRule_…` | `HttpJobNode.RunAsync`/`RunUntilAsync` moved the node's fake clock a PollInterval (1 s) every `Eventually` iteration, also while the attempt ran. The HTTP request's timeout (30 s) and the job's run on that clock, so an attempt that took a few hundred milliseconds of real time timed out and was retried. A first run of the HTTP pipeline under a gate's load takes that long. The retry sent the second request. In the refusal test, its first hop got the resolver's second answer, the private one, so it was dead-lettered at attempt 2. | A 1 s delay in `RecordingHttpHandler` before its first answer failed both cases every time with the gates' messages. Attempt 1 failed with "The HTTP job's request did not complete within its timeout of 00:00:30". | The job overloads move the clock only while none of the jobs is Processing, as `ChannelHarness` already stops its clock once the sender claimed. With the same delay, the 225 cases of the eight classes that use the recording transport pass. |
| `Execution.ShutdownCancellationTests.RequestedJob_WhoseHandlerIsStillRunningAtTheCheck_…`, `Execution.ShutdownReleaseTests.HandlerThatReturnsOrThrowsAnotherExceptionBeforeTheCheck_…` | `ShutdownTesting.BeginStopAsync` returned once the node was Draining and any timer of ShutdownTimeout had started at the stop's time. The worker's stop sets Draining, then stops the heartbeat duty, which limits its record of the clean stop with a `CancellationTokenSource` of `HeartbeatDuty.StoreCallLimit`, 5 s. Only then does it drain and start its wait of ShutdownTimeout. With `ShutdownTimeout(5)` the limit's timer matched, and the test moved the clock 5 s before the drain's wait existed. A move that fell between the drain working out what was left of its wait and starting the timer pushed the wait's end to stop + 10 s, which the test never reached. The node then stopped only when the host's own 30 s limit cancelled the drain (the first test). In the second, the handler's token was never signalled, so it never wrote DeadLettered. | A temporary wait in `ClaimLoop.DrainAsync`, after the remaining wait is computed, until the node's clock has moved (at most 1 s): 6 of the 7 cases of the two theories failed with the gates' messages, after 30 s each. Without any injection, 1 of 5 Release runs of the two classes alone failed the first case the same way. | `TimerRecordingClock` marks a timer whose state is a `CancellationTokenSource` as one that limits a call, and `BeginStopAsync` never takes it for the wait. With the same injection, all 7 cases pass. A static check in `TimerRecordingClock` fails every test that records timers if the runtime stops starting such a source's timer that way. |

### Same causes elsewhere

- **Listeners:** `RecordingActivityListener`, `ActivitySource.AddActivityListener` and the OpenTelemetry `TracerProvider` are used only in the `TelemetryListeners` collection now. `RecordingMeterListener`s are scoped to their host's meter factory.
- **The HTTP clock:** every `HttpJobNode` user was checked.
  - `OutboundRefusalTests`' two multi-job waits assert exact request counts and now use the holding overload.
  - `ResponseBodyBytesTests.AnAttemptThatTimesOutAfterOneThatGotA503_…` lets its 503 attempt run with the clock held.
  - The two `HttpJobTimeoutTests` cases need the clock during an attempt, one for the request's timeout and one for the cancellation watch, and use the overload that always moves it. So does the PostgreSQL twin in `Bellhop.PostgreSql.Tests/HttpJobTests`, which links `HttpJobNode` (found by the review).
  - The other harnesses with HTTP already stop their clocks: `ChannelHarness` once the sender claimed, and `AlertsLifecycle` until the nodes park.
- **The stop's wait:** the fix covers every `BeginStopAsync` user with a 5 s ShutdownTimeout (24 `ShutdownTimeout(5)` uses, `CancellationTests`, `GracefulShutdownTests`). No other wait on recorded timers can meet the same collision. The `StartsOf` grace-period waits never run during a stop, and the other 5 s limits belong to alerts, which those tests do not configure.

### Decisions and trade-offs

- **The listener test moves; the product is not changed.** With a listener, a running job's trace context is its execution span, and a job created inside a span joins that span's trace. REQ-154, NFR-54 and `TracingTests` ask for that, so `ParentAndTraceTests` is right only without a listener. A narrow non-parallel collection already existed for exactly this. One test joined it, not the whole `CorrelationIdTests` class.
- **Hold the clock instead of raising the timeouts.** The existing `HttpJobNode.Patient` and one-day request timeouts were left where tests do real I/O. The new rule removes the cause for the recording transport without a longer timeout. The check and the move are not one step, so at most one PollInterval can still pass after an attempt starts. The helper's remarks say so.
- **Telling a call limit from a wait by the timer's state.** That rests on how the runtime starts a `CancellationTokenSource`'s timer. The static check turns a change there into a failure of every timer-recording test, not a silent return of the race. The other direction, the product waiting through such a source, would make `BeginStopAsync` time out loudly.
- **The review's ResponseBodyBytes finding.** Waiting for attempt 1's Failed could miss it once the 1 s retry was claimed between two reads. The wait is now for the second request, which stays true.

### Verified

- **Each fixed test:** passed 20 runs in a row on its own in Release, at `6ff54a37` (`artifacts/st096-runs-methods.log` in the branch's worktree). The moved listener test passed 20 of 20 too.
- **Each class:** passed 5 runs in a row in Release at `9089871a` (`artifacts/st096-runs-classes.log`). These were `ParentAndTraceTests`, `CorrelationIdTests`, `CorrelationCaptureSpanTests`, `HttpJobSensitiveHeaderTests`, `RefusalWordingTests`, `OutboundRefusalTests`, `ResponseBodyBytesTests`, `HttpJobTimeoutTests`, `ShutdownCancellationTests` and `ShutdownReleaseTests`.
- **Wider targeted runs:** the `Bellhop.Tests.Http` namespace passed 770 of 770, the Execution namespace 289 of 289, and the other `BeginStopAsync` and timer-recording classes 110 of 110. `Bellhop.PostgreSql.Tests` `HttpJobTests` passed 9 of 9. The projects that link the changed helpers (Dashboard, EF Core, PostgreSQL, SQL Server tests) all build.
- **Full gate** at tip `9089871a` (`artifacts/gate-final.log` in the branch's worktree, tip in `artifacts/gate-final.tip`): 9316 tests, 2 failed, 39 skipped.
  - `Bellhop.Tests` passed in full in 50 s, the six cases above included.
  - **Out of scope, handed to a SQL Server fix:** two `Bellhop.SqlServer.Tests` cases in the SQL Server store's area. Neither uses a file this branch changed; `TimerRecordingClock` is the only one that project links from here.
    - `DeadlockRetryStoreTests.ACallMadeADeadlocksVictimOnEveryRun_FailsWithTheDeadlock_AfterTheDeadlockRetries(call: "requeue")`, log line 208: "The call succeeded before round 2 could make it a deadlock's victim." The same case failed in ST-055's gate 3.
    - `RecurringTriggerConformanceTests.ManyNodesStartingWaitingOccurrencesAtOnce_StartEachOnce_InTheOrderTheyWereCreated`, log line 236: a `SqlException` "was deadlocked on lock resources with another process and has been chosen as the deadlock victim" reached the check from `SqlServerJobStore.StartWaitingOccurrencesAsync`. Its first read, `GetNamesWithWaitingOccurrences`, runs outside the store's deadlock retry, which looks like a product gap.
  - By the coordinator's decision, no second gate was run: the story covers the core tests, and those passed.

### Where to look hardest

- `HttpJobNode.RunUntilAsync(ids, …)`: a future test whose attempt waits on the node's clock, such as a cancellation or a retry inside the attempt, must use the overload that always moves it, or it hangs for 30 s.
- `TimerRecordingClock`'s static check and `LimitsACall`: the file is linked into four other test projects.
- `ShutdownTesting.BeginStopAsync`: every shutdown test depends on it finding the drain's own wait.
