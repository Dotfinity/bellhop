# ST-102 — Fix the two Redis tests that still fail under the gate's load

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-101 · **Kind:** bug

## Context

Two Redis tests failed in both of ST-076's gates on 2026-12-04, on a branch that touches neither of them, and passed when run alone straight after. One of them, Scn504, ST-101 had fixed earlier the same day, so its fix does not hold under the full gate's load. The owner asked for both to be fixed as one story (2026-12-04). The entries moved here from `stories/bugs-to-fix.md`.

| Test | Failure | Seen in |
|---|---|---|
| `ResetRecoveryScenarioTests.Scn504_ARunKeepsItsConcurrencyKeyHoldAcrossAFlush` | "Expected first to be JobState.Processing because j1's renewal re-created its record before the flag was cleared, but found <null>" (`ResetRecoveryScenarioTests.cs:74`); 43 s in gate 2, against about 12 s alone | ST-067's gate (before ST-101), then ST-076's gates 1 and 2 (after it) |
| `RecurringScaleTests.APoll_ReadsTheNextRunAtSetOnceAsABoundedRange_AndOnlyTheDueDefinitions_WhetherNoneOrSomeAreDue` | The poll returned eleven due definitions, not ten; the eleventh was `tenant-0010/report` (`RecurringScaleTests.cs:35`); 2m12s in gate 2 | ST-076's gates 1 and 2 |

The gate logs: `E:/Projects/bellhop/.claude/worktrees/st-076/artifacts/gate-final.log` and `.../gate-final-2.log`. Bellhop.Redis.Tests took 8m28s in gate 2, about as long as in ST-101's and ST-075's gates. These worktrees sit outside this branch, and nothing should be written there.

**Leads, not established:**
- **Scn504.** ST-101 found that `Pacing.HostsUntilAsync` let the hosts' clocks fall behind the server's on a slow machine, so j1's 3 s lease ended by the server's clock before n1 renewed it. Its fix (743dffab) makes each step move the clocks by at least the real time since the last step. The message is the same, so the same lapse is the first suspect: a host's renewal may still run late, for example when its loop is not scheduled for longer than the lease's margin, or the real time inside one step (the test's reads, the `done` check) is not counted. A different cause with the same symptom is possible. ST-101's Notes record the reproduction it used (700 ms steps).
- **RecurringScaleTests.** The test seeds 1,000 definitions 100 s apart from the store's time plus one hour, then passes the store's time by one hour plus 900 s, a fixed amount. The server's clock runs on in real time meanwhile, so if seeding and the first poll take more than about 100 s, one more definition is due. That matches the 2m12s run and the eleventh name.
- The two may share a pattern with other Redis tests: a fixed amount of store time passed, or a short lease, while the server's real clock runs on. ST-101 searched for some of these (its "Which tests drive the stores' clock now" and cause B); this story's search starts from that list.

## Acceptance criteria

- For each test in the table, the Notes record the root cause as observed, how it was reproduced, and the fix. The reproduction is deterministic: a delay or hold injected at the point the cause names, the ordering forced, or the clocks pinned. Each injection is removed before its commit.
- For Scn504, the Notes say why ST-101's fix did not cover this failure.
- A cause in the product is fixed in the product, with a regression test that fails without the fix. A test is never loosened to hide a product bug.
- A cause in a test is fixed by making the test wait for the state it reads, or by deriving its expectation from the store's clock at the moment it reads. Retries, longer timeouts and skipping are not fixes.
- Other tests with the same cause are found by searching for it, not by waiting for them to fail, and fixed the same way.
- Each fixed test's class passes 10 runs in a row alone, and passes with the injected delay that reproduced its cause.
- After every fix lands, one full gate on the branch passes with no failures in Bellhop.Redis.Tests.

## Notes

Status: not started
