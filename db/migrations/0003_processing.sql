-- Worker slice: stale-processing recovery, exception dedupe, payment->order ref.
-- Payments can arrive before their orders; keep the external ref so matching
-- works regardless of upload order.
ALTER TABLE payments ADD COLUMN IF NOT EXISTS external_order_id text;
UPDATE payments p SET external_order_id = o.external_order_id
FROM orders o WHERE p.order_id = o.id AND p.external_order_id IS NULL;

-- A file stuck in 'processing' past its lease can be reclaimed and safely
-- reprocessed (all writes are upserts/deduped).
ALTER TABLE source_files ADD COLUMN IF NOT EXISTS processing_started_at timestamptz;
CREATE INDEX IF NOT EXISTS ix_source_files_claimable
    ON source_files (status, created_at);

-- System-generated exceptions are recomputed on every matching run; the
-- dedupe key makes that idempotent and preserves user lifecycle state.
ALTER TABLE exceptions ADD COLUMN IF NOT EXISTS dedupe_key text;
CREATE UNIQUE INDEX IF NOT EXISTS ux_exceptions_dedupe
    ON exceptions (workspace_id, dedupe_key) WHERE dedupe_key IS NOT NULL;
