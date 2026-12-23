-- Hisab schema. Money is integer paise + currency. Every tenant table carries workspace_id.
CREATE EXTENSION IF NOT EXISTS pgcrypto;
CREATE EXTENSION IF NOT EXISTS citext;

CREATE TABLE workspaces (id uuid PRIMARY KEY DEFAULT gen_random_uuid(), name text NOT NULL, created_at timestamptz NOT NULL DEFAULT now());
CREATE TABLE users (id uuid PRIMARY KEY DEFAULT gen_random_uuid(), email citext UNIQUE NOT NULL, password_hash text NOT NULL, created_at timestamptz NOT NULL DEFAULT now());
CREATE TABLE workspace_members (workspace_id uuid REFERENCES workspaces(id), user_id uuid REFERENCES users(id), role text NOT NULL CHECK (role IN ('owner','finance','viewer')), PRIMARY KEY (workspace_id, user_id));
CREATE TABLE api_keys (id uuid PRIMARY KEY DEFAULT gen_random_uuid(), workspace_id uuid NOT NULL REFERENCES workspaces(id), key_hash text NOT NULL, label text, last_used_at timestamptz, revoked_at timestamptz);

CREATE TABLE source_files (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(), workspace_id uuid NOT NULL REFERENCES workspaces(id),
  source_type text NOT NULL CHECK (source_type IN ('gateway_settlement','bank_statement','orders')),
  gateway text, original_filename text NOT NULL, storage_key text NOT NULL, sha256 text NOT NULL,
  size_bytes bigint NOT NULL, row_count int, status text NOT NULL DEFAULT 'uploaded'
    CHECK (status IN ('uploaded','processing','processed','failed')),
  uploaded_by uuid REFERENCES users(id), created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (workspace_id, sha256));

CREATE TABLE orders (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(), workspace_id uuid NOT NULL REFERENCES workspaces(id),
  external_order_id text NOT NULL, amount_paise bigint NOT NULL, currency char(3) NOT NULL DEFAULT 'INR',
  status text NOT NULL, placed_at timestamptz NOT NULL, customer_ref text,
  UNIQUE (workspace_id, external_order_id));

CREATE TABLE payments (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(), workspace_id uuid NOT NULL REFERENCES workspaces(id),
  order_id uuid REFERENCES orders(id), gateway text NOT NULL, gateway_payment_id text NOT NULL,
  method text, gross_paise bigint NOT NULL, fee_paise bigint NOT NULL DEFAULT 0,
  gst_on_fee_paise bigint NOT NULL DEFAULT 0, tds_paise bigint NOT NULL DEFAULT 0,
  status text NOT NULL, captured_at timestamptz NOT NULL,
  UNIQUE (workspace_id, gateway, gateway_payment_id));
CREATE INDEX ix_payments_unmatched ON payments (workspace_id) WHERE order_id IS NULL;

CREATE TABLE settlements (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(), workspace_id uuid NOT NULL REFERENCES workspaces(id),
  gateway text NOT NULL, gateway_settlement_id text NOT NULL, amount_paise bigint NOT NULL,
  utr text, expected_date date NOT NULL, settled_at timestamptz, status text NOT NULL DEFAULT 'expected',
  UNIQUE (workspace_id, gateway, gateway_settlement_id));
CREATE INDEX ix_settlements_utr ON settlements (workspace_id, utr);

CREATE TABLE settlement_lines (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(), settlement_id uuid NOT NULL REFERENCES settlements(id),
  payment_id uuid REFERENCES payments(id), type text NOT NULL
    CHECK (type IN ('payment','refund','chargeback','adjustment','fee')),
  amount_paise bigint NOT NULL, raw_ref text);

CREATE TABLE bank_credits (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(), workspace_id uuid NOT NULL REFERENCES workspaces(id),
  source_file_id uuid REFERENCES source_files(id), amount_paise bigint NOT NULL, utr text,
  narration text NOT NULL, credited_at timestamptz NOT NULL, balance_after_paise bigint);
