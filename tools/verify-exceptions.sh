#!/usr/bin/env bash
# Acceptance check for the exceptions inbox API against the demo workspace.
# Prereqs: API running, demo data uploaded + worker processed (450 matches).
# Safe to re-run: it reopens exceptions first, then exercises the lifecycle.
set -euo pipefail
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

echo "== reset: reopen any non-open exceptions =="
curl -s "$BASE?limit=200" -H "$AUTH" | python3 -c "
import sys, json
for e in json.load(sys.stdin)['items']:
    if e['status'] != 'open':
        print(e['id'])
" | while read -r id; do
  curl -s -X PATCH "$BASE/$id" -H "$AUTH" -H "Content-Type: application/json" \
    -d '{"status":"open","note":"reset by verify script"}' > /dev/null
done

echo "== inbox (expect total=3, order: duplicate 249900, orphan_refund 129900, fee_drift 1475) =="
curl -s "$BASE?status=open" -H "$AUTH" | python3 -m json.tool

echo "== summary (expect openCount=3, openAmountPaise=381275) =="
curl -s "$BASE/summary" -H "$AUTH" | python3 -m json.tool

FEE_ID=$(curl -s "$BASE?type=fee_drift" -H "$AUTH" | python3 -c "import sys,json;print(json.load(sys.stdin)['items'][0]['id'])")

echo "== lifecycle: fee_drift open -> investigating -> comment -> resolved =="
curl -s -X PATCH "$BASE/$FEE_ID" -H "$AUTH" -H "Content-Type: application/json" \
  -d '{"status":"investigating"}' | python3 -c "import sys,json;d=json.load(sys.stdin);print('status:',d['status'])"
curl -s -X POST "$BASE/$FEE_ID/comments" -H "$AUTH" -H "Content-Type: application/json" \
  -d '{"note":"Gateway charged 2.5% instead of 2% on this payment."}' > /dev/null
curl -s -X PATCH "$BASE/$FEE_ID" -H "$AUTH" -H "Content-Type: application/json" \
  -d '{"status":"resolved","note":"Confirmed fee drift; raised with gateway."}' \
  | python3 -c "import sys,json;d=json.load(sys.stdin);print('status:',d['status'],'resolvedAt:',d['resolvedAt'])"

echo "== invalid transition resolved -> investigating (expect 409) =="
curl -s -o /dev/null -w "%{http_code}\n" -X PATCH "$BASE/$FEE_ID" -H "$AUTH" \
  -H "Content-Type: application/json" -d '{"status":"investigating"}'

echo "== write-off without note (expect 400) =="
DUP_ID=$(curl -s "$BASE?type=duplicate" -H "$AUTH" | python3 -c "import sys,json;print(json.load(sys.stdin)['items'][0]['id'])")
curl -s -o /dev/null -w "%{http_code}\n" -X PATCH "$BASE/$DUP_ID" -H "$AUTH" \
  -H "Content-Type: application/json" -d '{"status":"written_off"}'

echo "== detail + audit trail for fee_drift =="
curl -s "$BASE/$FEE_ID" -H "$AUTH" | python3 -m json.tool

echo "== final summary (expect openCount=2) =="
curl -s "$BASE/summary" -H "$AUTH" | python3 -c "import sys,json;d=json.load(sys.stdin);print('openCount:',d['openCount'],'openAmountPaise:',d['openAmountPaise'])"
echo "VERIFY DONE"
