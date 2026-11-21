-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before neither create nor send deliveries. A delivery they update keeps the due time and the
-- error it had, and an insert that leaves out the new columns is due at once with no error.

-- When a pending delivery is next due, by the database's clock: when it was created, then when its last write said.
-- The default is now(), so every delivery the release before left is due at once.
ALTER TABLE {schema}.notification_deliveries ADD COLUMN IF NOT EXISTS next_attempt_at timestamptz NOT NULL DEFAULT now();
-- Why its last failed attempt failed, naming at most the channel's host; null while no attempt has failed.
ALTER TABLE {schema}.notification_deliveries ADD COLUMN IF NOT EXISTS last_error text NULL;

-- The pending (state 0) deliveries in the order the sender reads the due ones: earliest due first, then by id.
CREATE INDEX IF NOT EXISTS notification_deliveries_due ON {schema}.notification_deliveries (next_attempt_at, id)
    WHERE state = 0;
-- The latest deliveries of one state, newest first; the latest of every state are read by the primary key.
CREATE INDEX IF NOT EXISTS notification_deliveries_by_state ON {schema}.notification_deliveries (state, id);
