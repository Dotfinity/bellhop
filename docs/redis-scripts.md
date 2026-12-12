# Redis script rules

The Redis store makes each state change with one Lua script. Every script of the store is a file under `src/Bellhop.Redis/Scripts`, embedded in the assembly, and follows these rules.

This page is for anyone who changes the store's scripts, or audits what they may do on a server. [Redis key layout](redis-key-layout.md) lists the keys the scripts read and write, and the commands they send.

## Time comes from the caller

ARGV[1] is the time of the store call, read with one TIME from the server that runs the script, as a decimal string of microseconds. A script never calls TIME and never uses a node's clock, so it is deterministic. Run twice on the same data with the same KEYS and ARGV, it makes the same writes and returns the same reply.

The exceptions are times the store contract has a node give:

- The dashboard API keys' times come from the calling node, as that node's clock decides whether a key authenticates. `create-api-key` stores the creation and expiry it is given, and `expire-api-keys` judges the expiries by the time it is given in ARGV[2], each still with the call's time in ARGV[1].
- The node samples carry the times their nodes took them. `write-node-sample` stores the time it is given as its score, and `remove-node-samples` judges the samples by the time it is given in ARGV[2].
- `record-launch` stores the launch time it is given, inside a record it never reads.

## Every key is declared

- Every key a script reads or writes is in its KEYS, and all KEYS of one call share one hash tag, `_shared`. [Composing a key](redis-key-layout.md#composing-a-key) shows how a key's name is built.
- The KEYS are the keys of one namespace or store-wide keys. A script that [spans store-wide keys](#spanning-store-wide-keys) may take both, and no call takes the keys of two namespaces.
- A script builds no key name of its own. So the store reads what it needs to name a call's keys first, and the script checks that what it was given still holds.

## Spanning store-wide keys

Some scripts must check or change store-wide state atomically with a namespace's keys, such as a claim that counts a concurrency key's running jobs across every namespace. Such a script is declared to span store-wide keys where the store loads it: its KEYS hold one namespace's keys and store-wide keys, and no other script's may.

Every key of the store has the one hash tag, so such a call is in one slot and atomic on every topology, a Cluster included.

These are the spanning scripts. The store-wide keys they name are the rows without a namespace in the [key table](redis-key-layout.md#keys).

- `claim-job` reads the processing controls, the queues' running counts, the throttles, the concurrency counters and the rate-limit starts. It enters the key it takes in the concurrency keys held. Both happen in the step that claims.
- `end-runs` frees a run's slot in the running counts and its concurrency counter, and takes the key out of the concurrency keys held as its last run ends, in the step that ends it. In the same step it also logs the dead letters and failed attempts it makes in the store-wide alert logs, and counts the failure rates.
- `write-recurring` reads and writes the register of recurring job names, unique across the store, in the step that adds or removes a recurring job. It reads the maintenance pause in the step that triggers one. In the same step it also logs the misses and occurrence starts it makes in the store-wide alert logs.
- `decide-occurrences` logs each occurrence it starts in the store-wide alert log of occurrence starts, in the step that starts it.
- `recreate-run` counts a re-created run again in the running counts, its concurrency counter and the concurrency keys held, in the step that writes its record.
- `create-jobs` and `record-heartbeat`, like `write-recurring`, record the store's namespace in the register of namespaces in the step of its first create, heartbeat or recurring job write, so that write stays one script. A store's later calls of the three leave the register out of their KEYS.

Every other script keeps to one side: the layout, control, throttle and notification scripts to store-wide keys, the rest to their namespace's.

## Reading first

A script answers `STALE` when what the store read to name its keys has changed, such as:

- a unique key's holder;
- the sequence number a create named its id slots from;
- the tags a tag is added to;
- the live nodes;
- the continuations and batches a transition resolves;
- a recurring job's waiting and active occurrences;
- the record of the alert rule version an evaluation read.

The script has then changed nothing but [the generation marker](#the-generation-marker) and [the reset record](#the-reset-record). The store reads again and calls it again, in the same store call with the same time, and changes nothing in between.

## Resolution in the same step

A script that makes a job Succeeded, DeadLettered or Cancelled, or removes one (`end-runs`, `cancel-job`, `remove-jobs`), does this before it returns:

- It resolves the job's awaiting continuations, all the way down a cancellation.
- It moves the batch of a member by its counts, releasing the batch continuations its new state releases.

The store reads first, a level of the tree at a time: each awaiting continuation's queue, priority, condition and unique key and its own awaiting continuations, and each batch's awaiting continuations. It passes them to the script, which checks every set it was told about still holds exactly what was read.

`requeue-job` counts a requeued member as unfinished in its batch again. `create-jobs` decides a continuation's state from its parent's in the step that stores it, and creates a batch and its jobs in one call.

## Shared parts

Code several scripts share is a part under `src/Bellhop.Redis/Scripts/Parts`, embedded in the assembly. A script that uses one begins with it, so what the server runs and the SHA1 it is called by are the part's source followed by the script's.

<details markdown="1">
<summary>Each part, and the scripts that begin with it</summary>

Every script begins with `Parts/common.lua`, before any other part. It defines `int`, which formats a number as the decimal string every number is stored and returned in.

A script that uses several of these parts begins with them in this order:

1. `Parts/generation.lua` reads the generation marker. It comes first in `claim-job`, `renew-lease`, `end-runs`, `write-recurring`, `decide-occurrences`, `generation` and `recreate-run`.
2. `Parts/resolve.lua` is the resolution described under [Resolution in the same step](#resolution-in-the-same-step). It begins `cancel-job` and `remove-jobs`, and follows `Parts/generation.lua` in `end-runs`, `write-recurring`, `decide-occurrences` and `recreate-run`.
3. `Parts/outcome.lua` records a recurring job's last outcome and keeps its active set. It follows `Parts/resolve.lua` in the scripts that finish or cancel jobs, and begins `requeue-job`.
4. `Parts/cancel.lua` cancels a job from a record of its keys, as `cancel-job` does. It follows the parts before it in `cancel-job`, the two recurring scripts and `recreate-run`.
5. `Parts/create.lua` writes a new job from its create record. It begins `create-jobs`, and follows the parts before it in the recurring scripts.
6. `Parts/alert.lua` logs the events alert rules watch and counts the failure rates. It follows the parts before it in `end-runs`, and comes before `Parts/occur.lua` in the recurring scripts.
7. `Parts/occur.lua` decides a recurring job's occurrences. It comes last in the recurring scripts.

`Parts/notify.lua` checks the notification lease and writes deliveries as their cooldowns decide. It begins `publish-notification-rules`, `write-notification-delivery` and `evaluate-notification-rule`.

</details>

## The generation marker

The generation marker reveals a flush or a rollback. Each namespace has one, in the `generation` row of the [key table](redis-key-layout.md#keys).

A script that begins with `Parts/generation.lua` reads it before its own effect, and takes the part's four arguments last:

1. the KEYS position of the namespace's generation hash;
2. the KEYS position of its reset record;
3. the last marker value the node saw (`''` for none);
4. `1` when the node runs the worker (`''` otherwise).

It answers `{the generation read, its own reply}`. The read is the marker, the reconciling value and the last reset (`''` when absent), and what the part wrote: `initialised`, `reset` or `''`.

The part writes only for a worker, in the same step as the read:

- A missing marker of a node that saw none becomes the first marker, 0, flagged as reconciling, with the call's time as `last-reset`.
- A missing marker, or one older than the value seen, flagged or not, becomes the call's time, or one more than the value seen when the server's clock is behind it. That value is written as the marker, the reconciling value and `last-reset`. In the same step the part records the reset as unacknowledged in the reset record (`state` `unacknowledged`, `reset` the new value, `acknowledged-at` removed), so a reply lost after the script ran cannot hide it.
- The first marker and a join record nothing.

While the marker is missing or flagged:

- `claim-job` claims nothing (for one given job it answers `RECONCILING`);
- a trigger of `write-recurring` loses as it does to another write;
- `decide-occurrences` answers `RECONCILING` and starts, creates and skips nothing;
- `renew-lease`, `end-runs` and the other recurring writes act as usual.

`renew-lease` answers `MISSING` in place of a deadline, and `set-job-progress` answers `MISSING` in place of 0, when the job's hash does not exist. These are the only answers after which the store may run `recreate-run`.

The `generation` script does one of three things:

- `read` reads the marker.
- `advance` moves an unflagged marker that still holds the value the node saw to the call's time, leaving `last-reset`.
- `clear` removes the flag while the marker still holds the value the node reconciles.

The node decides by the server's clock: a worker clears once it has re-seeded and `LeaseDuration` has passed since its re-seeding started, and advances a marker unchanged for `RecurringReconcileInterval`.

<details markdown="1">
<summary>How a script tells that the store was reset since a run's claim</summary>

The part's `resetSince` tells a script that acts on a run whether the store was reset since the run's claim, on its own read. It holds when:

- the marker is missing or flagged;
- the marker was replaced or written by that read;
- the marker is older than the marker the claim read;
- the marker has a `last-reset` later than the one the claim read;
- or the node reports that it detected, joined or initialised a reconciliation since the claim.

</details>

<details markdown="1">
<summary>Restoring the layout version after a reset</summary>

A reset also erases the layout version in `{_shared}:store`. No other write records it again before a start migrates, so every node would report the store's schema as version 0 until then.

So when a reply starts a reconciliation on a worker node (a reset, a first marker or a join), the node runs `restore-layout` before the call returns. The script records the version the node expects only where the field is missing, and leaves a present one, older or newer, for a migration to judge. The [command baseline](redis-key-layout.md#commands) has no HSETNX, so the script reads the field first.

A restore that fails is logged (`LayoutVersionNotRestored`) and runs again with the node's next duties, at a claim or a heartbeat. Once one succeeds, the node runs it no more until its next reconciliation starts.

</details>

## The reset record

`reset-record` keeps `{_shared}{<namespace>}:reset`, the `reset` row of the [key table](redis-key-layout.md#keys), once the generation part wrote it. The script does one of two things, `check` or `acknowledge`.

`check` is run after each node heartbeat by a worker node that remembers a reset it detected, with that reset's value. It answers:

- `rewritten`, after it wrote the record again as unacknowledged, when the record is missing or holds an older reset (a loss no node detected);
- `acknowledged`, when the record holds that reset or a later one, acknowledged, and the node forgets the reset;
- `unacknowledged` otherwise.

`acknowledge` is run by the dashboard's acknowledgement (`POST {path}/api/store/reset/acknowledge`, where `{path}` is the path the dashboard is mapped at, from any node) with the reset the operator saw. It answers:

- `none` without a record;
- `other` when the record holds another reset;
- `already` when it is acknowledged;
- `acknowledged` otherwise, after it set `state` to `acknowledged` and `acknowledged-at` to the call's time.

Every answer carries the record's `state`, `reset` and `acknowledged-at` as the call read or left them. An acknowledgement covers every reset recorded before it, as the record is one per namespace.

## Re-creating a run's record

A node remembers every run it claimed, by lease token, until an end of the run gets a reply. It remembers:

- the job's hash as the claim script left it;
- the marker and `last-reset` the claim read;
- the lease deadline as last renewed.

When a lease renewal or a progress write of such a run answers `MISSING`, the store runs `recreate-run` in mode `run`. The script re-creates the run while all of these hold:

- the hash is still missing;
- the marker is missing or flagged;
- `resetSince` holds;
- the run's lease deadline has not passed by the call's time.

It writes the hash again from the claim: Processing under the run's token, with its lease renewed (a progress write keeps the deadline) and `changed` the call's time. It puts the job back in every structure a Processing job is in, each a row of the [key table](redis-key-layout.md#keys):

- `leases`, `state:processing` and the node's working list;
- `{_shared}:running`, its concurrency counter and `long-running`;
- `queues`;
- the index entries the create script files a job under (`jobs`, its queue's and its name's index, its tags and its correlation id, with its entries set);
- for an occurrence's job, its record in the occurrences hash (`1:<the job's creation>:<id>:`, as the hash does not keep the occurrence's time) and the active set.

Its answer is one of:

- `PRESENT` when the hash exists. The store renews or writes once more.
- `REFUSED` when the conditions do not hold or an active holder keeps the unique key. The renewal answers no deadline and the progress write false, as for a run that no longer holds the job.
- `{the new deadline, {} or {the cancelled holder's id, cancel.job's reply}}`.

<details markdown="1">
<summary>What a re-created run leaves out, and why it needs no counter</summary>

The script leaves out what the reset erased with nothing to restore it from, or what is stale:

- the history (empty until the run ends);
- `batch`, `parent` and `condition`;
- the progress fields, `cancel` and the `detached:` fields;
- the rate-limit start;
- the secondary index entries other than tags and correlation id.

It needs no counter. A counter the reset erased starts again above every number given before (`sequence`), so no job created later takes the run's id, and no later occurrence counts as earlier than its own.

</details>

<details markdown="1">
<summary>A re-created run that has a unique key</summary>

A run with a unique key takes it back. What the script does depends on the key's holder:

- A holder that is Scheduled, Enqueued, Awaiting or Unroutable was created during the pause and never ran. It is cancelled in the same script, with reason `DuplicateAfterReset`, through `Parts/cancel.lua` with the cancel record and resolution block `cancel-job` builds.
- A finished or missing holder gives the key up.
- A Processing or Failed holder, still active and not one to cancel, keeps it. The script refuses the re-creation (`REFUSED`), writing nothing but the generation marker and the reset record. So the run is treated as any run whose record is gone, and two active jobs never hold one key.

A Processing or Failed holder comes about in this order: an erasure outside a reset (a delete by hand or an eviction) took the run's hash, the holder was then claimed while the store was Ready, and the reset that let the run re-assert came after.

The store reads the holder first and passes it. The script answers `STALE` when the key's holder or what the cancellation resolves changed since, and the store reads again.

</details>

Mode `outcome` runs when such a run ends by success, failure or cancellation and finds the hash missing. A hand-back at shutdown writes nothing. While the hash is still missing and `resetSince` holds, the script writes a minimal record from the claim, with the end's parameters:

- the state: Succeeded, DeadLettered for any failure, never retried, or Cancelled;
- one history entry from Processing that names the finishing node and reason `RecreatedAfterReset`, with a failure's details;
- the state's index and finished set;
- the index entries above;
- the state's expiry on the hash and history.

The record holds no unique key or concurrency slot, and keeps no lease fields, result, continuation, batch, occurrence outcome, alert event or failure-rate count.

Its answer is one of:

- `PRESENT`, after which the run ends as usual;
- `REFUSED`, after which the end is refused as for a stale token;
- the record's fields and values.

## Loading scripts

The store calls a script with EVALSHA and the SHA1 of its source. When the server answers NOSCRIPT, after a restart, a failover or SCRIPT FLUSH, the store sends EVAL with the source, which caches it on that server again, and goes back to EVALSHA on the next call.

## The Lua subset

Scripts use the common subset of Lua 5.1 and 5.4:

- no `bit`, `cjson`, `cmsgpack`, `redis.replicate_commands` or `redis.setresp`;
- no `unpack` or `table.unpack`, `setfenv`, `getfenv`, `loadstring` or `load`;
- no `goto`, `//`, bitwise operators, `utf8` or `string.pack`.

A command name is a string literal in `redis.call('NAME', ...)` or `redis.pcall`.

## Numbers as strings

Every number passed to a script is a decimal string in ARGV, and a script stores and returns numbers as decimal integer strings, never floats: Lua 5.1 and 5.4 print a float differently.

## Bounded work

A call touches a bounded number of entries, never one proportional to the store's size. A script has no loop over a whole set or list, and a loop is bounded by a count passed in ARGV, at most 500.

Some loops are bounded by what one job, one batch or one call holds instead, as the contract makes each one step.

<details markdown="1">
<summary>The loops bounded by what one job, one batch or one call holds</summary>

- A bulk create, a chain or a batch stores all of its jobs in one call, as the contract makes it all or nothing.
- A requeue writes a finished job's hash, history and log anew without their expiry.
- A run that replaces a job's parameters removes the old ones from its hash.
- A transition resolves every awaiting continuation of the job it finishes or removes, all the way down, and every batch continuation its batch releases or cancels.
- A batch's removal removes all of its members.
- A trigger decides all of its occurrences, up to a RunAll job's MaxRunAllOccurrences, as the contract makes the write one step.
- A recurring script reads the recurring job's waiting occurrences and its started ones whose job is unfinished, which its jobs in flight bound.
- An evaluation of an alert rule fires at most MaxFirings (up to 1,000) events or lost nodes of each kind it reads and the condition's subjects the store read.
- A digest pass removes the capped subjects of each rule cooldown it ends.
- `mark-unroutable` compares every live node of the namespace the store read, which the deployment's nodes bound.
- `expire-api-keys` marks every Active dashboard API key of the namespace whose expiry has come. It reads them with ZRANGEBYSCORE without LIMIT, as the contract makes the marking one step. The keys operators created bound the read.
- `page-names` searches a set of names in as many steps as the count of its members has bits, each comparing the cursor with one name byte by byte.
- `record-launch` finds the launches past the newest it keeps with one ZRANGE whose LIMIT offset is the number it keeps, at most 10,000, and removes them with one ZREMRANGEBYSCORE. That is one launch when every call keeps the same number, and at most the 10,000 a call may keep when a call keeps fewer than the one before.

</details>

## Next steps

- [Redis key layout](redis-key-layout.md): every key, its type and what it holds.
- [Commands](redis-key-layout.md#commands): the commands the store and its scripts may send, and an ACL user for them.
- [After a Redis reset](stores/redis-reset.md): what an operator sees and does when the generation marker reveals a reset.
