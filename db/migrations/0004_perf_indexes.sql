-- Perf indexes found by the 100k benchmark: payment->order linking and
-- match/exception lookups were sequential scans at scale.
CREATE INDEX IF NOT EXISTS ix_payments_external_order
    ON payments (workspace_id, external_order_id);
CREATE INDEX IF NOT EXISTS ix_match_items_item
    ON match_items (item_type, item_id);
CREATE INDEX IF NOT EXISTS ix_exceptions_workspace_status
    ON exceptions (workspace_id, status);
CREATE INDEX IF NOT EXISTS ix_settlement_lines_payment
    ON settlement_lines (payment_id);
