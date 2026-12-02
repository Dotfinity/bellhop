# Redis key layout

**Layout version 1**

This page is the contract between the Redis store (the Bellhop.Redis package) and the data it keeps on the server: every key the store writes, its Redis type and what it holds, the rules every script of the store follows, and the commands the store sends. Operators read it to inspect, back up or migrate a store; the store's tests check it, so a key the page does not list fails them.

The layout has a version, which is the Redis store's schema version. The store keeps it in the `layout` field of the store hash (below). When a node starts with `Bellhop:AutoMigrate` on, its default, it records the version it expects, and migrates an older one; with it off, a layout more than one version behind fails the start with a message that points here, and so does a layout newer than the node knows. Until the first release of Bellhop.Redis, the layout-1 rows of the job lifecycle structures may still be refined by the changes that first write them; after it, a change to a row is a new layout version.

## Composing a key

Every key is the prefix, a hash tag in braces, a colon and the rest:

```
<prefix>{<namespace>}:<rest>     a key of one namespace
<prefix>{_shared}:<rest>         a store-wide key, of no namespace
```

- `<prefix>` is `RedisStoreOptions.KeyPrefix`, `bellhop:` by default: 1 to 64 printable ASCII characters with no space and no brace. Applications with different prefixes on one server do not see each other's keys.
- `<namespace>` is the node's `Bellhop:Namespace`, `default` by default. Redis Cluster hashes a key by the text in its first braces, so all keys of a namespace are in one hash slot, and one script may touch any of them. Two namespaces have two tags, so their keys never meet.
- `_shared` is the tag of the store-wide keys. A namespace starts with a letter, so `_shared` is never one.
- Every other part of a key name, such as a queue name, a node id, a job name, a tag, a unique key or a recurring job name, is encoded before it goes into the name: `%` becomes `%25`, `:` becomes `%3A`, `{` becomes `%7B` and `}` becomes `%7D`, and nothing else changes. A part then never holds a colon or a brace, so two parts cannot run into each other (a queue `a:working:b` is not the working list of queue `a`) and no part changes the hash tag. A namespace and a job id need no encoding, as they hold none of these characters. In the table below, a placeholder other than `<prefix>` stands for the encoded part.

The store uses database 0 only. A connection string that names another default database fails the host's start; on a multiplexer the application shares with the store, the store uses database 0 whatever its default. The store never sends SELECT. When an application shares its multiplexer with the store and uses another database on it, StackExchange.Redis itself sends SELECT on that connection to switch between the application's database and database 0 around the store's commands.

## Keys

Times are whole microseconds since the Unix epoch, from the server's clock. A sorted-set score that is a time is exact: such numbers stay below 2^53. A job's sequence number is its place in its namespace's creation order, and every index of jobs is scored by it, so an index pages in creation order. Every member of a set, sorted set or list below is a job id, unless its row says otherwise. Placeholders are in angle brackets; the only braces are the hash tag's.

The rows of the job lifecycle structures were refined by the change that first writes them, within layout version 1, as this page allows: the ready list is one per queue and priority, the indexes are scored by sequence number, tags are entries of the secondary index, a sorted set, the NextRunAt set holds the Active recurring jobs only, the node records are kept 31 days for the rules that watch lost nodes, and the rows from `sequence` to `alert-rate:<name>` below that the first page did not have were added.