CREATE INDEX ix_bank_credits_utr ON bank_credits (workspace_id, utr);
CREATE INDEX ix_bank_credits_date ON bank_credits (workspace_id, credited_at);

CREATE TABLE matches (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(), workspace_id uuid NOT NULL REFERENCES workspaces(id),
  rule text NOT NULL, confidence numeric(5,4) NOT NULL DEFAULT 1, created_by text NOT NULL DEFAULT 'system',
  created_at timestamptz NOT NULL DEFAULT now());
CREATE TABLE match_items (
  match_id uuid NOT NULL REFERENCES matches(id), item_type text NOT NULL
    CHECK (item_type IN ('order','payment','settlement','bank_credit')),
  item_id uuid NOT NULL, amount_paise bigint NOT NULL, PRIMARY KEY (match_id, item_type, item_id));

CREATE TABLE exceptions (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(), workspace_id uuid NOT NULL REFERENCES workspaces(id),
  type text NOT NULL CHECK (type IN ('missing_settlement','amount_mismatch','fee_drift','duplicate','orphan_refund','unmatched_credit','late_settlement')),
  amount_at_stake_paise bigint NOT NULL, status text NOT NULL DEFAULT 'open'
    CHECK (status IN ('open','investigating','resolved','written_off')),
  related_ref text, detail text, first_seen_at timestamptz NOT NULL DEFAULT now(),
  resolved_at timestamptz, resolution_note text);
CREATE INDEX ix_exceptions_inbox ON exceptions (workspace_id, status, amount_at_stake_paise DESC);

CREATE TABLE exception_events (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(), exception_id uuid NOT NULL REFERENCES exceptions(id),
  actor text NOT NULL, action text NOT NULL, note text, created_at timestamptz NOT NULL DEFAULT now());

CREATE TABLE gateway_configs (
  workspace_id uuid NOT NULL REFERENCES workspaces(id), gateway text NOT NULL,
  fee_percent numeric(6,3) NOT NULL, gst_percent numeric(6,3) NOT NULL DEFAULT 18,
  tds_percent numeric(6,3) NOT NULL DEFAULT 0, settlement_lag_days int NOT NULL DEFAULT 2,
  tolerance_paise bigint NOT NULL DEFAULT 100, PRIMARY KEY (workspace_id, gateway));

CREATE TABLE import_mappings (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(), workspace_id uuid NOT NULL REFERENCES workspaces(id),
  source_type text NOT NULL, bank_name text, column_map jsonb NOT NULL);

CREATE TABLE outbox_events (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(), workspace_id uuid NOT NULL REFERENCES workspaces(id),
  type text NOT NULL, payload jsonb NOT NULL, created_at timestamptz NOT NULL DEFAULT now(), dispatched_at timestamptz);
CREATE TABLE alert_deliveries (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(), outbox_event_id uuid NOT NULL REFERENCES outbox_events(id),
  channel text NOT NULL CHECK (channel IN ('email','webhook')), status text NOT NULL DEFAULT 'pending',
  attempts int NOT NULL DEFAULT 0, last_error text);

CREATE TABLE processing_jobs (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(), source_file_id uuid NOT NULL REFERENCES source_files(id),
  phase_timings jsonb NOT NULL DEFAULT '{}', rows_processed int NOT NULL DEFAULT 0,
  status text NOT NULL DEFAULT 'running', error text,
  started_at timestamptz NOT NULL DEFAULT now(), finished_at timestamptz);

CREATE TABLE learned_mappings (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(), workspace_id uuid NOT NULL REFERENCES workspaces(id),
  pattern text NOT NULL, target_type text NOT NULL, target_id uuid NOT NULL,
  created_from_exception_id uuid REFERENCES exceptions(id));

CREATE TABLE lease_locks (
  lock_key text PRIMARY KEY, owner_instance text NOT NULL,
  acquired_at timestamptz NOT NULL DEFAULT now(), expires_at timestamptz NOT NULL);
