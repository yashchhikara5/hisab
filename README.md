# Hisab — Every rupee, accounted for.

Hisab matches what payment gateways say they paid you, what your bank says arrived, and what your orders say you earned — and flags every rupee that doesn't add up.

Built for Indian businesses taking payments via Razorpay / Cashfree / Stripe / PayU whose finance ops currently match settlements to orders in Excel at month-end.

## What it does
- Streaming ingestion of gateway settlement reports, bank statements and orders (CSV first), deduplicated by file hash — re-uploading the same file is a no-op.
- Deterministic, explainable matching: exact ID match, fee/GST/TDS drift checks, UTR matching, amount+date-window matching, duplicate and orphan-refund detection.
- Exceptions inbox sorted by rupees at stake, with lifecycle (open → investigating → resolved / written off) and a full audit trail.
- Outbox-driven alerts with a delivery ledger, retries and DLQ replay.
- Demo mode: seeded fictional D2C brand with planted exceptions. No sign-up needed to explore.

Hisab never touches money or card data. It reads reports.

## Stack
C# / .NET 10, ASP.NET Core, PostgreSQL (money in integer paise), SQS workers with lease-based locking for effectively-once processing, S3 for raw files, React + TypeScript frontend, OpenTelemetry, Docker Compose, Helm, GitHub Actions.

## Layout
- `src/Hisab.Api` — REST API (auth, workspaces, uploads, exceptions, dashboard)
- `src/Hisab.Domain` — money, matching rules, exception types (no dependencies)
- `src/Hisab.Infrastructure` — CSV parsers, persistence, queue, storage
- `src/Hisab.Worker` — file-processing and matching workers
- `db/migrations` — PostgreSQL schema
- `tools/seed` — deterministic demo-data generator
- `samples` — sample CSVs (fictional)
- `docs/adr` — architecture decision records

## Run locally
```bash
docker compose up -d          # postgres + localstack (s3/sqs)
python3 tools/seed/generate_demo.py --out samples
dotnet run --project src/Hisab.Api    # http://localhost:5080, Swagger at /swagger
dotnet run --project src/Hisab.Worker
dotnet test
```

Note: migrations in `db/migrations` run on first Postgres start. If your
volume already exists, apply newer files manually, e.g.
`psql -h localhost -U hisab -d hisab -f db/migrations/0002_auth_indexes.sql`.

## Auth & workspaces
Register creates your account and first workspace (you are its owner):

```bash
curl -X POST http://localhost:5080/api/auth/register -H 'Content-Type: application/json' \
  -d '{"email":"you@example.com","password":"a-long-password","workspaceName":"Acme D2C"}'
# -> { token, expiresAt, user, workspace }
curl http://localhost:5080/api/auth/me -H "Authorization: Bearer <token>"
curl http://localhost:5080/api/workspaces -H "Authorization: Bearer <token>"
```

Roles: `owner` (member management + everything), `finance` (upload, resolve
exceptions), `viewer` (read-only). Membership and role are checked against
the database on every request, so changes take effect immediately — see
`docs/adr/0005-jwt-and-workspace-roles.md`. The dev JWT signing key lives in
`appsettings.Development.json`; production must set `Jwt__Key` via environment.

## Uploads
Owner/finance members upload CSVs per workspace; viewers are read-only.
Files stream to hash-addressed storage (`data/files/{workspace}/{sha256}.csv`
locally) and are deduplicated by content — re-uploading the same file
returns the original record with `duplicate: true`, never a second copy
(ADR 0006).

```bash
curl -X POST http://localhost:5080/api/workspaces/<workspaceId>/files \
  -H "Authorization: Bearer <token>" \
  -F file=@samples/razorpay_settlements.csv \
  -F sourceType=gateway_settlement -F gateway=razorpay
curl -X POST http://localhost:5080/api/workspaces/<workspaceId>/files \
  -H "Authorization: Bearer <token>" \
  -F file=@samples/orders.csv -F sourceType=orders
curl http://localhost:5080/api/workspaces/<workspaceId>/files \
  -H "Authorization: Bearer <token>"
```

`sourceType` is `gateway_settlement` (with `gateway`: razorpay, stripe,
cashfree or payu), `bank_statement`, or `orders`. Uploads are capped at
200 MB (`Uploads:MaxBytes`), enforced while streaming.

