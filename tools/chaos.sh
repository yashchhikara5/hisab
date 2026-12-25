#!/usr/bin/env bash
# Chaos checks (API must be running):
#  1. Kill -9 the worker mid-processing; restart; final state must equal
#     the manifest exactly (effectively-once via lease + idempotent writes).
#  2. Two workers concurrently; no double-processing, same final state.
#  3. Re-upload identical files; hash dedupe makes it a no-op.
# Usage: bash tools/chaos.sh [rows]
set -euo pipefail
cd "$(dirname "$0")/.."
ROWS="${1:-100000}"
API="${API:-http://localhost:5080}"
DIR="/tmp/hisab-bench-$ROWS"
[ -f "$DIR/manifest.json" ] || python3 tools/seed/generate_benchmark.py --rows "$ROWS" --out "$DIR"

register() {
  local email="chaos-$1-$(date +%s)@hisab.local"
  curl -s -X POST "$API/api/auth/register" -H "Content-Type: application/json" \
    -d "{\"email\":\"$email\",\"password\":\"chaos-password-123\",\"workspaceName\":\"Chaos $1\"}"
}
upload_all() { # token ws
  curl -s -X POST "$API/api/workspaces/$2/files" -H "Authorization: Bearer $1" \
    -F "file=@$DIR/orders.csv" -F "sourceType=orders" > /dev/null
  curl -s -X POST "$API/api/workspaces/$2/files" -H "Authorization: Bearer $1" \
    -F "file=@$DIR/razorpay_settlements.csv" -F "sourceType=gateway_settlement" \
    -F "gateway=razorpay" > /dev/null
  curl -s -X POST "$API/api/workspaces/$2/files" -H "Authorization: Bearer $1" \
    -F "file=@$DIR/bank_statement.csv" -F "sourceType=bank_statement" > /dev/null
}
wait_processed() { # ws
  for _ in $(seq 1 180); do
    local done
    done=$(docker compose exec -T postgres psql -U hisab -d hisab -t -A \
      -c "SELECT count(*) FROM source_files WHERE workspace_id='$1' AND status='processed';")
    [ "$done" = "3" ] && return 0
    sleep 5
  done
  echo "TIMEOUT waiting for processing in workspace $1"; return 1
}
report() { # label ws
  echo "-- $1 final state (expect payment_matches=$ROWS, open_exceptions=0)"
  docker compose exec -T postgres psql -U hisab -d hisab -t -A -c "
    SELECT 'payment_matches=' || count(*) FROM match_items mi
      JOIN matches m ON m.id = mi.match_id
      WHERE m.workspace_id = '$2' AND mi.item_type = 'payment';"
  docker compose exec -T postgres psql -U hisab -d hisab -t -A -c "
    SELECT 'payments=' || count(*) FROM payments WHERE workspace_id = '$2';"
  docker compose exec -T postgres psql -U hisab -d hisab -t -A -c "
    SELECT 'open_exceptions=' || count(*) FROM exceptions
      WHERE workspace_id = '$2' AND status IN ('open','investigating');"
}

echo "== chaos 1: kill -9 worker mid-processing =="
RESP=$(register kill)
TOKEN=$(echo "$RESP" | python3 -c "import sys,json;print(json.load(sys.stdin)['token'])")
WS=$(echo "$RESP" | python3 -c "import sys,json;print(json.load(sys.stdin)['workspace']['id'])")
upload_all "$TOKEN" "$WS"
dotnet run --project src/Hisab.Worker > /tmp/hisab-chaos-kill.log 2>&1 &
WPID=$!
sleep 3
kill -9 $WPID 2>/dev/null || true
# dotnet run spawns the app as a child; kill any surviving worker too.
pkill -9 -f Hisab.Worker 2>/dev/null || true
echo "worker killed; file states:"
docker compose exec -T postgres psql -U hisab -d hisab -t -A \
  -c "SELECT original_filename || '=' || status FROM source_files WHERE workspace_id='$WS';"
# Stuck 'processing' files are reclaimed after 10 minutes by design;
# for the test, fast-forward the clock on that guard.
docker compose exec -T postgres psql -U hisab -d hisab -c "
  UPDATE source_files SET processing_started_at = now() - interval '11 minutes'
  WHERE workspace_id = '$WS' AND status = 'processing';" > /dev/null
dotnet run --project src/Hisab.Worker > /tmp/hisab-chaos-restart.log 2>&1 &
WPID=$!
wait_processed "$WS"
kill $WPID 2>/dev/null || true
report "kill+restart" "$WS"

echo "== chaos 2: two workers concurrently =="
RESP=$(register dual)
TOKEN=$(echo "$RESP" | python3 -c "import sys,json;print(json.load(sys.stdin)['token'])")
WS=$(echo "$RESP" | python3 -c "import sys,json;print(json.load(sys.stdin)['workspace']['id'])")
upload_all "$TOKEN" "$WS"
dotnet run --project src/Hisab.Worker > /tmp/hisab-chaos-a.log 2>&1 &
A=$!
dotnet run --project src/Hisab.Worker > /tmp/hisab-chaos-b.log 2>&1 &
B=$!
wait_processed "$WS"
kill $A $B 2>/dev/null || true
report "dual workers" "$WS"

echo "== chaos 3: re-upload identical files (hash dedupe no-op) =="
upload_all "$TOKEN" "$WS"
docker compose exec -T postgres psql -U hisab -d hisab -t -A -c "
  SELECT 'source_files=' || count(*) FROM source_files WHERE workspace_id = '$WS';"
echo "(expect source_files=3)"
echo "CHAOS DONE rows=$ROWS"
