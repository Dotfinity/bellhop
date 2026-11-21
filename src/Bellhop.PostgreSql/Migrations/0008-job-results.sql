-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before never write the new columns, so a job they mark succeeded has no stored result.

-- The result of a job's last success, kept on its row so it goes with the job on delete and retention. result is the
-- serialized result, or null with result_size set when it was dropped for being larger than ResultSizeLimit;
-- result_size is its size in UTF-8 bytes. Both null when the job has none.
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS result text NULL;
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS result_size bigint NULL;
