-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before evaluate no rule but dead-lettering, and only in their own memory. Their inserts still
-- get the transaction ids below from the column defaults, so the events they record are found; their failed attempts
-- carry no attempt number, so a rule that watches repeated failures cannot count them, and their stops are not recorded.

-- The id of the transaction that inserted the row, epoch-extended as txid_current() gives it. Identity ids are drawn at
-- insert and commit out of order, so an evaluation reads only rows whose transaction is below every one still running,
-- and positions events by this id first: no row can appear behind a position once it was passed. Each column is added
-- without a default, which would rewrite the table, and given its default by a second statement, which does not. Rows
-- from before this migration keep null: they are before the start of every rule.
ALTER TABLE {schema}.job_transitions ADD COLUMN IF NOT EXISTS xact bigint NULL;
ALTER TABLE {schema}.job_transitions ALTER COLUMN xact SET DEFAULT txid_current();
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS xact bigint NULL;
ALTER TABLE {schema}.jobs ALTER COLUMN xact SET DEFAULT txid_current();
ALTER TABLE {schema}.recurring_misses ADD COLUMN IF NOT EXISTS xact bigint NULL;
ALTER TABLE {schema}.recurring_misses ALTER COLUMN xact SET DEFAULT txid_current();

-- The job's attempt number on a transition that ended a failed attempt, written by the statement that records those;
-- null on every other transition.
ALTER TABLE {schema}.job_transitions ADD COLUMN IF NOT EXISTS attempt integer NULL;

-- When the node recorded that it stopped cleanly, after its latest heartbeat; a heartbeat sets it back to null.
ALTER TABLE {schema}.nodes ADD COLUMN IF NOT EXISTS stopped_at timestamptz NULL;

-- The events rules watch, in the order evaluations read them: dead-letters, failed attempts by attempt number,
-- occurrences' jobs and missed instants.
CREATE INDEX IF NOT EXISTS job_transitions_dead_lettered ON {schema}.job_transitions (xact, id)
    WHERE to_state = 5 AND xact IS NOT NULL;
CREATE INDEX IF NOT EXISTS job_transitions_failed_attempts ON {schema}.job_transitions (attempt, xact, id)
    WHERE reason IN (6, 7, 8, 9, 11, 16) AND xact IS NOT NULL;
CREATE INDEX IF NOT EXISTS jobs_occurrence_starts ON {schema}.jobs (xact, id)
    WHERE occurrence_id IS NOT NULL AND xact IS NOT NULL;
CREATE INDEX IF NOT EXISTS recurring_misses_events ON {schema}.recurring_misses (xact, id)
    WHERE xact IS NOT NULL;
-- Lost nodes by their latest heartbeat.
CREATE INDEX IF NOT EXISTS nodes_heartbeat ON {schema}.nodes (last_heartbeat_at, node);
-- The jobs waiting on each throttle key, by when they entered Enqueued.
CREATE INDEX IF NOT EXISTS jobs_enqueued_concurrency_key ON {schema}.jobs (concurrency_key, enqueued_at)
    WHERE state = 1 AND concurrency_key IS NOT NULL;
CREATE INDEX IF NOT EXISTS jobs_enqueued_rate_limit_key ON {schema}.jobs (rate_limit_key, enqueued_at)
    WHERE state = 1 AND rate_limit_key IS NOT NULL;

-- Every version of a rule that watches events: its name and event settings, compared exactly (no threshold is 'NaN'
-- and no tolerance -1, so the unique constraint compares them as values), and how far it has read. events_xact and
-- events_id are its position among dead-letters, failed attempts or missed instants; starts_xact and starts_id among
-- occurrences' jobs; nodes_at and nodes_node among lost nodes by heartbeat, a null node meaning every node at nodes_at.
-- A version is never removed, so one that comes back continues where it stopped.
CREATE TABLE IF NOT EXISTS {schema}.notification_rule_versions (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    rule text COLLATE "C" NOT NULL,
    trigger integer NOT NULL,
    threshold double precision NOT NULL,
    tolerance_ticks bigint NOT NULL,
    started_at timestamptz NOT NULL,
    events_xact bigint NOT NULL,
    events_id bigint NOT NULL,
    starts_xact bigint NOT NULL,
    starts_id bigint NOT NULL,
    nodes_at timestamptz NOT NULL,
    nodes_node text COLLATE "C" NULL,
    UNIQUE (rule, trigger, threshold, tolerance_ticks)
);

-- The events delivered for each rule name, whichever version delivered them, with the delivery created.
CREATE TABLE IF NOT EXISTS {schema}.notification_event_marks (
    rule text COLLATE "C" NOT NULL,
    event text COLLATE "C" NOT NULL,
    delivery_id bigint NOT NULL,
    PRIMARY KEY (rule, event)
);

-- The failure rates' counts, kept by the lease holder as it reads the transitions after the last one it counted: one
-- row, created at the first evaluation of a failure rate, so rates count from then.
CREATE TABLE IF NOT EXISTS {schema}.notification_rate_progress (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    last_transition bigint NOT NULL
);

-- Each job name's ended and failed attempts since counting began, and the minute of its latest change.
CREATE TABLE IF NOT EXISTS {schema}.notification_rate_totals (
    name text COLLATE "C" PRIMARY KEY,
    attempts bigint NOT NULL,
    failures bigint NOT NULL,
    minute timestamptz NOT NULL
);

-- The same counts at the end of each minute a job name changed in; those older than 30 days are dropped but the
-- latest of them, which a window reaching that far back starts from.
CREATE TABLE IF NOT EXISTS {schema}.notification_rate_counts (
    name text COLLATE "C" NOT NULL,
    minute timestamptz NOT NULL,
    attempts bigint NOT NULL,
    failures bigint NOT NULL,
    PRIMARY KEY (name, minute)
);
