-- Alert delivery ledger: retries with backoff, DLQ after max attempts,
-- replay resets a dead delivery to pending.
ALTER TABLE alert_deliveries
    ADD COLUMN IF NOT EXISTS next_attempt_at timestamptz,
    ADD COLUMN IF NOT EXISTS delivered_at timestamptz,
    ADD COLUMN IF NOT EXISTS created_at timestamptz NOT NULL DEFAULT now();
CREATE UNIQUE INDEX IF NOT EXISTS ux_alert_deliveries_event_channel
    ON alert_deliveries (outbox_event_id, channel);
CREATE INDEX IF NOT EXISTS ix_alert_deliveries_due
    ON alert_deliveries (status, next_attempt_at);
CREATE INDEX IF NOT EXISTS ix_outbox_undispatched
    ON outbox_events (created_at) WHERE dispatched_at IS NULL;
