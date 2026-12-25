#!/usr/bin/env bash
# Acceptance check for outbox alerts + DLQ replay. Prereqs: API running,
# demo data uploaded, migration 0005 applied.
# Phase 1: fresh exceptions -> 4 webhook alerts (>= Rs1,000 threshold).
# Phase 2: dead webhook -> delivery dead-letters -> replay -> delivered.
set -euo pipefail
cd "$(dirname "$0")/.."
API="${API:-http://localhost:5080}"
LOG=/tmp/hisab-webhooks.log
rm -f "$LOG"

RESP=$(curl -s -X POST "$API/api/auth/login" -H "Content-Type: application/json" \
  -d '{"email":"demo@hisab.local","password":"demo-password-123"}')
TOKEN=$(echo "$RESP" | python3 -c "import sys,json;print(json.load(sys.stdin).get('token',''))")
WS=$(echo "$RESP" | python3 -c "import sys,json;d=json.load(sys.stdin);print(d['workspaces'][0]['id'] if d.get('workspaces') else '')")
[ -n "$TOKEN" ] && [ -n "$WS" ] || { echo "Login failed: $RESP"; exit 1; }
AUTH="Authorization: Bearer $TOKEN"

echo "== reset demo exceptions + alerts, requeue files =="
docker compose exec -T postgres psql -U hisab -d hisab -c "
  DELETE FROM alert_deliveries WHERE outbox_event_id IN
    (SELECT id FROM outbox_events WHERE workspace_id = '$WS');
  DELETE FROM outbox_events WHERE workspace_id = '$WS' AND type = 'exception.detected';
  DELETE FROM exception_events WHERE exception_id IN
    (SELECT id FROM exceptions WHERE workspace_id = '$WS');
  DELETE FROM exceptions WHERE workspace_id = '$WS';
  UPDATE source_files SET status = 'uploaded'
  WHERE workspace_id = '$WS' AND status IN ('processed','failed');"

echo "== phase 1: receiver up, worker relays alerts =="
python3 tools/webhook-receiver.py 5099 "$LOG" > /tmp/hisab-receiver.log 2>&1 &
RPID=$!
Alerts__WebhookUrl=http://127.0.0.1:5099/hook dotnet run --project src/Hisab.Worker \
  > /tmp/hisab-alert-worker.log 2>&1 &
WPID=$!
trap 'kill $RPID $WPID 2>/dev/null || true' EXIT
for _ in $(seq 1 40); do
  N=$( [ -f "$LOG" ] && wc -l < "$LOG" || echo 0 )
  [ "$N" -ge 4 ] && break
  sleep 3
done
kill $WPID 2>/dev/null || true
echo "webhooks received: $(wc -l < "$LOG" 2>/dev/null || echo 0) (expect 4)"
python3 -c "
import json
for line in open('$LOG'):
    p = json.loads(line)['payload']
    print(p['type'], p['relatedRef'], p['amountAtStakePaise'])
"
echo "== alert ledger (expect 4 delivered) =="
curl -s "$API/api/workspaces/$WS/alerts" -H "$AUTH" | python3 -c "
import sys, json
for a in json.load(sys.stdin)['items']:
    print(a['status'], 'attempts=' + str(a['attempts']), a['payload']['type'])
"

echo "== phase 2: dead webhook -> DLQ -> replay =="
kill $RPID 2>/dev/null || true
docker compose exec -T postgres psql -U hisab -d hisab -c "
  DELETE FROM exception_events WHERE exception_id IN
    (SELECT id FROM exceptions WHERE workspace_id = '$WS' AND type = 'unmatched_credit');
  DELETE FROM exceptions WHERE workspace_id = '$WS' AND type = 'unmatched_credit';
  UPDATE source_files SET status = 'uploaded'
  WHERE workspace_id = '$WS' AND source_type = 'bank_statement';" > /dev/null
Alerts__WebhookUrl=http://127.0.0.1:5099/hook Alerts__MaxAttempts=5 Alerts__RetryBaseSeconds=2 \
  dotnet run --project src/Hisab.Worker > /tmp/hisab-alert-worker2.log 2>&1 &
WPID=$!
for _ in $(seq 1 40); do
  DEAD=$(docker compose exec -T postgres psql -U hisab -d hisab -t -A -c "
    SELECT count(*) FROM alert_deliveries d JOIN outbox_events e ON e.id = d.outbox_event_id
    WHERE e.workspace_id = '$WS' AND d.status = 'dead';")
  [ "$DEAD" = "1" ] && break
  sleep 3
done
echo "dead deliveries: $DEAD (expect 1)"
DELIVERY=$(curl -s "$API/api/workspaces/$WS/alerts" -H "$AUTH" | python3 -c "
import sys, json
print([a['deliveryId'] for a in json.load(sys.stdin)['items'] if a['status'] == 'dead'][0])")
python3 tools/webhook-receiver.py 5099 "$LOG" > /tmp/hisab-receiver.log 2>&1 &
RPID=$!
sleep 2
curl -s -X POST "$API/api/workspaces/$WS/alerts/$DELIVERY/replay" -H "$AUTH"; echo
for _ in $(seq 1 20); do
  ST=$(curl -s "$API/api/workspaces/$WS/alerts" -H "$AUTH" | python3 -c "
import sys, json
print([a['status'] for a in json.load(sys.stdin)['items']
       if a['deliveryId'] == '$DELIVERY'][0])")
  [ "$ST" = "delivered" ] && break
  sleep 3
done
echo "replayed delivery status: $ST (expect delivered)"
kill $RPID $WPID 2>/dev/null || true
trap - EXIT
echo "VERIFY DONE"
