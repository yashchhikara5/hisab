#!/usr/bin/env python3
"""Deterministic demo data for Hisab: a fictional D2C brand, 30 days of
orders/settlements/bank credits, with planted exceptions:
duplicate payment, fee drift, orphan refund, missing settlement,
unmatched bank credit. Synthetic only — no real business data."""
import argparse, csv, os, random
from datetime import date, timedelta

def main():
    ap = argparse.ArgumentParser(); ap.add_argument("--out", default="samples")
    ap.add_argument("--days", type=int, default=30); args = ap.parse_args()
    os.makedirs(args.out, exist_ok=True); rng = random.Random(42)
    start = date.today() - timedelta(days=args.days)
    orders, payments, credits = [], [], []
    for d in range(args.days):
        day = start + timedelta(days=d); daily_net = 0.0
        for i in range(rng.randint(8, 20)):
            oid = f"ord_{d:02d}{i:03d}"; amount = rng.choice([499, 799, 999, 1299, 1499, 1999, 2499])
            orders.append([oid, f"{amount:.2f}", "paid", f"{day}T10:00:00Z"])
            fee = round(amount * 0.02, 2); gst = round(fee * 0.18, 2)
            if d == 5 and i == 0: fee = round(amount * 0.025, 2); gst = round(fee * 0.18, 2)  # planted fee drift
            payments.append([f"pay_{d:02d}{i:03d}", oid, f"{amount:.2f}", f"{fee:.2f}", f"{gst:.2f}", "0.00", "captured", f"{day}T10:05:00Z"])
            daily_net += amount - fee - gst
        if d == 7: payments.append(payments[-1])  # planted duplicate
        if d == 9: payments.append(["pay_orphan1", "ord_ghost", "1299.00", "25.98", "4.68", "0.00", "refunded", f"{day}T12:00:00Z"])
        if d != 12:  # day 12 settlement never reaches the bank (planted missing settlement)
            credits.append([f"{day + timedelta(days=2)}", f"RAZORPAY SETTLEMENT {day}", f"UTR{d:06d}", f"{daily_net:.2f}"])
    credits.append([f"{start + timedelta(days=15)}", "NEFT UNKNOWN PAYER", "UTR999999", "50000.00"])  # planted unmatched credit
    def dump(name, header, rows):
        with open(os.path.join(args.out, name), "w", newline="") as f:
            w = csv.writer(f); w.writerow(header); w.writerows(rows)
        print(name, len(rows), "rows")
    dump("orders.csv", ["order_id","amount","status","placed_at"], orders)
    dump("razorpay_settlements.csv", ["payment_id","order_id","amount","fee","gst","tds","status","created_at"], payments)
    dump("bank_statement.csv", ["date","narration","utr","credit"], credits)

if __name__ == "__main__": main()
