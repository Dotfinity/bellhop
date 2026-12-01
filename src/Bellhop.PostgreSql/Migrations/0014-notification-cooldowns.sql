-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before create no rule deliveries, so they open no cooldown. A delivery they update keeps the new
-- columns as they were, and one they insert leaves them out, so it is outside every cooldown, as a test delivery is.

-- The end of the subject cooldown that a delivery created Pending by a rule's firing opened: created_at plus the rule's
-- cooldown. Null for every other delivery. The cooldown is open while the delivery is pending, or sent and this is
-- later than now(); a failed delivery closes it.
ALTER TABLE {schema}.notification_deliveries ADD COLUMN IF NOT EXISTS cooldown_ends_at timestamptz NULL;
-- The rule cooldown a delivery was created in: set for one created Pending by a firing, which its cap counts, and for
-- one the cap suppressed, which its digest lists. No foreign key: a rule cooldown's row goes once it has ended.
ALTER TABLE {schema}.notification_deliveries ADD COLUMN IF NOT EXISTS rule_cooldown bigint NULL;
-- Whether the rule's cap, not a subject cooldown, suppressed the delivery.
ALTER TABLE {schema}.notification_deliveries ADD COLUMN IF NOT EXISTS is_capped boolean NOT NULL DEFAULT false;
-- What a digest says: the deliveries the cap suppressed, their distinct subjects, and the first of those subjects in the
-- order each was first suppressed. Null for every other delivery.
ALTER TABLE {schema}.notification_deliveries ADD COLUMN IF NOT EXISTS digest_deliveries integer NULL;
ALTER TABLE {schema}.notification_deliveries ADD COLUMN IF NOT EXISTS digest_subject_count integer NULL;
ALTER TABLE {schema}.notification_deliveries ADD COLUMN IF NOT EXISTS digest_subjects text[] NULL;

-- The rule cooldowns not yet ended by a digest pass: at most one open per rule, while ends_at is later than now() or a
-- delivery created Pending in it is still pending. created_pending counts those deliveries, towards the cap.
CREATE TABLE IF NOT EXISTS {schema}.notification_rule_cooldowns (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    rule text COLLATE "C" NOT NULL,
    opened_at timestamptz NOT NULL,
    ends_at timestamptz NOT NULL,
    created_pending integer NOT NULL
);

-- A rule's latest rule cooldown, the only one that can be open.
CREATE INDEX IF NOT EXISTS notification_rule_cooldowns_by_rule ON {schema}.notification_rule_cooldowns (rule, id);
-- The latest subject cooldown of a rule and subject, the only one that can be open.
CREATE INDEX IF NOT EXISTS notification_deliveries_subject_cooldowns ON {schema}.notification_deliveries (rule, subject, id)
    WHERE cooldown_ends_at IS NOT NULL;
-- The deliveries the cap suppressed in a rule cooldown, for its digest.
CREATE INDEX IF NOT EXISTS notification_deliveries_capped ON {schema}.notification_deliveries (rule_cooldown, id)
    WHERE is_capped;
