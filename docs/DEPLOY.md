# Deploying Hisab

## One-command local demo
```bash
docker compose -f docker-compose.demo.yml up --build
API=http://localhost:5080 bash tools/demo-upload.sh
open http://localhost:5080   # demo@hisab.local / demo-password-123
```
Postgres migrations in `db/migrations/` run on first database init.
Uploaded files live on a shared volume between API and worker.

## Images
```bash
docker build -f Dockerfile.api    -t ghcr.io/yashchhikara5/hisab-api:latest .
docker build -f Dockerfile.worker -t ghcr.io/yashchhikara5/hisab-worker:latest .
```
Multi-stage .NET 10, non-root, API health-checked at `/health`.

## Kubernetes (Helm)
```bash
helm install hisab deploy/helm/hisab \
  --set postgres.connectionString="Host=...;Database=hisab;Username=...;Password=..." \
  --set jwt.key="<32+ char secret>" \
  --set alerts.webhookUrl="https://..."
```
Worker replicas can scale safely: file claiming uses a Postgres lease
lock and matching serializes per workspace (see ADR 0007); chaos tests
prove dual workers converge. API is stateless apart from upload
storage — point `Storage__LocalPath` at shared/object storage before
scaling the API beyond one replica.

## Configuration
| Env var | Purpose |
|---|---|
| `ConnectionStrings__Postgres` | Postgres connection |
| `Jwt__Key` | JWT signing key (32+ chars) |
| `Storage__LocalPath` | Upload storage directory |
| `Alerts__WebhookUrl` | Alert webhook (empty = accumulate in outbox) |
| `Alerts__MinAmountPaise` | Alert threshold (default 100000 = ₹1,000) |
| `Worker__MaxConcurrentFiles` | Worker backpressure (default 2) |
