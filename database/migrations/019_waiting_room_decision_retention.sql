BEGIN;
SELECT pg_advisory_xact_lock(20260928, 19);

CREATE INDEX IF NOT EXISTS ix_waiting_room_admission_decisions_time
    ON waiting_room_admission_decisions(decided_at_utc);

COMMIT;
