# ST-136 — Simplify the store contract

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** should · **Depends on:** ST-133 · **Kind:** refactor

## Context

`IJobStore` had 98 members. It gained one each time a caller needed a slightly different read or write, so many are the
same operation: Redis already ran 25 of the 26 job writes through 13 scripts. Every store implements each duplicate, and
some force callers into workarounds. The owner accepted breaking changes, so this lands before 1.0.0 freezes the API. It
replaces the "keep" decision in row 2 of `simplification-backlog.md`.

A merge must remove a rule, a round trip or a repeated contract. One that makes a store longer or a call harder to
understand is dropped, and Notes say why.

## Acceptance criteria

- One member ends a run, creates jobs, and removes expired jobs and batches.
- No member exists that only tests call, unless Notes say what it proves that nothing else can.
- Two reads that differ only in a filter, order or limit are one member, or Notes say why not.
- No feature is lost. No table, column, Redis key or JSON API field changes.
- Every rule that moves into a store has a conformance check that runs on all five.

## Notes

Status: in progress

### Part 1

1. **`EndRunAsync` replaces `MarkJobSucceededAsync`, `MarkJobFailedAsync`, `MarkJobCancelledAsync` and `ReleaseJobAsync`.**
   - `RunOutcome` checks its arguments once, where the stores each repeated the checks.
   - A requested cancellation now takes precedence over a retry, a timeout and a hand-back inside the store's write.
     Before, the store refused those and the node had to call again to cancel. Those second calls are gone from
     `ClaimLoop` (a failed run and a shutdown) and `InlineRunner`. The answer says which state the job was left in.
   - The SQL statements are unchanged. A store runs the outcome's statement and then the cancellation's, which finds the
     run still held only when a request refused the first. The other order would lose a request that arrives between the two.
     Redis has one new rule in `end-runs.lua`, whose record of an end now carries the cancelled transition.
   - When a Redis reset erased the run's record, a retry is answered as DeadLettered, which is what the store writes.
   - The plan suspected that a timed-out last attempt was mishandled in inline runs. It is not: inline runs never record
     the Timeout reason.
   - An unrepresentable retry time is now reported on the parameter `outcome`, not `retryDelay`.
2. **Four reads that only tests called are gone.**
   - `GetOccurrencesAsync` and `GetNodeSamplesAsync` now name the limited reads the dashboard uses: a recurring job's latest
     occurrences with what their jobs did, and the samples of named nodes. `GetApiKeysAsync` and
     `GetNotificationDeliveriesAsync` are gone; `GetApiKeyPageAsync` and `GetLatestNotificationDeliveriesAsync` remain.
   - Checks that used a removed read as their reference compare with what the store answered when it wrote, or with the
     read by name, so none compares a read with itself. Tests that need everything use the internal `StoreReads` helpers.
   - Redis lost the handling of samples that share one time: the read is of one node now, which has one sample of a time.
   - **`GetRecurringMissesAsync` stays**, although production never calls it. A miss's counts, times and reason are readable
     through nothing else: an alert carries only the job's name. Without it no check could tell what an outside store keeps.
3. **`CreateNotificationDeliveryAsync` and `CreateRuleNotificationDeliveryAsync` are gone.** Only tests called them; a node
   creates deliveries by evaluating a rule.
   - The cooldown checks now fire a rule through `EvaluateNotificationRuleAsync`, so they prove the path a node takes. A
     recorded miss of a recurring job is the event, since its subject is a name the check picks and one job can miss many
     times (`RuleFirings`). Every rule of the cap, the duplicates and the digest is still proven one at a time, races
     included, and so is the random run against the reference model.
   - Gone with the members: the check that a delivery created as given is outside every cooldown, and the argument checks of
     a firing. Evaluation checks its own arguments, and its subjects come from names the store already checked.
   - `NewNotificationDelivery` is removed and `NotificationFiring` is internal. The cooldown rules are now described on
     `EvaluateNotificationRuleAsync`.
   - Tests can no longer store a subject with a line break, which no name a store takes can hold. The message tests cover
     how one is written.
