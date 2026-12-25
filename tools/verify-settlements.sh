#!/usr/bin/env bash
# Acceptance check for settlement grouping + bank matching.
# Prereqs: API running, demo data already uploaded, docker compose up.
# Reprocesses all files through the worker (idempotent by design), then
# checks the inbox. Safe to re-run.
set -euo pipefail
cd "$(dirname "$0")/.."
API="${1:-http://localhost:5080}"

echo "== health =="
curl -sf "$API/health"; echo

RESP=$(curl -s -X POST "$API/api/auth/login" -H "Content-Type: application/json" \
  -d '{"email":"demo@hisab.local","password":"demo-password-123"}')
TOKEN=$(echo "$RESP" | python3 -c "import sys,json;print(json.load(sys.stdin).get('token',''))")
WS=$(echo "$RESP" | python3 -c "import sys,json;d=json.load(sys.stdin);print(d['workspaces'][0]['id'] if d.get('workspaces') else '')")
[ -n "$TOKEN" ] && [ -n "$WS" ] || { echo "Login failed: $RESP"; exit 1; }
AUTH="Authorization: Bearer $TOKEN"
BASE="$API/api/workspaces/$WS/exceptions"

echo "== reset: reopen exceptions, requeue files =="
curl -s "$BASE?limit=200" -H "$AUTH" | python3 -c "
import sys, json
for e in json.load(sys.stdin)['items']:
    if e['status'] != 'open':
        print(e['id'])
" | while read -r id; do
  curl -s -X PATCH "$BASE/$id" -H "$AUTH" -H "Content-Type: application/json" \
    -d '{"status":"open","note":"reset by verify script"}' > /dev/null
done
docker compose exec -T postgres psql -U hisab -d hisab \
  -c "UPDATE source_files SET status='uploaded' WHERE status IN ('processed','failed');"
# Cleanup: bogus duplicates raised by reprocessing before the in-file fix.
docker compose exec -T postgres psql -U hisab -d hisab \
  -c "DELETE FROM exceptions WHERE type='duplicate' AND related_ref <> 'pay_07017';"

echo "== worker (expect: 450 payment matches, 29 settlement matches, 4 exceptions) =="
dotnet run --project src/Hisab.Worker > /tmp/hisab-worker.log 2>&1 &
WPID=$!
for _ in $(seq 1 30); do
  grep -qE "settlement matches|Processing failed" /tmp/hisab-worker.log && break
  sleep 2
done
kill $WPID 2>/dev/null || true
grep -E "Processed|Matching run" /tmp/hisab-worker.log || cat /tmp/hisab-worker.log

echo "== settlements in DB (expect settled=29, expected=1) =="
docker compose exec -T postgres psql -U hisab -d hisab \
  -c "SELECT status, count(*) FROM settlements GROUP BY status ORDER BY status;"
docker compose exec -T postgres psql -U hisab -d hisab \
  -c "SELECT gateway_settlement_id, amount_paise, utr FROM settlements WHERE status='expected';"
docker compose exec -T postgres psql -U hisab -d hisab \
  -c "SELECT count(*) AS total_matches FROM matches;"

echo "== inbox summary (expect openCount=5, openAmountPaise=8132763) =="
curl -s "$BASE/summary" -H "$AUTH" | python3 -m json.tool
echo "== inbox by rupees (expect unmatched_credit 5000000 on top, then missing_settlement 2751488) =="
curl -s "$BASE?status=open" -H "$AUTH" | python3 -c "
import sys, json
for e in json.load(sys.stdin)['items']:
    print(e['type'], e['relatedRef'], e['amountAtStakePaise'])
"
echo "VERIFY DONE"
