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
| _pending first run_ | | | | | | |

## Chaos

| Date | Scenario | Rows | Result |
|---|---|---|---|
| _pending first run_ | kill -9 + restart / dual workers / re-upload | | |
