# ADR 0007 — Worker claims by polling; the lease lock is the correctness mechanism

## Decision
The worker polls `source_files` for claimable rows (`uploaded`, or
`processing` with a start time older than 10 minutes — a dead worker's
file), acquires a per-file PostgreSQL lease lock (ADR 0003: insert-acquire,
30s heartbeat, 2-minute lease, conditional takeover, instance-scoped
release), then processes with bounded concurrency
(`Worker:MaxConcurrentFiles`, default 2) as backpressure.

Processing is replay-safe at every step: orders upsert, payments insert
with `ON CONFLICT DO NOTHING` (duplicates become exceptions, never
double-counts), bank credits replace per source file, system matches are
replaced wholesale, and exceptions upsert by dedupe key so lifecycle state
(open → resolved) survives recomputation. Per-phase timings
(ingest/match) land in `processing_jobs`.

## Why polling before SQS
Effectively-once comes from the lease + idempotent writes, not from the
transport. Polling the same database that holds the data removes a moving
part for the MVP and makes local dev one `docker compose up`. When SQS
arrives (production scale-out), it replaces only the claim loop —
`FileProcessor` and its guarantees do not change. Duplicate delivery then
hits the same lease and the same upserts.

## Consequences
- A crashed worker's file is reclaimed after the stale window and
  reprocessed safely; a poison file lands in `failed` with the error on
  its processing job instead of retrying forever (DLQ/replay endpoint is
  a Weekend 2 item).
- Matching recomputes workspace-wide after each file. Correct and simple
  at MVP scale; incremental matching is an optimisation for when
  benchmark numbers demand it.
- Settlement <-> bank-credit matching needs settlement grouping, which
  lands with the exceptions inbox slice; bank credits are ingested now.
