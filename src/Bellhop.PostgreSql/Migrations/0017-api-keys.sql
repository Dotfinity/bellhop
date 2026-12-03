-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before never read or write dashboard API keys.

-- The dashboard API keys of each namespace, in every state: a key's name and the hash of its text are each held by one
-- key of the namespace, compared ordinally, and keys are never removed, so a revoked or expired key keeps both. Scope
-- and state are ApiKeyScope and ApiKeyState as numbers; a null expiry is a key that never expires. The dashboard is the
-- path of the dashboard the key was created on, the only one it authenticates on; it is no part of either uniqueness.
CREATE TABLE IF NOT EXISTS {schema}.api_keys (
    namespace text COLLATE "C" NOT NULL,
    name text COLLATE "C" NOT NULL,
    key_hash text COLLATE "C" NOT NULL,
    scope integer NOT NULL,
    created_by text NOT NULL,
    dashboard text NOT NULL,
    created_at timestamptz NOT NULL,
    expires_at timestamptz NULL,
    state integer NOT NULL,
    PRIMARY KEY (namespace, name),
    UNIQUE (namespace, key_hash)
);
