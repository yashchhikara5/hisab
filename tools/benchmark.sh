#!/usr/bin/env bash
# Benchmark: generate N rows, fresh workspace, upload, process, verify
# counts against the manifest, report phase timings.
# Usage: bash tools/benchmark.sh [rows]   (API must be running)
set -euo pipefail
cd "$(dirname "$0")/.."
ROWS="${1:-10000}"
API="${API:-http://localhost:5080}"
DIR="/tmp/hisab-bench-$ROWS"
EMAIL="bench-$ROWS-$(date +%s)@hisab.local"

python3 tools/seed/generate_benchmark.py --rows "$ROWS" --out "$DIR"

RESP=$(curl -s -X POST "$API/api/auth/register" -H "Content-Type: application/json" \
  -d "{\"email\":\"$EMAIL\",\"password\":\"bench-password-123\",\"workspaceName\":\"Bench $ROWS\"}")
TOKEN=$(echo "$RESP" | python3 -c "import sys,json;print(json.load(sys.stdin).get('token',''))")
WS=$(echo "$RESP" | python3 -c "import sys,json;d=json.load(sys.stdin);print(d.get('workspace',{}).get('id',''))")
[ -n "$TOKEN" ] && [ -n "$WS" ] || { echo "Register failed: $RESP"; exit 1; }
echo "workspace $WS ($EMAIL)"

upload() {
  curl -s -X POST "$API/api/workspaces/$WS/files" -H "Authorization: Bearer $TOKEN" \
    -F "file=@$1" -F "sourceType=$2" ${3:+-F "gateway=$3"} > /dev/null
  echo "uploaded $1"
}
START=$(python3 -c "import time;print(time.time())")
upload "$DIR/orders.csv" orders
upload "$DIR/razorpay_settlements.csv" gateway_settlement razorpay
upload "$DIR/bank_statement.csv" bank_statement

dotnet run --project src/Hisab.Worker > "/tmp/hisab-bench-$ROWS.log" 2>&1 &
WPID=$!
trap 'kill $WPID 2>/dev/null || true' EXIT
echo "worker running (pid $WPID), waiting for 3 files processed..."
for _ in $(seq 1 180); do
  DONE=$(docker compose exec -T postgres psql -U hisab -d hisab -t -A \
    -c "SELECT count(*) FROM source_files WHERE workspace_id='$WS' AND status='processed';")
  [ "$DONE" = "3" ] && break
  sleep 5
done
END=$(python3 -c "import time;print(time.time())")
kill $WPID 2>/dev/null || true
trap - EXIT

python3 -c "print(f'wall clock upload+process: {$END-$START:.1f}s')"
echo "== phase timings =="
docker compose exec -T postgres psql -U hisab -d hisab -c "
SELECT sf.original_filename, sf.row_count, pj.phase_timings
FROM processing_jobs pj JOIN source_files sf ON sf.id = pj.source_file_id
WHERE sf.workspace_id = '$WS' AND pj.status = 'succeeded'
ORDER BY sf.created_at;"
echo "== counts vs manifest =="
docker compose exec -T postgres psql -U hisab -d hisab -t -A -c "
SELECT 'payment_matches=' || count(*) FROM match_items mi
  JOIN matches m ON m.id = mi.match_id
  WHERE m.workspace_id = '$WS' AND mi.item_type = 'payment';"
docker compose exec -T postgres psql -U hisab -d hisab -t -A -c "
SELECT 'settlement_matches=' || count(*) FROM match_items mi
  JOIN matches m ON m.id = mi.match_id
  WHERE m.workspace_id = '$WS' AND mi.item_type = 'settlement';"
docker compose exec -T postgres psql -U hisab -d hisab -t -A -c "
SELECT 'open_exceptions=' || count(*) FROM exceptions
  WHERE workspace_id = '$WS' AND status IN ('open','investigating');"
cat "$DIR/manifest.json"
grep -E "Matching run" "/tmp/hisab-bench-$ROWS.log" | tail -1 || true
echo "BENCHMARK DONE rows=$ROWS"
