# ST-098 — Stop counting a fast schedule's on-time instants as missed

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-026, ST-074 · **Kind:** bug

## Context

ST-074's benchmark ran a 1-second cron schedule (6-field form) on PostgreSQL for 600 instants. Five instants never ran, and eight ran just over 1 s late (NFR-8 measured 97.83% on time against 99%). The numbers are indicative: Docker Desktop, 2 CPUs. The cause is in the product, not the machine.

- **The trigger's pacing.** `RecurringTriggerDuty` waits PollInterval after each pass (`Task.Delay(interval)`), so its period is PollInterval plus the pass's own time, slightly over 1 s. About every 2 to 3 minutes, one pass finds two instants of a 1-second schedule due.
- **The rule that drops the instant.** With two or more instants due, the older ones are counted as missed (`DueInstants`; the recurring model's assumption A-3: "the older ones are always missed, which assumes the schedule interval exceeds MisfireThreshold"). REQ-234 and INV-207 say an instant is missed only when the trigger reaches it more than MisfireThreshold (60 s by default) after it fell due. The older instant here was about 1 s late, so it was on time by INV-207 and should have run.
- **The wrong warning.** Each drop logs event 2127 RecurringMissCaughtUp, saying the trigger ran "more than MisfireThreshold (00:01:00) after" the instant, when it ran about 1 s after.

ST-094's Notes already flagged INV-207 against `DueInstants` as an owner item. ST-074 is the first evidence that it drops real runs. Its Notes ("For the owner", item 2) and its result records under `tests/Bellhop.Benchmarks.Tests/Results/` have the evidence.

## Acceptance criteria

- An instant the trigger reaches within MisfireThreshold of its due time is not counted as missed, however many other instants are due in the same pass, for every misfire policy (REQ-217 to REQ-219). Older instants that are still on time are each handled by their policy as on time. Only instants more than MisfireThreshold late are missed.
- Event 2127 is logged only for instants that were really missed, and its text states how late they were.
- The trigger's pacing does not make a schedule faster than PollInterval lose instants. If the fix paces the trigger to the next due instant instead of a fixed delay, the Notes say so and show it keeps every store's single-occurrence guarantee (INV-203, REQ-216 and INV-212, and the write rules of ST-022/ST-026).
  - *Corrected 2026-12-03:* this criterion first cited INV-209, which in `specs/recurring.json` is about recurring jobs defined in configuration. The single-occurrence guarantee is INV-203 (at most one occurrence per due instant), kept by REQ-216's and INV-212's compare-and-set.
- Regression tests on the fake clock, on every store through the conformance suite where the rule lives in the store:
  - a 1-second schedule whose trigger pass finds two and three instants due, all within MisfireThreshold;
  - a mix of on-time and late instants;
  - each misfire policy.

  Each fails without the fix.
- ST-074's NFR-8 measure, run once in short mode, shows no missed instant from this cause.
- The recurring model's assumption A-3 and any spec text that assumed it are listed in the Notes for the owner to change with refiner-requirements. This story does not edit the specs.

## Notes

Status: not started
