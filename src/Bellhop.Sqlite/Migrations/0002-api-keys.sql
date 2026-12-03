-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.

-- The dashboard API keys of every namespace, of which only a SHA-256 hash of each key's text is kept. A name and a hash
-- are each held by one key of a namespace, whatever its state, and compare byte by byte (the BINARY collation); keys
-- are never removed. scope is ApiKeyScope and state ApiKeyState; expires_at is null for a key that never expires.
-- dashboard is the path of the dashboard the key was created on, the only one it authenticates on; it is no part of
-- either uniqueness.
CREATE TABLE IF NOT EXISTS "{prefix}_api_keys" (
    namespace TEXT NOT NULL,
    name TEXT NOT NULL,
    scope INTEGER NOT NULL,
    key_hash TEXT NOT NULL,
    created_by TEXT NOT NULL,
    dashboard TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    expires_at INTEGER NULL,
    state INTEGER NOT NULL,
    PRIMARY KEY (namespace, name),
    UNIQUE (namespace, key_hash)
);
