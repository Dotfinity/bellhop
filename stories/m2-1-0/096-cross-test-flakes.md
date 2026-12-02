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

Status: not started
