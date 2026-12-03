-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before never read or write dashboard API keys.

-- The dashboard API keys of each namespace, in every state: a key's name and the hash of its text are each held by one
-- key of the namespace, and keys are never removed, so a revoked or expired key keeps both. Names and hashes are ASCII
-- with no white space, so the binary collation compares them exactly, case included, and orders names ordinally. scope
-- and state are ApiKeyScope and ApiKeyState as numbers; a null expires_at is a key that never expires. dashboard is the
-- path of the dashboard the key was created on, the only one it authenticates on; it is no part of either uniqueness.
IF OBJECT_ID(N'{schema}.api_keys', N'U') IS NULL
    CREATE TABLE {schema}.api_keys (
        namespace nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
        name nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        scope int NOT NULL,
        key_hash nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        created_by nvarchar(1000) NOT NULL,
        dashboard nvarchar(256) NOT NULL,
        created_at datetime2(7) NOT NULL,
        expires_at datetime2(7) NULL,
        state int NOT NULL,
        CONSTRAINT api_keys_pkey PRIMARY KEY (namespace, name),
        CONSTRAINT api_keys_namespace_key_hash_key UNIQUE (namespace, key_hash)
    );