4. **`GetRecurringJobsAsync(after, maxCount)` replaces `GetRecurringJobPageAsync`.** A null `maxCount` reads every job. The two
   contracts described one read, but for the limit.
   - The plan moved the startup check of recurring job names after the migration, to drop PostgreSQL's reading of columns a
     schema does not have yet. That is not done: REQ-12 says a node that will fail a startup check never migrates the shared
     store, and a property test proves it. So a read with no limit still works before the migration, and PostgreSQL keeps a
     statement for it.
   - Redis reads all from the set of names rather than the pages' index, which misses a job an earlier layout wrote.
5. **`WriteRecurringJobAsync` adds a job too (`RecurringJobWrite.Add`), replacing `AddRecurringJobAsync`.** Redis already ran both
   through one script, and each SQL store repeated the transaction, the lock and the skips. The add now answers the job as
   stored, with its version. The message for a name another namespace holds is written once, not five times. An add of an
   invalid job names the parameter `write`.
6. **`ExpireApiKeysAsync` is gone: a key is expired once its date has passed (`ApiKeyInfo.StateAt`).** Requests already decided so;
   the mark only fed the key list, and reading the list wrote to the store.
   - `RevokeApiKeyAsync` takes the calling node's time and ends an active key for good: as Revoked, or as Expired when its
     expiry has passed. One atomic step decides, where the dashboard made two calls. The first version wrote nothing for an
     expired key, so a node whose clock was behind still accepted a key an operator had just revoked; a security review of
     the commit found it.
   - A key an earlier release marked Expired still reads as expired. An earlier release running beside this one still marks.
   - Expiry is no longer final when a node's clock is set back: the list then shows the key active again, as requests with a
     key nobody had listed since its expiry always did.
   - The SQL index `api_keys_expiring` has no reader left. Removing it needs a migration, so it waits for the next one. Redis
     lost its one script that read a set without a limit; the revoke reads the expiry from `api-keys:expiring`.
7. **`HoldNotificationLeaseAsync(node, duration)` replaces `TakeNotificationLeaseAsync` and `RenewNotificationLeaseAsync`.** It
   extends the lease the node has, or takes it when it is free.
   - The plan gave it the token too. It needs none: node ids are unique to each running instance, which the duty already relied
     on to find a take whose answer was lost. The answer's token tells whether the hold was unbroken.
   - `NotificationDuty.FindLostTakeAsync` is gone (row 11b of the backlog): the node's next pass gets that lease. A node that
     stops before that pass leaves the lease to expire, so the next holder starts up to one LeaseDuration later.
   - An expired lease still always gets a new token, so a write prepared under the old one cannot land.
8. **`CreateJobAsync` takes the application's transaction, replacing `CreateJobInTransactionAsync`.** Its contract was "exactly as
   `CreateJobAsync`, but through the transaction", and the client chose between two calls with one meaning. A null transaction
   is a write of its own. The client still refuses a transaction on a store without the capability before it reaches the store,
   and the conformance suite checks that such a store refuses one, so none can silently ignore it.
9. **Every create refuses a duplicate the same way.** Under `DuplicatePolicy.Error` a held key makes the store throw
   `DuplicateJobException` with nothing stored. Before, one member answered Duplicate and left the refusal to the caller, one
   threw, and a chain or a batch answered with a list cut off at the refused job, which the client recognised by its shape.
   `BatchCreation` always has an id and a state now. A refusal leaves the application's transaction usable, which a new
   conformance check proves on the three SQL stores.

The interface went from 98 members to 84. They are now in the order of a job's life, then queues, throttles, recurring jobs,
nodes, alerts and the dashboard; a new member goes with its kind, not at the end.

### Stopped

- **`RemoveExpiredJobsAsync` and `RemoveExpiredBatchesAsync` stay two members.** In one call, a failure of the batches after the
  jobs committed would lose the answer, and a node logs each job retention removed exactly once. A call that takes batches only
  when no job has expired would never reach them on a store where jobs expire all the time. So nothing joins them either: the
  removals of misses and of node samples stay as they are.
- **One member for every create.** The plan merged the remaining forms (many jobs, a continuation, a chain, a batch) into
  `CreateJobsAsync(NewJobs)`. Read side by side, the forms share no more than a dispatch to the methods each store has today:
  they lock different rows, resolve different states and answer different things. One contract would have said "for a chain" or
  "for a batch" in most sentences, with an answer whose fields belong to one form each. That is a bag of options, not a
  simplification.
