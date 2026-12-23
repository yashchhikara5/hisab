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
dotnet run --project src/Hisab.Api
dotnet run --project src/Hisab.Worker
dotnet test
```

## Status
Scaffold: domain matching rules, streaming CSV parsers, schema, seed generator and tests are in place. API/worker wiring, auth, dashboard and demo deployment are next — see `docs/ROADMAP.md`.
