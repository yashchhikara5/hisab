#!/usr/bin/env bash
# Acceptance check for the dashboard API + UI. Prereqs: API running,
# demo data processed (run tools/verify-settlements.sh first).
set -euo pipefail
API="${1:-http://localhost:5080}"

echo "== UI served at / =="
curl -sf "$API/" | grep -o "<title>[^<]*</title>"

RESP=$(curl -s -X POST "$API/api/auth/login" -H "Content-Type: application/json" \
  -d '{"email":"demo@hisab.local","password":"demo-password-123"}')
TOKEN=$(echo "$RESP" | python3 -c "import sys,json;print(json.load(sys.stdin).get('token',''))")
WS=$(echo "$RESP" | python3 -c "import sys,json;d=json.load(sys.stdin);print(d['workspaces'][0]['id'] if d.get('workspaces') else '')")
[ -n "$TOKEN" ] && [ -n "$WS" ] || { echo "Login failed: $RESP"; exit 1; }

echo "== dashboard =="
curl -s "$API/api/workspaces/$WS/dashboard" -H "Authorization: Bearer $TOKEN" \
  | python3 -m json.tool
curl -s "$API/api/workspaces/$WS/dashboard" -H "Authorization: Bearer $TOKEN" | python3 -c "
import sys, json
d = json.load(sys.stdin)
checks = [
    ('orders.count', d['orders']['count'], 451),
    ('orders.valuePaise', d['orders']['valuePaise'], 59844900),
    ('payments.capturedCount', d['payments']['capturedCount'], 451),
    ('payments.grossPaise', d['payments']['grossPaise'], 59844900),
    ('payments.feePaise', d['payments']['feePaise'], 1198148),
    ('payments.gstPaise', d['payments']['gstPaise'], 215829),
    ('payments.netPaise', d['payments']['netPaise'], 58430923),
    ('matching.matchedPaymentCount', d['matching']['matchedPaymentCount'], 450),
    ('matching.matchedValuePaise', d['matching']['matchedValuePaise'], 59595000),
    ('matching.matchedPercentByValue', d['matching']['matchedPercentByValue'], 99.58),
    ('settlements.count', d['settlements']['count'], 30),
    ('settlements.settledCount', d['settlements']['settledCount'], 29),
    ('settlements.settledAmountPaise', d['settlements']['settledAmountPaise'], 55679435),
    ('settlements.expectedAmountPaise', d['settlements']['expectedAmountPaise'], 2751488),
    ('bankCredits.count', d['bankCredits']['count'], 30),
    ('exceptions.openCount', d['exceptions']['openCount'], 5),
    ('exceptions.openAmountPaise', d['exceptions']['openAmountPaise'], 8132763),
]
failed = [(k, got, want) for k, got, want in checks if got != want]
for k, got, want in failed:
    print(f'FAIL {k}: got {got}, want {want}')
print('ALL CHECKS PASS' if not failed else f'{len(failed)} CHECKS FAILED')
sys.exit(1 if failed else 0)
"
echo "VERIFY DONE — open $API in a browser, log in (demo prefilled)"
