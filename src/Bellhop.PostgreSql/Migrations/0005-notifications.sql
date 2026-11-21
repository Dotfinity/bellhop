-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before have no alerts registration, so they never read or write these tables.

-- The notification lease: at most one row. It is held up to and including expires_at; its token comes from the
-- lease_tokens sequence that job leases use, so no token is ever issued twice. A released lease has no row.
CREATE TABLE IF NOT EXISTS {schema}.notification_lease (
    id smallint PRIMARY KEY CHECK (id = 1),
    token text COLLATE "C" NOT NULL,
    node text NOT NULL,
    expires_at timestamptz NOT NULL
);

-- Who published the notification rules below, and when: at most one row, absent until rules are first published.
CREATE TABLE IF NOT EXISTS {schema}.notification_rule_set (
    id smallint PRIMARY KEY CHECK (id = 1),
    node text NOT NULL,
    published_at timestamptz NOT NULL
);

-- The notification rules the lease holder last published; durations in .NET ticks, so they are kept exactly.
CREATE TABLE IF NOT EXISTS {schema}.notification_rules (
    name text COLLATE "C" PRIMARY KEY,
    trigger integer NOT NULL,
    channel text NOT NULL,
    threshold double precision NULL,
    window_ticks bigint NULL,
    tolerance_ticks bigint NULL,
    template text NULL,
    cooldown_ticks bigint NOT NULL,
    origin integer NOT NULL,
    overrides_configuration boolean NOT NULL
);

-- Every notification delivery, by id in creation order; node is the lease holder that last wrote it.
CREATE TABLE IF NOT EXISTS {schema}.notification_deliveries (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    rule text COLLATE "C" NOT NULL,
    subject text COLLATE "C" NOT NULL,
    state integer NOT NULL,
    is_test boolean NOT NULL,
    is_digest boolean NOT NULL,
    attempts integer NOT NULL,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    node text NOT NULL
);
