#!/usr/bin/env python3
"""Tiny webhook receiver for alert verification: appends each POST as a
JSON line to a file, deduping on Idempotency-Key like a real receiver.
Usage: python3 tools/webhook-receiver.py [port] [logfile]"""
import json, sys
from http.server import BaseHTTPRequestHandler, HTTPServer

port = int(sys.argv[1]) if len(sys.argv) > 1 else 5099
logfile = sys.argv[2] if len(sys.argv) > 2 else "/tmp/hisab-webhooks.log"
seen = set()

class Handler(BaseHTTPRequestHandler):
    def do_POST(self):
        body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
        key = self.headers.get("Idempotency-Key", "")
        if key not in seen:
            seen.add(key)
            with open(logfile, "a") as f:
                f.write(json.dumps({"idempotencyKey": key,
                                    "payload": json.loads(body or b"{}")}) + "\n")
        self.send_response(200); self.end_headers(); self.wfile.write(b"ok")
    def log_message(self, *args):
        pass

print(f"webhook receiver on :{port} -> {logfile}", flush=True)
HTTPServer(("127.0.0.1", port), Handler).serve_forever()
