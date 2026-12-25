# ADR 0008: Derived settlements, matched to bank credits by amount + window

## Context
Gateway settlement files list payments, not settlements: there is no
settlement id or UTR in the export. The bank statement shows one credit
per settlement day. Verifying "money landed" needs a settlement entity
to match against those credits.

## Decision
- Derive settlements: captured payments grouped by gateway + capture
  day (UTC), amount = sum of net (gross - fee - GST - TDS), expected
  date = capture day + gateway settlement lag (default T+2). Synthetic
  id `gateway:yyyy-MM-dd`; lines link back to payments.
- Match settlements to bank credits by exact amount inside a window
  (expected -2d .. +7d), greedy by expected date, closest credit wins,
  each credit claimed once. On match, stamp the credit's UTR and
  settled_at on the settlement (confidence 0.95 — amount+window, not
  UTR-verified).
- Exceptions: `missing_settlement` only once bank data covers the
  expected date, `unmatched_credit` only once settlement data covers
  the credited date (otherwise the other file just hasn't arrived),
  `late_settlement` when a match lands >3 days past expected.
- Everything recomputes after every file; dedupe keys keep exception
  lifecycle stable across runs.

## Consequences
- Refunds/chargebacks netted by the gateway into a later settlement
  are not yet modelled; orphan refunds surface as their own exception.
- When gateway APIs provide real settlement ids/UTRs, matching upgrades
  to UTR-exact (confidence 1.0) without changing the exception model.
