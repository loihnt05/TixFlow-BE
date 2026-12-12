BEGIN;
SELECT pg_advisory_xact_lock(20260928, 17);

ALTER TABLE holds
    ADD COLUMN IF NOT EXISTS admission_queue_id uuid;

CREATE UNIQUE INDEX IF NOT EXISTS ux_holds_admission_queue_id
    ON holds(admission_queue_id) WHERE admission_queue_id IS NOT NULL;

COMMIT;
