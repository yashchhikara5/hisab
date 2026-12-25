-- Manual match/unmatch: human decisions survive matching recomputes.
-- Unmatching a system match records an exclusion pair the engine must
-- not recreate; every manual action lands in match_events (audit).
CREATE TABLE IF NOT EXISTS manual_exclusions (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  workspace_id uuid NOT NULL REFERENCES workspaces(id),
  payment_ref text NOT NULL, order_ref text NOT NULL,
  created_by text NOT NULL, created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE (workspace_id, payment_ref, order_ref));
CREATE TABLE IF NOT EXISTS match_events (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  workspace_id uuid NOT NULL REFERENCES workspaces(id),
  action text NOT NULL, actor text NOT NULL, detail text,
  created_at timestamptz NOT NULL DEFAULT now());
