#!/usr/bin/env bash
# Acceptance check for manual match/unmatch + export. Prereqs: API
# running, demo data processed, migration 0006 applied.
# Manually matches the fee-drift payment, unmatches a system match,
# reprocesses, and proves both human decisions survive. Restores demo
# state at the end.
set -euo pipefail
cd "$(dirname "$0")/.."
API="${API:-http://localhost:5080}"

RESP=$(curl -s -X POST "$API/api/auth/login" -H "Content-Type: application/json" \
  -d '{"email":"demo@hisab.local","password":"demo-password-123"}')
TOKEN=$(echo "$RESP" | python3 -c "import sys,json;print(json.load(sys.stdin).get('token',''))")
WS=$(echo "$RESP" | python3 -c "import sys,json;d=json.load(sys.stdin);print(d['workspaces'][0]['id'] if d.get('workspaces') else '')")
[ -n "$TOKEN" ] && [ -n "$WS" ] || { echo "Login failed: $RESP"; exit 1; }
AUTH="Authorization: Bearer $TOKEN"
BASE="$API/api/workspaces/$WS"

echo "== manual match fee-drift payment pay_05000 -> ord_05000 =="
curl -s -X POST "$BASE/matches" -H "$AUTH" -H "Content-Type: application/json" \
  -d '{"paymentRef":"pay_05000","orderRef":"ord_05000","note":"Fee drift confirmed with gateway; match manually."}'
echo
echo "== dashboard (expect matchedPaymentCount=451, matchedPercentByValue=100) =="
curl -s "$BASE/dashboard" -H "$AUTH" | python3 -c "
import sys, json; d = json.load(sys.stdin)
print('matched:', d['matching']['matchedPaymentCount'], d['matching']['matchedPercentByValue'], '%')
print('open exceptions:', d['exceptions']['openCount'])"
echo "== fee_drift exception (expect resolved) =="
curl -s "$BASE/exceptions?type=fee_drift" -H "$AUTH" | python3 -c "
import sys, json
for e in json.load(sys.stdin)['items']: print(e['type'], e['status'], e['resolutionNote'])"

echo "== unmatch one system match =="
SYS_ID=$(curl -s "$BASE/matches?limit=500" -H "$AUTH" | python3 -c "
import sys, json
items = json.load(sys.stdin)['items']
m = [x for x in items if x['createdBy'] == 'system' and x['left']['type'] == 'payment'][0]
print(m['id']); print(m['left']['ref'], file=sys.stderr)")
curl -s -o /dev/null -w "unmatch http %{http_code} (expect 204)\n" \
  -X DELETE "$BASE/matches/$SYS_ID" -H "$AUTH"

echo "== reprocess all files; human decisions must survive =="
docker compose exec -T postgres psql -U hisab -d hisab -c "
  UPDATE source_files SET status='uploaded'
  WHERE workspace_id='$WS' AND status IN ('processed','failed');" > /dev/null
dotnet run --project src/Hisab.Worker > /tmp/hisab-manual-worker.log 2>&1 &
WPID=$!
trap 'kill $WPID 2>/dev/null || true' EXIT
for _ in $(seq 1 40); do
  DONE=$(docker compose exec -T postgres psql -U hisab -d hisab -t -A -c "
    SELECT count(*) FROM source_files WHERE workspace_id='$WS' AND status='processed';")
  [ "$DONE" = "3" ] && break
  sleep 3
done
kill $WPID 2>/dev/null || true
trap - EXIT
curl -s "$BASE/dashboard" -H "$AUTH" | python3 -c "
import sys, json; d = json.load(sys.stdin)
print('after reprocess matched:', d['matching']['matchedPaymentCount'],
      '(expect 450 = 451 manual-included minus 1 excluded)')"
docker compose exec -T postgres psql -U hisab -d hisab -t -A -c "
  SELECT 'manual_matches=' || count(*) FROM matches
  WHERE workspace_id='$WS' AND created_by <> 'system';
  SELECT 'exclusions=' || count(*) FROM manual_exclusions WHERE workspace_id='$WS';
  SELECT 'audit_events=' || count(*) FROM match_events WHERE workspace_id='$WS';"

echo "== exports =="
curl -s "$BASE/export/exceptions.csv" -H "$AUTH" -o /tmp/hisab-exceptions.csv
curl -s "$BASE/export/matches.csv" -H "$AUTH" -o /tmp/hisab-matches.csv
echo "exceptions.csv lines: $(wc -l < /tmp/hisab-exceptions.csv) (expect 6 = header + 5)"
echo "matches.csv lines: $(wc -l < /tmp/hisab-matches.csv) (expect 480 = header + 479)"
head -2 /tmp/hisab-exceptions.csv

echo "== restore demo state =="
docker compose exec -T postgres psql -U hisab -d hisab -c "
  DELETE FROM manual_exclusions WHERE workspace_id='$WS';
  DELETE FROM match_items WHERE match_id IN
    (SELECT id FROM matches WHERE workspace_id='$WS' AND created_by <> 'system');
  DELETE FROM matches WHERE workspace_id='$WS' AND created_by <> 'system';
  UPDATE exceptions SET status='open', resolved_at=NULL, resolution_note=NULL
  WHERE workspace_id='$WS' AND type='fee_drift';
  UPDATE source_files SET status='uploaded'
  WHERE workspace_id='$WS' AND status IN ('processed','failed');" > /dev/null
dotnet run --project src/Hisab.Worker > /tmp/hisab-manual-restore.log 2>&1 &
WPID=$!
for _ in $(seq 1 40); do
  DONE=$(docker compose exec -T postgres psql -U hisab -d hisab -t -A -c "
    SELECT count(*) FROM source_files WHERE workspace_id='$WS' AND status='processed';")
  [ "$DONE" = "3" ] && break
  sleep 3
done
kill $WPID 2>/dev/null || true
curl -s "$BASE/dashboard" -H "$AUTH" | python3 -c "
import sys, json; d = json.load(sys.stdin)
print('restored matched:', d['matching']['matchedPaymentCount'],
      'open exceptions:', d['exceptions']['openCount'], '(expect 450 / 5)')"
echo "VERIFY DONE"