## Worker & matching
```bash
dotnet run --project src/Hisab.Worker
```
The worker polls for uploaded files, claims each under a PostgreSQL lease
lock (heartbeat + conditional takeover, max 2 files in flight), stream-
parses in 1,000-row batches, upserts idempotently (duplicate payments
become exceptions, never double-counts), then runs payment<->order
matching: exact match, fee/GST/TDS drift, orphan refunds. Matches and
exceptions persist with dedupe keys, so reprocessing after a crash is
safe and resolved exceptions stay resolved. Per-file phase timings land
in `processing_jobs`. Design: ADR 0003 + ADR 0007.

Try the full loop: upload `samples/orders.csv` and
`samples/razorpay_settlements.csv`, start the worker, then check
`source_files.status` flips to `processed` and query `matches` /
`exceptions` — the sample data plants a duplicate, a fee drift and an
orphan refund.

## Exceptions inbox
Money at risk, sorted by rupees:
`GET /api/workspaces/{id}/exceptions?status=open&type=fee_drift`,
`GET .../exceptions/summary` (open count + amount at stake),
`GET .../exceptions/{exceptionId}` (detail + audit trail),
`PATCH .../exceptions/{exceptionId}` (lifecycle:
open -> investigating -> resolved / written_off, reopen to open;
write-offs require a note), `POST .../exceptions/{exceptionId}/comments`.
Reads for any member; changes for owner/finance. Every transition and
comment lands in `exception_events` with the actor's email.
Acceptance check: `bash tools/verify-exceptions.sh` (expects 3 open
exceptions totalling 381275 paise on the sample data, then exercises
the lifecycle).

## Settlement verification
Captured payments group into derived daily settlements (net of
fee/GST/TDS, expected T+2), matched to bank credits by exact amount in
a date window; the credit's UTR is stamped on the settlement. What
doesn't land raises `missing_settlement`, bank credits matching no
settlement raise `unmatched_credit`, late landings raise
`late_settlement` (ADR 0008). Acceptance check:
`bash tools/verify-settlements.sh` (expects 29/30 settlements settled,
479 total matches, 5 open exceptions totalling 8132763 paise).

## Dashboard + UI
`GET /api/workspaces/{id}/dashboard` returns the money picture in one
call (orders, captured/fee/GST/TDS/net, matched % by value,
settlements settled vs expected, bank credits, open-exception total
and oldest age). The API also serves a no-build-step demo UI at `/`:
login (demo account prefilled), dashboard cards, exceptions inbox
with lifecycle actions, and file upload. Acceptance check:
`bash tools/verify-dashboard.sh`.

## Alerts
Newly detected exceptions at/above a threshold (default ₹1,000,
`Alerts:MinAmountPaise`) write an `exception.detected` outbox event in
the same transaction as the exception. The worker relays events to
`Alerts:WebhookUrl` at-least-once with `Idempotency-Key` = event id,
exponential backoff, and dead-lettering after `Alerts:MaxAttempts`.
Ledger + replay: `GET /api/workspaces/{id}/alerts`,
`POST /api/workspaces/{id}/alerts/{deliveryId}/replay`.
Acceptance check: `bash tools/verify-alerts.sh`.

## Manual matching + export
`POST /api/workspaces/{id}/matches` manually matches a payment to an
order (resolving its open exceptions); `DELETE .../matches/{id}`
unmatches — for system matches an exclusion is recorded so recompute
does not resurrect the pair. Manual matches survive recomputes and
every action is audited in `match_events`. CSV exports:
`GET .../export/exceptions.csv`, `GET .../export/matches.csv`.
Acceptance check: `bash tools/verify-manual-match.sh`.

## Run the demo
```bash
docker compose -f docker-compose.demo.yml up --build
API=http://localhost:5080 bash tools/demo-upload.sh
open http://localhost:5080
```
Helm chart in `deploy/helm/hisab`; details in `docs/DEPLOY.md`.

## Status
Weekend 1 backend complete; dashboard + UI in. Weekend 2 complete. — see `docs/ROADMAP.md`.
Benchmark + chaos tooling: `tools/benchmark.sh`, `tools/chaos.sh`,
results in `docs/BENCHMARKS.md`. Headlines (MacBook Air, local Docker
Postgres, 2026-12-25): 10k rows end-to-end in 10.6s (baseline 20.8s);
100k rows exact counts with ~85s phase time; worker killed with
SIGKILL mid-file at 100k rows converges to identical state on
restart; two concurrent workers and identical re-uploads are no-ops.
