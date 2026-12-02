# Bugs to fix

Known bugs and flaky tests that were seen and deliberately left for later. Each entry says where it was seen and what is known. When one is taken up, it becomes a story (`NNN-short-slug.md`) and its entry here is removed.

## Flaky tests

### PostgreSQL: `ThrottleRaceTests.AMaxLoweredAndRaisedWhileTwoNodesClaim_JudgesEveryLaterClaimByTheNewMax_AndStopsNoRunningJob`

- **Seen:** ST-058's gate 1, on 2026-12-02. The log is `.claude/worktrees/st-058/artifacts/gate-final.log`.
- **Failure:** "claims were made under several Maxes, three holding the key at once under a raised one, but found False" (`ThrottleRaceTests.cs:205`), after a 2-minute run.
- **Known:**
  - Not reproduced, and not investigated.
  - ST-094 fixed two sibling throttle tests whose "reached its Max" check held only when runs overlapped by chance. Those runs now hold their slots until the audit has seen the key at Max. This case, where the Max is lowered and then raised, was not covered by that fix and may need the same treatment.
- **Decided:** fixing it was deferred on 2026-12-02. Until it is fixed, a gate that fails only on this test is reported, not re-run.

### PostgreSQL tests: client port exhaustion on Windows

- **Seen:** ST-056's gate 2, on 2026-12-02 (`NotificationLeaseStoreTests.NodesWritingAtRandomMoments_LandOnlyTheWritesOfTheTakeThatHoldsTheLease`), and earlier gates. The log is `.claude/worktrees/st-056/artifacts/gate-final-2.log`.
- **Failure:** `NpgsqlException: Failed to connect to 127.0.0.1:<port>`, `SocketException: Only one usage of each socket address is normally permitted` (WSAEADDRINUSE). Windows ran out of client ports for new TCP connections, most likely from connections left in TIME_WAIT across the suite's many test databases and pools.
- **Known:** it is an environment limit of this machine under a full gate, not a product bug, and the failing test changes from run to run.
- **Decided:** fixing it was deferred. Until it is fixed, a gate that fails only on this is reported, not re-run.

## To watch

### SQL Server: `LoneStatementDeadlockTests`, one unexplained failure

- **Seen:** during the ST-055 follow-up (`fix/st-055-deadlocks`), on 2026-12-02. The test failed once in 40 runs while it was first being looped, and its output was not kept.
- **Known:** 70 later runs, and 20 more on the final build, all passed.
- **If it comes back:** keep the output, and check whether the forced deadlock formed before the call it targets.