| Pattern | Type | Score or value | Written by |
|---|---|---|---|
| `<prefix>{<namespace>}:sequence` | string | the namespace's last job sequence number, changed only by INCR in the create script | the create script |
| `<prefix>{<namespace>}:job:<id>` | hash | one job: its fields, as "The job hash" below lays them out | job lifecycle scripts |
| `<prefix>{<namespace>}:job:<id>:history` | list | the job's transitions, oldest first, each a packed list (below) | job lifecycle scripts |
| `<prefix>{<namespace>}:job:<id>:entries` | set | members: the index sets that list the job, each as the rest of its name after the hash tag and colon, such as `queue:mail:jobs`, and the job's runs in the sets of outcomes, as `run:<claim>:<outcome>`; it never expires, so retention can trim those sets once the job's hash has expired | the create, index and add-job-tag scripts, and the scripts that end a run |
| `<prefix>{<namespace>}:job:<id>:log` | list | the job's captured log lines, oldest first, each a packed list (below), and, once the log is marked truncated, the entry `truncated` after the last of them | the append-job-log script |
| `<prefix>{<namespace>}:job:<id>:result` | hash | the result of the job's last success: fields `json` and `size`, or `size` and `dropped` ("1") for a result dropped for its size | the scripts that end a run |
| `<prefix>{<namespace>}:job:<id>:continuations` | sorted set | the job's continuations that await it; score: the continuation's sequence number. A continuation leaves it when the job's outcome, a cancellation or a deletion moves it; it never expires, so retention can cancel what still awaits once the job's hash has expired | the create script, and the scripts that finish, cancel or remove jobs |
| `<prefix>{<namespace>}:queue:<queue>:ready:<priority>` | list | ids of the queue's enqueued jobs of the priority (a decimal integer), in the order they entered Enqueued: the claim takes from the head, a job entering Enqueued goes to the tail | job lifecycle scripts |
| `<prefix>{<namespace>}:queue:<queue>:priorities` | sorted set | members: the priorities, as decimal integers, that have a ready list; score: minus the priority, so the highest comes first | job lifecycle scripts |
| `<prefix>{<namespace>}:queue:<queue>:working:<node>` | list | ids a node claimed from the queue and is processing | claim scripts, and the scripts that end a run |
| `<prefix>{<namespace>}:scheduled` | sorted set | score: the job's due time | job lifecycle scripts |
| `<prefix>{<namespace>}:retry` | sorted set | score: the time of the job's next attempt | job lifecycle scripts |
| `<prefix>{<namespace>}:leases` | sorted set | score: the deadline of the job's lease | claim and lease scripts |
| `<prefix>{<namespace>}:enqueued` | sorted set | the enqueued jobs; score: the time the job last entered Enqueued | job lifecycle scripts |
| `<prefix>{<namespace>}:cancel-requested` | sorted set | the processing jobs whose cancellation was requested; score: the job's sequence number | the cancel script, and the scripts that end a run |
| `<prefix>{<namespace>}:state:<state>` | sorted set | index of the jobs in the state (`scheduled`, `enqueued`, `processing`, `succeeded`, `failed`, `dead-lettered`, `cancelled`, `awaiting` or `unroutable`); score: the job's sequence number | job lifecycle scripts |
| `<prefix>{<namespace>}:finished:<state>` | sorted set | the jobs in a finished state (`succeeded`, `cancelled` or `dead-lettered`), which retention removes; score: the time the job entered the state | job lifecycle scripts |
| `<prefix>{<namespace>}:queues` | set | members: the names of the queues jobs of the namespace were created in, as they are; the queue depths read the ready lists of each | the create script |
| `<prefix>{<namespace>}:jobs` | sorted set | index of every job of the namespace, which the jobs list pages through when a query names no other index; score: the job's sequence number | job lifecycle scripts |
| `<prefix>{<namespace>}:queue:<queue>:jobs` | sorted set | index of the queue's jobs; score: the job's sequence number | job lifecycle scripts |
| `<prefix>{<namespace>}:name:<name>:jobs` | sorted set | index of the jobs of a job name; score: the job's sequence number | job lifecycle scripts |
| `<prefix>{<namespace>}:unroutable:<name>` | sorted set | the Unroutable jobs of a job name; score: the job's sequence number | job lifecycle scripts |
| `<prefix>{<namespace>}:index:<index>:<value>` | sorted set | the secondary index's entries of an index and a value, a job's tags under the index `tag` and its correlation id under `correlationId` among them; score: the job's sequence number, and for an id the store never gave (the index does not check the job exists) its first ten characters counted in base 39 minus 2^53, below every sequence number, so the set's order is the ids' ordinal order within each kind | the create, index and add-job-tag scripts |
| `<prefix>{<namespace>}:runs:<outcome>` | sorted set | the runs that ended with the outcome, `succeeded` or `failed` (an attempt that failed or was interrupted), which the recent counts count; members: the runs' lease tokens; score: the time the run ended. The job's entries set records each as `run:<claim>:<outcome>`, so the job's removal takes it out | the scripts that end a run |
| `<prefix>{<namespace>}:batch-sequence` | string | the namespace's last batch sequence number, changed only by INCR in the create script | the create script |
| `<prefix>{<namespace>}:batch:<id>` | hash | one batch: fields `seq` (its batch sequence number), `name`, `state` (the decimal value of BatchState: 0 Open, 1 Succeeded, 2 Completed), `created` (a time), `members` (the members it was created with), and the counts of its stored members, `succeeded` and `unfinished`, which every script that finishes, requeues or removes a member changes | the create script, and the scripts that finish, requeue or remove jobs |
| `<prefix>{<namespace>}:batch:<id>:members` | sorted set | the batch's stored members; score: the member's sequence number | the create script, and the scripts that remove jobs |
| `<prefix>{<namespace>}:batch:<id>:continuations` | sorted set | the batch's continuations that await it; score: the continuation's sequence number | the create script, and the scripts that finish, cancel or remove jobs |
| `<prefix>{<namespace>}:batches:finished` | sorted set | the batches that completed or succeeded, which retention removes; members: batch ids; score: the batch's sequence number | the create script, and the scripts that finish or remove jobs |
| `<prefix>{<namespace>}:recurring:<name>` | hash | one recurring job's definition, as "Recurring jobs" below lays it out, with the `version` its latest write gave it | the write-recurring script |
| `<prefix>{<namespace>}:recurring` | sorted set | members: the names of the Active recurring jobs that have a NextRunAt; score: the job's NextRunAt, so the due jobs are one range read | the write-recurring script |
| `<prefix>{<namespace>}:recurring-jobs` | set | members: the names of every recurring job of the namespace | the write-recurring script |
| `<prefix>{<namespace>}:recurring-version` | string | the last version a write gave a recurring job of the namespace, changed only by INCR in the write-recurring script | the write-recurring script |
| `<prefix>{<namespace>}:recurring:<name>:occurrences` | hash | the occurrences of the recurring job with the name, kept after the job is removed: field the occurrence's id, value its record; and, while one waits, field `job:` and its id, value the job it starts with, packed | the recurring scripts |
| `<prefix>{<namespace>}:recurring:<name>:waiting` | sorted set | the waiting occurrences of the recurring job with the name; members and score: the occurrences' ids | the recurring scripts |
| `<prefix>{<namespace>}:recurring:<name>:active` | sorted set | the started occurrences of the recurring job with the name whose job is stored and unfinished, Unroutable included; members and score: the occurrences' ids | the recurring scripts, and the scripts that finish, cancel or requeue jobs |
| `<prefix>{<namespace>}:recurring:<name>:outcome` | hash | the last outcome of the recurring job with the name: fields `kind` (the decimal value of RecurringJobOutcomeKind), `occurrence` (its id), `scheduled` (its time), `job` (its job's id, when it has one), `skip` (the decimal value of RecurringOccurrenceSkipReason, for a skip) and `at` (when it was recorded) | the recurring scripts, and the scripts that finish or cancel jobs |
| `<prefix>{<namespace>}:recurring-waiting` | set | members: the names of the recurring jobs that have a waiting occurrence | the recurring scripts |
| `<prefix>{<namespace>}:occurrence-sequence` | string | the namespace's last occurrence id, changed only by INCR in the recurring scripts | the recurring scripts |
| `<prefix>{<namespace>}:miss-sequence` | string | the namespace's last miss record id, changed only by INCR in the write-recurring script | the write-recurring script |
| `<prefix>{<namespace>}:misses` | sorted set | the namespace's miss records; members and score: their ids | the write-recurring and remove-misses scripts |
| `<prefix>{<namespace>}:misses:recorded` | sorted set | the namespace's miss records, which retention removes; members: their ids; score: the time they were recorded | the write-recurring and remove-misses scripts |
| `<prefix>{<namespace>}:misses:records` | hash | the namespace's miss records: field the record's id, value the record, as "Recurring jobs" below lays it out | the write-recurring and remove-misses scripts |
| `<prefix>{<namespace>}:nodes` | sorted set | the node registry; members: node ids; score: the node's last heartbeat. A node whose last heartbeat is older than StaleNodeAge is removed by the next heartbeat of any node | heartbeat scripts |
| `<prefix>{<namespace>}:node-heartbeats` | sorted set | members: node ids; score: the node's last heartbeat, kept for 31 days after it (the longest NodeLostAfter and a day), also once the registry let the node go, for the rules that watch lost nodes | heartbeat scripts |
| `<prefix>{<namespace>}:node:<node>` | hash | one node's record: fields `heartbeat` (its last heartbeat), `names` (the job names it has handlers for, packed), `recurring` (its recurring jobs, packed as name and hash pairs) and `stopped` (when it stopped cleanly); it expires 31 days after the node's last heartbeat | heartbeat scripts |
| `<prefix>{<namespace>}:long-running` | hash | fields: node ids; value: how many LongRunning jobs the node is processing, an integer changed only inside scripts | claim scripts, and the scripts that end a run |
| `<prefix>{<namespace>}:unique:<key>` | string | the id of the job that holds the unique key; written only with SET NX PX, with an expiry of 100 years: the key lives as long as its job holds it, and the script that takes the job out of the active states deletes it | job lifecycle scripts |
| `<prefix>{<namespace>}:generation` | hash | fields `marker` (a forward-only value from the server's clock), `reconciling` (the marker being reconciled, absent otherwise) and `last-reset` (a time); one in every hash tag the claim scripts use | generation scripts |
| `<prefix>{<namespace>}:reset` | hash | the unacknowledged-reset record | generation scripts |
| `<prefix>{_shared}:store` | hash | field `layout`: the layout version, as a decimal string | the migrate-layout script |
| `<prefix>{_shared}:migration-lock` | string | the token of the node migrating the layout; set with SET NX PX 30000 | the migrating node; deleted by the release-migration-lock script |
| `<prefix>{_shared}:processing` | hash | the processing controls, shared by every namespace: field `maintenance` ("1" while the maintenance pause is on), `paused:<queue>` ("1" while the queue is paused) and `limit:<queue>` (the queue's concurrency limit), with the queue's name as it is | the processing-control script |
| `<prefix>{_shared}:running` | hash | fields: queue names, as they are; value: how many of the queue's jobs are processing, in every namespace, an integer changed only inside scripts | claim scripts, and the scripts that end a run |
| `<prefix>{_shared}:concurrency:<key>` | string | the number of running jobs of the concurrency key, an integer changed only inside scripts; shared by every namespace | claim and completion scripts |
| `<prefix>{_shared}:throttles` | hash | the throttle settings, shared by every namespace: field `max:<key>` (the concurrency key's Max) and `rate:<key>` (the rate limit, as the limit, the window in microseconds and `fixed` or `sliding`, separated by colons), with the key as it is | the throttle script |
| `<prefix>{_shared}:recurring-names` | hash | the register of recurring job names, which are unique across the store: field a recurring job's name, as it is; value the namespace that holds it | the write-recurring script |
| `<prefix>{_shared}:starts:<key>` | sorted set | the recorded starts of a rate-limit key while it has a rate limit; members: the lease tokens of the claims; score: the time of the claim. At most the limit's latest starts are kept | claim scripts |
| `<prefix>{_shared}:namespaces` | set | members: the namespaces whose stores wrote jobs, recurring jobs or nodes, which the alert rules read; the registration rides on a store's first create, recurring job write or heartbeat, which records the store's own namespace in its own script (a call that writes nothing leaves it to the next) | the create-jobs, write-recurring and record-heartbeat scripts |
| `<prefix>{_shared}:notifications` | hash | the store-wide notification state, as "Notifications" below lays it out: the notification lease (`token`, `node`, `expires`), the counters `tokens`, `deliveries`, `cooldowns`, `events` (the last alert event's position) and `versions` (the last rule version's id), changed only by HINCRBY, and `rates` (when failure rates began to be counted) | the notification scripts, and the scripts that log alert events |
| `<prefix>{_shared}:notification-rules` | hash | the rules last published: fields `node`, `at`, `rules` (packed, as "Notifications" below lays them out) and `name:<rule>` ("1") for each rule's name, as it is | the publish-notification-rules script |
| `<prefix>{_shared}:notification-deliveries` | hash | every notification delivery, as "Notifications" below lays it out: field the delivery's id, zero-padded to 19 digits, and the fields beside it | the notification scripts |
| `<prefix>{_shared}:notification-delivery-ids` | sorted set | every notification delivery; members: their ids, zero-padded to 19 digits; score: the id | the notification scripts |
| `<prefix>{_shared}:notification-deliveries:<state>` | sorted set | the notification deliveries in a state (`pending`, `sent`, `suppressed` or `failed`); members: their ids, zero-padded to 19 digits; score: the id | the notification scripts |
| `<prefix>{_shared}:notification-due` | sorted set | the pending notification deliveries; members: their ids, zero-padded to 19 digits, so ties are in id order; score: the time of the next attempt | the notification scripts |
| `<prefix>{_shared}:notification-tests` | hash | field: a published rule's name, as it is; value: the id of its latest test delivery, which a test request returns while it is pending | the notification scripts |
| `<prefix>{_shared}:notification-subject-cooldowns` | hash | the subject cooldowns: field a rule's name and a subject, separated by a NUL; value the id of the delivery that opened the cooldown and its end, separated by a colon | the notification scripts |
| `<prefix>{_shared}:notification-subject-cooldown-ends` | sorted set | the subject cooldowns, which a digest pass drops once their end has passed and they are closed; members: their fields in the subject cooldowns; score: their end | the notification scripts |
| `<prefix>{_shared}:notification-rule-cooldowns` | hash | the rule cooldowns not yet ended by a digest pass, as "Notifications" below lays them out, and field `rule:<rule>` (a rule's name, as it is), whose value is the id of the rule's latest | the notification scripts |
| `<prefix>{_shared}:notification-rule-cooldown-ends` | sorted set | the rule cooldowns not yet ended by a digest pass; members: their ids; score: their end | the notification scripts |
| `<prefix>{_shared}:alert-versions` | hash | the versions of the rules that watch events, as "Alert events" below lays them out: field the version's name, trigger, threshold and tolerance, packed; value its record | the evaluate-notification-rule script |
| `<prefix>{_shared}:alert-events:dead-letters` | sorted set | the dead-letters a rule version still has to read; members: the event's position, namespace and job id, separated by colons; score: the position | end-runs, and the evaluate-notification-rule script |
| `<prefix>{_shared}:alert-events:failures:<attempt>` | sorted set | the failed attempts of the attempt number a rule version still has to read; members: the event's position, namespace and job id, separated by colons; score: the position | end-runs, and the evaluate-notification-rule script |
| `<prefix>{_shared}:alert-events:misses` | sorted set | the records of missed instants a rule version still has to read; members: the event's position, namespace, miss record id and recurring job name, separated by colons; score: the position | write-recurring, and the evaluate-notification-rule script |
| `<prefix>{_shared}:alert-events:starts` | sorted set | the occurrence starts a rule version still has to read; members: the event's position, namespace, job id, occurrence id, lateness in microseconds and recurring job name, separated by colons; score: the position | the recurring scripts, and the evaluate-notification-rule script |
| `<prefix>{_shared}:alert-readers:dead-letters` | sorted set | the rule versions that read the dead-letters; members: their ids; score: the position each has read up to | the evaluate-notification-rule script |
| `<prefix>{_shared}:alert-readers:failures:<attempt>` | sorted set | the rule versions that read the failed attempts of the attempt number; members: their ids; score: the position each has read up to | the evaluate-notification-rule script |
| `<prefix>{_shared}:alert-readers:misses` | sorted set | the rule versions that read the misses; members: their ids; score: the position each has read up to | the evaluate-notification-rule script |
| `<prefix>{_shared}:alert-readers:starts` | sorted set | the rule versions that read the occurrence starts; members: their ids; score: the position each has read up to | the evaluate-notification-rule script |
| `<prefix>{_shared}:alert-marks:dead-letters` | sorted set | the dead-letters delivered for a rule name; members: the name and the event's position, separated by a NUL; score: the position | the evaluate-notification-rule script |
| `<prefix>{_shared}:alert-marks:failures:<attempt>` | sorted set | the failed attempts of the attempt number delivered for a rule name; members: the name and the event's position, separated by a NUL; score: the position | the evaluate-notification-rule script |
| `<prefix>{_shared}:alert-marks:misses` | sorted set | the misses delivered for a rule name; members: the name and the event's position, separated by a NUL; score: the position | the evaluate-notification-rule script |
| `<prefix>{_shared}:alert-marks:starts` | sorted set | the occurrence starts delivered for a rule name; members: the name and the event's position, separated by a NUL; score: the position | the evaluate-notification-rule script |
| `<prefix>{_shared}:alert-marks:nodes` | sorted set | the lost nodes delivered for a rule name; members: the name and the node's namespace, id and last heartbeat (`<namespace>:<node>@<heartbeat>`), separated by a NUL; score: the heartbeat, dropped 31 days after it | the evaluate-notification-rule script |
| `<prefix>{_shared}:alert-rate-totals` | hash | field: a job name, as it is; value: its ended attempts and failed attempts, in every namespace, since failure rates began to be counted, and the minute of their latest change, separated by colons | end-runs |
| `<prefix>{_shared}:alert-rate:<name>` | sorted set | a job name's ended and failed attempts at the end of each minute they changed in; members: the minute, the attempts and the failures, separated by colons; score: the minute's start. Those older than 30 days are dropped but the latest of them | end-runs |

Keys are created when they are first written: a store on layout version 1 with no job holds the store hash only.

### The job hash

A job's hash holds one field per value the job has; a missing field is one it does not have. Times are whole microseconds since the Unix epoch and durations are ticks, as decimal strings.

| Field | Value |
|---|---|
| `seq` | the job's sequence number |
| `name`, `queue`, `priority`, `payload` | as created |
| `state` | the state, as the decimal value of JobState: 0 Scheduled, 1 Enqueued, 2 Processing, 3 Succeeded, 4 Failed, 5 DeadLettered, 6 Cancelled, 7 Awaiting, 8 Unroutable |
| `created`, `scheduled`, `retry` | when it was created, the time it was scheduled for, the time of its next attempt |
| `enqueued`, `changed` | when it last entered Enqueued, when its latest transition was recorded |
| `attempt`, `max-attempts`, `retry-delays`, `timeout` | its attempt number, max attempts, retry delays (ticks, separated by commas) and timeout (ticks) |
| `unique`, `concurrency`, `rate-limit`, `long-running` | its unique key, concurrency key, rate-limit key, and "1" for a LongRunning job |
| `lease-owner`, `lease-token`, `lease-expires`, `claims` | the node holding its lease, the lease token, the lease's deadline, and how many times it was claimed |
| `cancel` | "1" once its cancellation was requested |
| `parent`, `condition`, `batch` | the job it continues, its continuation condition (the decimal value of ContinuationCondition), its batch |
| `traceparent`, `tracestate`, `correlation`, `tags` | its trace context, its correlation id and its tags (packed), in the order they were set, a tag its run added last |
| `progress`, `progress-message`, `progress-attempt`, `progress-at` | the latest progress its handler reported: the fraction as the round-trip text of a double, the message, the attempt and the store's time of the report |
| `log-size` | the sum of the sizes of its captured log's lines, in bytes, as the log limit counts them |
| `p:<key>` | each parameter: the field is `p:` and the parameter's key, the value its JSON |
| `detached:<token>` | the detachment of the attempt the claim with the lease token started: 0 Abandoned, 1 LeaseLost |
| `recurring`, `occurrence` | for a job a recurring job's occurrence started: the recurring job's name and the occurrence's id |

A packed list is each text as its length in UTF-16 code units, a colon and the text, one after the other, with `~` for a missing text. A history entry is a packed list of the state the job went to, the state it came from, the time, the node, the reason (the decimal value of JobTransitionReason), the failure's exception type, message and stack trace, and, for a claim, the lease token. A captured log line is a packed list of its time as UTC ticks, its offset in minutes, its level (the decimal value of LogLevel), category, message and exception, its attempt, the number of its properties, and each property's key and value.

A lease token is the job's id, a hyphen and the number of the claim, so no two claims of any job share one.

A job's sequence number is taken by INCR of the namespace's sequence counter. Its id is the number as 19 digits in the default namespace, and the 19 digits, a hyphen and the namespace in any other, so ids are unique across the store and their ordinal order is creation order within a namespace.

### Retention

When a job becomes Succeeded, Cancelled or DeadLettered, the script that moves it gives its hash, history, log and result the same expiry: the retention of that state plus a grace of one hour, in whole seconds, rounded up. The retention pass removes the job at its retention, so its removal is logged and counted and its awaiting continuations are cancelled on time; the expiry is only the safety net for a store that no worker cleans. Any later change of state sets them again, and none of them has an expiry while the hash has none. A requeue out of a finished state writes those keys anew without an expiry, in the same script, and removes the result. A member of a batch that is open or completed gets no expiry, as the batch may still need it; a member that finishes while its batch has succeeded, its last member among them, gets its state's. The members that finished before their batch succeeded keep none: the step that makes the batch succeed touches only the member it moves, and the retention pass removes the others. The job's entries set, its set of awaiting continuations and its entry in `finished:<state>` never expire.

The retention pass, RemoveExpiredJobsAsync, is the janitor: it never waits for an expiry to fire. It reads `finished:<state>` with `ZRANGEBYSCORE ... LIMIT`, 500 jobs a page that entered the state before the store's time minus that state's retention, reads their hashes and the states of their batches first, passes over the members of an open or completed batch, and removes each other job whole with the remove-jobs script, as a deletion does, cancelling its awaiting continuations, up to the call's count (the retention duty's CleanupBatchSize, 500). A job whose hash has already expired, which happens only when no worker cleaned for the grace after its retention, is found the same way: the script trims, with ZREM, the index and outcome sets its entries set lists, cancels the continuations that still await it, and deletes what is left of it; it is not returned, as it can no longer be read, and does not count against the call's count, so the call reads on past a page of them. A call ends when it has removed its count, when the sets hold no more expired jobs, or after 10 pages that trimmed jobs, the bound of one call's work; so a call that returns fewer than its count has found no more, unless it trimmed 10 pages, and the duty's next run goes on. RemoveExpiredBatchesAsync reads `batches:finished` lowest batch first and removes a batch with all its members in one script call once each member's retention has passed.

### Recurring jobs

A recurring job's hash holds one field per value it has: `origin`, `state`, `before-orphan` (the state before it was orphaned), `misfire`, `overlap`, `orphan` and `time-mode` as the decimal values of their enums; `job` (the job name), `schedule`, `time-zone`, `payload` and `definition` (the definition hash) as they are; `run-all` and `max-queued` (MaxRunAllOccurrences and MaxQueuedOccurrences) and `override` ("1" or "0"); `active-from`, `active-until` and `next-run` as times; and `version`. Every write that lands replaces the hash whole in one script, with a new version from `recurring-version`, and a write lands only while the hash still has the version the writer read, so the version stands for its state, NextRunAt and definition together. A trigger also lands only while the maintenance pause is off and the NextRunAt it read has come. An add lands only while no namespace holds the name in `{_shared}:recurring-names`, and a removal takes the name out of it.

An occurrence's record is its state (0 Waiting, 1 Started, 2 Skipped), its time, its job's id and its skip reason (the decimal value of RecurringOccurrenceSkipReason), separated by colons, each empty when it has none. Occurrence ids come from `occurrence-sequence`, so they increase in the order the occurrences were created. A new occurrence is decided against the earlier ones the waiting set and the active set name, reading their jobs' states in the same script; the scripts that make an occurrence's job Succeeded, DeadLettered or Cancelled take its occurrence out of the active set and record its outcome, and a requeue puts it back. An occurrence that starts creates its job in the same script, as `create-jobs` creates one. Each namespace keeps the outcomes of its own occurrences, and reads none while another namespace holds the name in `{_shared}:recurring-names`: the name's last outcome is then that namespace's.

A miss record is the time it was recorded, its occurrences, each as its id, a colon and its record, separated by commas, and the recurring job's name, the first and last instants missed, how many were missed and dropped, and what dropped them (the decimal value of RecurringMissDropReason), packed, the three parts separated by semicolons. Miss ids come from `miss-sequence`. The retention pass of miss records reads `misses:recorded` with `ZRANGEBYSCORE ... LIMIT` and removes each record still there with the remove-misses script.

### Notifications

The notification lease, the published rules, the deliveries and their cooldowns belong to no namespace: they are keys of the shared tag, so a lease held through one namespace's store blocks every other. Every write under the lease is one script that checks the lease in the `notifications` hash in the same step: held while its `token` is the writer's and its `expires` is at or after the call's time. A take writes a new token, the next of the `tokens` counter zero-padded to 19 digits, which no job's lease token, holding a hyphen, can equal; a release deletes the three fields.

The `rules` field of the rules hash is a packed list of the rules in name order, each a packed list of its name, trigger (the decimal value of NotificationTrigger), channel, threshold (the round-trip text of a double), window, tolerance (ticks), template, cooldown (ticks), origin (the decimal value of NotificationRuleOrigin) and "1" when it overrides configuration, a missing value as `~`.

A delivery's field, its id zero-padded to 19 digits, holds its state (the decimal value of NotificationDeliveryState: 0 Pending, 1 Sent, 2 Suppressed, 3 Failed), attempts, creation time, time of its last write, time of its next attempt, flags (`t` a test, `d` a digest, `c` suppressed by the cap) and the id of the rule cooldown it was created Pending in, or nothing, separated by colons. Beside it are `<id>:rule`, `<id>:subject`, `<id>:node`, `<id>:error` (only once an update gave one) and, for a digest, `<id>:digest`: the deliveries the cap suppressed and their distinct subjects, separated by a colon, then up to 100 of those subjects, in the order each was first suppressed, each after a NUL. No text a store keeps holds a NUL. Deliveries are kept for good, as the other stores keep them.

A rule cooldown's field, its id from the `cooldowns` counter, holds its end, the deliveries created Pending in it, those of them still pending, the deliveries its cap suppressed and their distinct subjects, separated by colons; beside it are `<id>:rule`, `<id>:s:<n>` (the n-th distinct subject the cap suppressed) and `<id>:c:<subject>` (that subject's n), with the subject as it is. A digest pass reads up to 500 rule cooldowns whose end has come, ends those with nothing created in them still pending, oldest first, each with its digest, and removes their fields; it also drops up to 500 subject cooldowns past their end that are closed.

### Alert events

The events the alert rules watch are logged, store-wide, by the script whose transition makes them, in the same step: `end-runs` logs each transition into DeadLettered and each failed attempt (an end by `retry` or `dead`; a lease's expiry, a release and a cancellation fail no attempt) in the log of its attempt number; `write-recurring` each record of missed instants; and the recurring scripts each occurrence's start, with how long after its due time its job was created. An event's position is the next of the `events` counter. An event is logged only while a rule version reads its log, which its readers set says, and a log keeps at most its latest 100,000 events: a version that falls further behind, or that comes back after an edit or a removal that many events later, does not alert the oldest.

A rule version's record is its id, its position among its events (dead-letters, failed attempts or misses), its position among occurrence starts, and the heartbeat and node it has read lost nodes up to (no node: every node at that heartbeat), separated by colons, the node last. Its first evaluation records it at the `events` counter's present and the heartbeat of a node lost by now, and enters it in the readers of its logs. A later evaluation reads its events after its positions, at most MaxFirings of each log, and whether each one's job, miss record and occurrence are still stored, across every namespace; the evaluate-notification-rule script then checks the lease and that the version's record is still the one read (`STALE` otherwise), fires each event not yet marked for the rule's name, marks it, and moves the version on: to the last event read when the page was full, else to the `events` counter as read before the events. It then drops from each log what every version reading it has read past, and the marks of events no longer logged. Versions are never removed.

Lost nodes have no log: an evaluation reads each namespace's `node-heartbeats` between the version's point and the store's time less NodeLostAfter, and leaves out a node whose record holds `stopped`. The heartbeat keeps those for 31 days after a node's last heartbeat, the longest NodeLostAfter and a day, long after the registry let the node go.

The conditions are read again at every evaluation, from every namespace `{_shared}:namespaces` names: the queues' ready lists, the oldest 10,000 enqueued jobs of each namespace with the throttles, running counts and starts, the NextRunAt set and waiting occurrences, and the failure-rate counts. `end-runs` counts each success and failed attempt per job name and minute from the first evaluation of a failure rate on, so a window is counted in whole minutes and may start up to a minute late; a throttle key whose jobs all wait behind 10,000 older ones of other keys is not seen as starved until those are claimed.

### Lists

The jobs list and the dead letters to requeue are read from the index sets, never with KEYS or SCAN. A page reads one set, the one of the query's index criteria (state, names, queue, tag, correlation id) with the fewest entries by ZCARD, or `jobs` when the query has none; the names of a query read as one set, the union of their indexes. It reads the set in bounded `ZRANGE ... BYSCORE [REV] LIMIT` steps of at most a page, from the sequence number of the page's cursor, reads the hashes of the jobs a step names, and checks every other criterion on them: the state, names, queue, parent and times on the hash, a tag or correlation id by the job's score in its set. Steps go on until the page is full or the set ends. A job id's ordinal order is its sequence order, so a cursor that is not a stored id still starts the page at the right place.

## Script rules

Every script of the store is a file under `src/Bellhop.Redis/Scripts`, embedded in the assembly, and follows these rules.

- **Time from the caller.** ARGV[1] is the time of the store call, read with one TIME from the server that runs the script, as a decimal string of microseconds. A script never calls TIME and never uses a node's clock, so it is deterministic: run twice on the same data with the same KEYS and ARGV, it makes the same writes and returns the same reply.
- **Declared keys.** Every key a script reads or writes is in its KEYS, and all KEYS of one call share one hash tag. A script builds no key name of its own, so the store reads what it needs to name a call's keys first, and the script checks that what it was given still holds.
- **Spanning the shared tag.** A script that must check or change store-wide state atomically with a namespace's keys, such as a claim that counts a concurrency key's running jobs across every namespace, is declared to span the shared tag where the store loads it: its KEYS hold one namespace's keys and `{_shared}` keys, two hash tags, and no other script's may. On a single primary such a call is atomic like any other. On Redis Cluster the two tags are two slots, so these scripts are cross-slot there until Cluster support decides between giving a store one tag on Cluster, which needs no script change as every key is declared, and splitting them with a reservation protocol. The spanning scripts are `claim-job`, which reads the processing controls, the queues' running counts, the throttles, the concurrency counters and the rate-limit starts in the step that claims; `end-runs`, which frees a run's slot in the running counts and its concurrency counter in the step that ends it; `write-recurring`, which reads and writes the register of recurring job names, unique across the store, in the step that adds or removes a recurring job, and reads the maintenance pause in the step that triggers one; `decide-occurrences`, which logs each occurrence it starts in the store-wide alert log of occurrence starts in the step that starts it; and `create-jobs` and `record-heartbeat`, which, like `write-recurring`, record the store's namespace in the register of namespaces in the step of its first create, heartbeat or recurring job write, so that write stays one script; a store's later calls of the three leave the register out of their KEYS. `end-runs` also logs the dead-letters and failed attempts it makes in the store-wide alert logs and counts the failure rates, and `write-recurring` the misses and occurrence starts it makes, in the same step. Every other script keeps to one tag: the control, throttle and notification scripts to the shared one, the rest to their namespace's.
- **Reading first.** A script answers `STALE` when what the store read to name its keys has changed, such as a unique key's holder, the sequence number a create named its id slots from, the tags a tag is added to, the live nodes, the continuations and batches a transition resolves, a recurring job's waiting and active occurrences, or the record of the alert rule version an evaluation read; the store then reads again and calls it again, in the same store call with the same time, and changes nothing in between.
- **Resolution in the same step.** A script that makes a job Succeeded, DeadLettered or Cancelled, or removes one (`end-runs`, `cancel-job`, `remove-jobs`), resolves the job's awaiting continuations, all the way down a cancellation, and moves the batch of a member by its counts, releasing the batch continuations its new state releases, before it returns. The store reads first, a level of the tree at a time, each awaiting continuation's queue, priority, condition and unique key and its own awaiting continuations, and each batch's awaiting continuations, and passes them to the script, which checks every set it was told about still holds exactly what was read. `requeue-job` counts a requeued member as unfinished in its batch again; `create-jobs` decides a continuation's state from its parent's in the step that stores it, and creates a batch and its jobs in one call.
- **Parts.** Code several scripts share is a part under `src/Bellhop.Redis/Scripts/Parts`, embedded in the assembly; a script that uses one begins with it, so what the server runs and the SHA1 it is called by are the part's source followed by the script's. `Parts/resolve.lua`, the resolution above, begins `end-runs`, `cancel-job`, `remove-jobs`, `write-recurring` and `decide-occurrences`; `Parts/outcome.lua`, which records a recurring job's last outcome and keeps its active set, follows it in those that finish or cancel jobs and begins `requeue-job`; `Parts/cancel.lua`, which cancels a job from a record of its keys as `cancel-job` does, follows them in `cancel-job` and the two recurring scripts; `Parts/create.lua`, which writes a new job from its create record, begins `create-jobs` and follows them in the recurring scripts; `Parts/alert.lua`, which logs the events alert rules watch and counts the failure rates, follows them in `end-runs` and comes before `Parts/occur.lua` in the recurring scripts; `Parts/occur.lua`, which decides a recurring job's occurrences, comes last in the recurring scripts; and `Parts/notify.lua`, which checks the notification lease and writes deliveries as their cooldowns decide, begins `publish-notification-rules` and `write-notification-delivery`.
- **Loading.** The store calls a script with EVALSHA and the SHA1 of its source. When the server answers NOSCRIPT, after a restart, a failover or SCRIPT FLUSH, the store sends EVAL with the source, which caches it on that server again, and goes back to EVALSHA on the next call.
- **Lua.** The common subset of Lua 5.1 and 5.4: no `bit`, `cjson`, `cmsgpack`, `redis.replicate_commands` or `redis.setresp`, no `unpack` or `table.unpack`, `setfenv`, `getfenv`, `loadstring` or `load`, no `goto`, `//`, bitwise operators, `utf8` or `string.pack`. A command name is a string literal in `redis.call('NAME', ...)` or `redis.pcall`.
- **Numbers as strings.** Every number passed to a script is a decimal string in ARGV, and a script stores and returns numbers as decimal integer strings, never floats: Lua 5.1 and 5.4 print a float differently.
- **Short.** A call touches a bounded number of entries, never one proportional to the store's size: no loop over a whole set or list, and a loop is bounded by a count passed in ARGV, at most 500. Some loops are bounded by what one job, one batch or one call holds instead, as the contract makes each one step: a bulk create, a chain or a batch stores all of its jobs in one call, as the contract makes it all or nothing; a requeue writes a finished job's hash, history and log anew without their expiry; a run that replaces a job's parameters removes the old ones from its hash; a transition resolves every awaiting continuation of the job it finishes or removes, all the way down, and every batch continuation its batch releases or cancels; a batch's removal removes all of its members; a trigger decides all of its occurrences, up to a RunAll job's MaxRunAllOccurrences, as the contract makes the write one step; a recurring script reads the recurring job's waiting occurrences and its started ones whose job is unfinished, which its jobs in flight bound; an evaluation of an alert rule fires at most MaxFirings (up to 1,000) events or lost nodes of each kind it reads and the condition's subjects the store read; and a digest pass removes the capped subjects of each rule cooldown it ends.

## Channels

The store publishes on these channels and its nodes subscribe to them, with SUBSCRIBE only: a node that waits for work still polls, so a lost message costs one poll at most.

| Channel | Published when |
|---|---|
| `<prefix>{<namespace>}:queue:<queue>:wake` | a job of the queue enters Enqueued |
| `<prefix>{<namespace>}:wake` | a job of the namespace enters Enqueued, for a node that has claimed nothing yet and so does not know its queues |
| `<prefix>{_shared}:controls` | a change of the processing controls or throttles may admit claims they refused: a queue resumed, a limit raised or removed, the maintenance pause turned off, a Max raised, a rate limit removed or loosened, or a run ended that held a concurrency key or a slot of a queue's limit |

A node subscribes to the wake channels of the queues it has claimed from, or, until its first claim, to its namespace's, and to the controls channel.

## Commands

The store sends only these commands, directly or inside its scripts, on database 0:

| Kind | Commands |
|---|---|
| Strings | SET with NX and PX only, GET, DEL, INCR, DECR, EXPIRE, PTTL |
| Hashes | HSET, HGET, HMGET, HGETALL, HINCRBY, HDEL, and EXPIRE of a whole hash |
| Lists | LPUSH, RPUSH, RPOP, LMOVE, BLMOVE, LREM, LRANGE, LLEN |
| Sorted sets | ZADD, ZREM, ZSCORE, ZCARD, ZRANGEBYSCORE with LIMIT, ZRANGE with BYSCORE, REV and LIMIT, ZREMRANGEBYSCORE, ZPOPMIN, ZRANK |
| Sets | SADD, SREM, SMEMBERS, SISMEMBER |
| Pub/sub | PUBLISH, SUBSCRIBE |
| Scripts and transactions | EVAL, EVALSHA, SCRIPT LOAD, MULTI and EXEC with no EVAL or EVALSHA between them |
| Server | TIME, once per store call; HELLO and INFO, for detecting the server |

StackExchange.Redis also sends commands of its own when it connects, to keep the connection alive and to discover the topology: AUTH, HELLO, CLIENT SETNAME, CLIENT SETINFO, CLIENT ID, PING, ECHO, INFO, CONFIG GET, CLUSTER NODES, CLUSTER SLOTS, CLUSTER SHARDS, SENTINEL, ROLE, SUBSCRIBE to its own configuration channel and UNSUBSCRIBE, GET of its tie-breaker key, and QUIT. The store's own code sends none of them but TIME.

The store sends no MULTI: StackExchange.Redis sends SELECT with every transaction, so reads that must agree are made in one script or checked by the script that acts on them.

The store never uses modules, FUNCTION or FCALL, Streams, keyspace notifications, hash-field expiry (HEXPIRE and its family), CLIENT TRACKING, KEYS, ZRANGEBYLEX, SELECT, WAIT, MSET, or any command only Redis 8 has, so it runs on Redis 7.2, Valkey and other Redis-compatible servers with no module loaded.

## The migration lock

A node migrates the layout while it holds `<prefix>{_shared}:migration-lock`, which it sets to a token of its own with SET NX PX 30000. While another node holds the lock, the node logs `LayoutMigrationLockWaiting` (event 4300) once and tries again every 200 ms; once it has the lock, it reads the stored version again and applies only what is still missing. Each migration's script records its version only while the lock still holds the node's token, so a node that held the lock past its expiry writes nothing, and its start fails; the next start migrates. The node releases the lock with a script that deletes it only while it holds the node's token, also when its migration failed or was cancelled; when the release itself fails, the node logs `LayoutMigrationLockNotReleased` (event 4301) and the lock expires on its own. A node that dies holding the lock leaves it for at most 30 seconds.

## Migrating by hand

With `Bellhop:AutoMigrate` off, an operator records each layout version from the stored one up to the expected one, in order, while no node is migrating. Replace `bellhop:` with the store's prefix; a store with no `layout` field is at version 0.

| Version | What it changes | Command |
|---|---|---|
| 1 | records layout version 1; its keys are created as they are first written | `HSET bellhop:{_shared}:store layout 1` |

For example, on the default prefix:

```
HGET bellhop:{_shared}:store layout
HSET bellhop:{_shared}:store layout 1
```
