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

## Status
Auth + workspaces + roles and the upload/dedupe flow are in, on top of the
scaffold (domain matching rules, streaming CSV parsers, schema, seed
generator, tests). Next: matching worker with lease lock, exceptions
inbox — see `docs/ROADMAP.md`.
