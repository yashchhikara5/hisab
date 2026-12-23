#!/usr/bin/env bash
# Demo loop helper: register (or log in), upload the three sample files.
# Usage: bash tools/demo-upload.sh [api-base-url]
set -euo pipefail
API="${1:-http://localhost:5080}"
EMAIL="demo@hisab.local"
PASSWORD="demo-password-123"

field() { python3 -c "import sys,json; d=json.load(sys.stdin); print(eval(sys.argv[1]))" "$1"; }

RESP=$(curl -s -X POST "$API/api/auth/register" -H "Content-Type: application/json" \
  -d "{\"email\":\"$EMAIL\",\"password\":\"$PASSWORD\",\"workspaceName\":\"Demo D2C\"}")
TOKEN=$(echo "$RESP" | field "d.get('token','')")
WS=$(echo "$RESP" | field "d.get('workspace',{}).get('id','')")

if [ -z "$TOKEN" ]; then
  echo "Register did not return a token (account may exist); logging in..."
  RESP=$(curl -s -X POST "$API/api/auth/login" -H "Content-Type: application/json" \
    -d "{\"email\":\"$EMAIL\",\"password\":\"$PASSWORD\"}")
  TOKEN=$(echo "$RESP" | field "d.get('token','')")
  WS=$(echo "$RESP" | field "d['workspaces'][0]['id'] if d.get('workspaces') else ''")
fi

if [ -z "$TOKEN" ] || [ -z "$WS" ]; then
  echo "Auth failed. Response was:"; echo "$RESP"; exit 1
fi
echo "Workspace: $WS"

upload() {
  echo "Uploading $1 ($2)..."
  curl -s -X POST "$API/api/workspaces/$WS/files" -H "Authorization: Bearer $TOKEN" \
    -F "file=@$1" -F "sourceType=$2" ${3:+-F "gateway=$3"}
  echo
}

upload samples/orders.csv orders
upload samples/razorpay_settlements.csv gateway_settlement razorpay
upload samples/bank_statement.csv bank_statement

echo
echo "Done. Now run the worker:  dotnet run --project src/Hisab.Worker"
echo "Then check: matches=450, exceptions=3 (duplicate, fee drift, orphan refund)."
