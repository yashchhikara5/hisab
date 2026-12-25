#!/usr/bin/env python3
"""Deterministic benchmark data: N orders/payments over ceil(N/1000)
days, one bank credit per settlement day, no planted exceptions.
Writes orders.csv, razorpay_settlements.csv, bank_statement.csv and
manifest.json with the exact counts a correct run must produce."""
import argparse, csv, json, os, random
from datetime import date, timedelta

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--rows", type=int, required=True)
    ap.add_argument("--out", required=True)
    args = ap.parse_args()
    os.makedirs(args.out, exist_ok=True)
    rng = random.Random(1234)
    per_day = 1000
    days = (args.rows + per_day - 1) // per_day
    start = date(2025, 1, 1)
    orders, payments, credits = [], [], []
    remaining = args.rows
    for d in range(days):
        day = start + timedelta(days=d)
        count = min(per_day, remaining)
        remaining -= count
        daily_net_paise = 0
        for i in range(count):
            amount = rng.choice([499, 799, 999, 1299, 1499, 1999, 2499])
            oid = f"ord_b{d:04d}{i:04d}"
            fee = round(amount * 0.02, 2)
            gst = round(fee * 0.18, 2)
            orders.append([oid, f"{amount:.2f}", "paid", f"{day}T10:00:00Z"])
            payments.append([f"pay_b{d:04d}{i:04d}", oid, f"{amount:.2f}",
                             f"{fee:.2f}", f"{gst:.2f}", "0.00", "captured",
                             f"{day}T10:05:00Z"])
            daily_net_paise += round((amount - fee - gst) * 100)
        credits.append([f"{day + timedelta(days=2)}",
                        f"RAZORPAY SETTLEMENT {day}", f"UTRB{d:06d}",
                        f"{daily_net_paise / 100:.2f}"])
    def dump(name, header, rows):
        with open(os.path.join(args.out, name), "w", newline="") as f:
            w = csv.writer(f); w.writerow(header); w.writerows(rows)
        print(name, len(rows), "rows")
    dump("orders.csv", ["order_id", "amount", "status", "placed_at"], orders)
    dump("razorpay_settlements.csv",
         ["payment_id", "order_id", "amount", "fee", "gst", "tds", "status", "created_at"],
         payments)
    dump("bank_statement.csv", ["date", "narration", "utr", "credit"], credits)
    manifest = {
        "rows": args.rows, "days": days,
        "expectedPaymentMatches": args.rows,
        "expectedSettlementMatches": days,
        "expectedOpenExceptions": 0,
    }
    with open(os.path.join(args.out, "manifest.json"), "w") as f:
        json.dump(manifest, f, indent=2)
    print("manifest", manifest)

if __name__ == "__main__":
    main()
