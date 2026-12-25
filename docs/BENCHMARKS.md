# Benchmarks & chaos results

Method: `tools/benchmark.sh <rows>` generates deterministic clean data
(`tools/seed/generate_benchmark.py`, 1,000 payments/day, one bank
credit per settlement day), registers a fresh workspace, uploads
orders + settlements + bank statement, runs one worker, and verifies
final counts against the generator manifest. Phase timings come from
`processing_jobs.phase_timings` (ingest vs match per file).

Chaos: `tools/chaos.sh <rows>` kills the worker with SIGKILL
mid-processing and restarts it, runs two workers concurrently, and
re-uploads identical files. Final state must equal the manifest in
every case (effectively-once: lease lock + idempotent upserts +
hash dedupe).

## Results

_Recorded only from actual runs — machine, date, and numbers together.
No projected or extrapolated figures._

| Date | Machine | Rows | Wall clock (upload+process) | Ingest (settlements file) | Match phase | Counts verified |
|---|---|---|---|---|---|---|
| 2026-12-25 | MacBook Air (local Docker Postgres) | 10,000 | 20.8s | 2.0s | ~4.5s/run | exact (10,000 + 10, 0 exceptions) |
| 2026-12-25 | MacBook Air | 100,000 | FAILED | — | 183.7s | orders file hit 30s command timeout at 7,000 rows; row-by-row inserts/upserts identified as bottleneck → bulk unnest inserts + perf indexes + 300s command timeout (migration 0004) |
| 2026-12-25 | MacBook Air | 10,000 | 61.6s | 0.2s | 44.1s | exact — bulk ingest fixed, but concurrent files lock-thrashed matching → per-workspace matching lease |
| 2026-12-25 | MacBook Air | 10,000 | **10.6s** | 0.25s | 2.0–5.8s/run | exact — 2× faster than baseline |
| 2026-12-25 | MacBook Air | 100,000 | (machine slept; phase sum ~85s) | 3.0s | 10.0s / 53.6s / 17.4s per file run | exact (100,000 + 100, 0 exceptions) |

## Chaos

| Date | Scenario | Rows | Result |
|---|---|---|---|
| 2026-12-25 | kill -9 worker mid-processing (orders + settlements in flight), restart | 100,000 | **Pass** — payment_matches=100000, payments=100000, open_exceptions=0 |
| 2026-12-25 | two workers concurrently | 100,000 | **Pass** — identical final state |
| 2026-12-25 | re-upload identical files | 100,000 | **Pass** — source_files=3 (hash dedupe no-op) |
