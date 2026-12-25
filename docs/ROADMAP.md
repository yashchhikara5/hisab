# Roadmap
## Weekend 1
- [x] Domain: money (integer paise), matching rules, exception types
- [x] Streaming CSV parsers: Razorpay settlements, orders, generic bank statement
- [x] PostgreSQL schema (17 tables) + indexes
- [x] Demo seed generator with planted exceptions
- [x] Auth + workspaces + roles (register/login, JWT, owner/finance/viewer, member management, last-owner guard)
- [x] Upload flow: streaming multipart, SHA-256 hash dedupe, hash-addressed storage, file.uploaded outbox event (pre-signed S3 URLs behind IFileStorage for production)
- [x] Processing jobs with phase timings (ingest/match ms per file)
- [x] Matching worker with PostgreSQL lease lock (polling claim; SQS replaces transport later, ADR 0007) — payments<->orders rules, duplicate/fee-drift/orphan exceptions
- [x] Settlement grouping + settlement<->bank matching (derived daily settlements, amount+window match, UTR stamping, missing/unmatched/late exceptions, ADR 0008)
- [x] Exceptions inbox API (list by rupees at stake, summary, detail + audit trail, lifecycle transitions, comments)
- [x] Exceptions inbox UI (served by the API, no build step)
## Weekend 2
- [x] Dashboard API + UI (matched % by value, at-risk total/age, fee/GST/TDS totals)
- [ ] Outbox alerts + delivery ledger + DLQ replay
- [ ] Manual match/unmatch + audit trail
- [ ] CSV/Excel export, Helm chart, demo deployment
- [ ] Benchmarks (10k/100k/1M lines) + chaos tests — tooling in (tools/benchmark.sh, tools/chaos.sh, docs/BENCHMARKS.md), results pending runs
## Later
Gateway API sync (Razorpay first), Tally/Zoho export, Slack alerts, multi-currency.
