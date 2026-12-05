BEGIN;
SELECT pg_advisory_xact_lock(20260928, 18);

ALTER TABLE waiting_room_policies
    ADD COLUMN IF NOT EXISTS adaptive_enabled boolean NOT NULL DEFAULT false;

CREATE TABLE IF NOT EXISTS waiting_room_admission_decisions (
    id bigserial PRIMARY KEY,
    event_session_id uuid NOT NULL REFERENCES event_sessions(id) ON DELETE CASCADE,
    decided_at_utc timestamptz NOT NULL,
    configured_rate integer NOT NULL CHECK (configured_rate BETWEEN 1 AND 1000),
    effective_rate integer NOT NULL CHECK (effective_rate BETWEEN 0 AND 1000),
    classification varchar(16) NOT NULL,
    reason varchar(80) NOT NULL,
    signals_json jsonb NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_waiting_room_admission_decisions_session_time
    ON waiting_room_admission_decisions(event_session_id, decided_at_utc DESC);

COMMIT;
