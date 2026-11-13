-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.

-- Whether a processing job's cancellation was requested; kept after the job leaves processing.
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS cancel_requested boolean NOT NULL DEFAULT false;

-- The lease token of the claim a Claimed transition records, so an attempt can be found by its claim.
ALTER TABLE {schema}.job_transitions ADD COLUMN IF NOT EXISTS lease_token text COLLATE "C" NULL;

-- On a Claimed transition: why that attempt's handler kept running without its claim (AttemptDetachment), or null.
ALTER TABLE {schema}.job_transitions ADD COLUMN IF NOT EXISTS detachment integer NULL;
