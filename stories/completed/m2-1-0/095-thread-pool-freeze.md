# ST-095 — Stop Bellhop.Tests freezing under the gate's load, when tests hold pool threads

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-094 · **Kind:** bug

## Context

After ST-094, three of the next five gates still failed, on three different branches. Each time, 7 to 12 unrelated `Bellhop.Tests` tests timed out together after 42–104 s, though each takes under a second alone. The project passed every time it ran alone, three copies at once included. ST-094 had put timeouts like these out of scope, on the assumption that they come from gates run side by side. They did not: each of these gates ran alone. CI runs the same gate, so it would meet them too.

## Acceptance criteria

- The Notes record the cause as observed, with the measurements that show it, and the fix.
- The fix removes the cause. It does not raise a timeout or retry a test.
- Two runs of the gate's test stage, with the fix, show no freeze of the thread pool longer than a few seconds.
- The full gate passes on the branch with no failures.

## Notes

Status: done (2026-11-30)

### How it was observed

The diagnostics were temporary, and none of them was committed:
- **A sampler thread in `Bellhop.Tests`,** outside the thread pool. Every 500 ms it logged how late it woke, the pool's thread count, queued and completed work items, the process's CPU time and the GC pause total.
- **`Eventually`'s timeout message,** with the same numbers plus the longest gap between two of its own iterations.
- **An assembly-level xUnit hook** that logged each test's start and end.
- **`typeperf`** recording the machine's CPU, available memory, paging and disk every second.

The gate's test stage (`dotnet test --solution Bellhop.slnx --no-build -c Release`) was then run as the gate runs it, four times without the fix and twice with a raised pool minimum.

### Cause

- **What the instruments showed:** in three of the four runs without the fix, the pool completed no work item for 22–30 s at a time while about 120 waited.
  - The sampler kept waking on time, within about 20 ms, so the process was not starved of CPU.
  - Machine CPU was at 99–100% the whole time, with 14 GB free and little paging.
  - Every timed-out wait had one gap of about 33 s between two of its iterations.
  - In a freeze, CPU first kept climbing with nothing completing, as callers spun at their barriers. Then it went flat, and idle pool threads even retired while the work waited. Then everything released at once.
- **The mechanism:**
  - Many tests block pool threads on purpose. Racing callers are held at a `Barrier` or a `ManualResetEventSlim` until their partner arrives, about 60 call sites, and both partners are `Task.Run` items. Handlers in `TimeoutTesting` and others ignore their token, with 30 s backstops.
  - When enough of these overlap, the pool's threads wait for partners that are still queued behind them.
  - The pool adds a thread when queued work stops moving, but not while the machine's CPU is above about 95%. During a gate it always is, with Chromium, PostgreSQL in Docker and the other test projects running beside `Bellhop.Tests`.
  - So the process held still until a backstop let a thread go.
- **The tests behind it:**
  - A race test (`DeleteStoreTests.DeleteRacingTheClaim…`, `Barrier(2)` over 200 rounds) started 0.7 s before one freeze and ended as it released.
  - Most of the 16 tests in flight during another freeze were racing or blocking tests.
- **Why it never showed alone:** a test process alone leaves the machine under the 95% mark, so the pool keeps adding threads.

### Fix

- **The pool minimum:** `tests/Directory.Build.props` sets `ThreadPoolMinThreads` to 128 for every test executable. That writes `System.Threading.ThreadPool.MinThreads` into its runtime config. Threads up to the minimum start without the CPU check.
- **The effect:** with the minimum at 128, two runs of the test stage had no freeze longer than 4 s. Without it, three of four runs froze for 22–30 s. `Bellhop.Tests` took 44–46 s instead of 100–115 s.
- **A race the same runs exposed:** `LocalHttpServer`'s accept loop could pass its stop check and then call `AcceptTcpClientAsync` on a listener that `DisposeAsync` had just stopped. That throws `InvalidOperationException`, which the loop did not expect, so `RedirectTransportTests` failed on disposal. The loop now ends on that exception too, but only once the server is stopping. With a 200 ms delay injected before the accept, every case of the class failed the old way, and all 12 pass with the fix.
- **A race the first gate with the fix exposed:** `WaitForCompletionTests.AnInfiniteOrLargestTimeout_WaitsPollByPoll_…` timed out waiting for the wait's next timer.
  - The test moves the clock as soon as `TimerRecordingClock` shows a new timer, but that clock recorded each timer before creating it on the fake.
  - When the test moved the clock in between, the timer was created relative to the moved clock and never fired.
  - `WaitRecordingClock` already records after creating, for this reason, and `TimerRecordingClock` now does the same.
  - With a 50 ms sleep between the record and the creation, both cases failed the same way. With the sleep after the creation instead, they pass.
  - Without the sleep: 20 of 20 alone, the class 5 of 5, and `Bellhop.Tests` in full twice with no failure.
  - ST-050's notes had suspected this clock for an extra `NotificationDutyTests` evaluation under load.

### Decisions and trade-offs

- **A minimum, not moving every blocking wait off the pool.**
  - Moving them would mean dedicated threads at about 60 call sites.
  - It still would not cover the handlers that block on purpose, which the product runs on the pool.
  - The minimum removes the precondition for all of them at once.
  - It is a test-process setting only: the product and its packages are unchanged.
- **Why 128:** it is the value the runs proved. Threads are only created when work waits, so an idle test process does not hold 128 threads.
- **No regression test.**
  - The freeze needs the machine's CPU above 95%, so no test can force it.
  - A test that only reads the setting would prove no spec item, and an untagged test counts as uncovered.
  - The evidence is the before-and-after runs above.
- **Not changed:** the 30 s backstops and the `Eventually` timeout. Neither caused anything; a freeze only made them visible.

### Verified

- **The first full gate with the minimum** (`artifacts/gate-st095.log` in the branch's worktree): 6286 tests, 1 failed, the `TimerRecordingClock` race above. `Bellhop.Tests` took 39 s.
- **The second full gate,** with all three fixes and no other gate running (`artifacts/gate-st095-2.log`): 6286 tests, 0 failed, 26 skipped. `Bellhop.Tests` took 34 s.
- **Each commit** builds on its own.

### Where to look hardest

- `tests/Directory.Build.props`: the minimum applies to every `*.Tests` executable, including the child processes some tests start from the same executable.
- Whether CI's runners show the same behaviour: they have fewer cores, and the minimum covers that too.
