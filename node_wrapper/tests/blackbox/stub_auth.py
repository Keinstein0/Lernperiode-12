#!/usr/bin/env python3
"""Minimal auth_node stub for isolated Router + NodeWrapper blackbox E2E testing."""

import json
import uuid
from http.server import BaseHTTPRequestHandler, HTTPServer


class StubAuthHandler(BaseHTTPRequestHandler):
    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0"))
        body = json.loads(self.rfile.read(length) or b"{}")

        if self.path == "/auth/nodes":
            node_id = body.get("nodeId") or body.get("node_id") or f"node-{uuid.uuid4().hex[:8]}"
            self._send_json(200, {"nodeId": node_id, "secret": "stub-secret"})
        elif self.path == "/auth/permissions/check":
            self._send_json(200, {"allowed": True})
        elif self.path == "/auth/permissions/filter":
            node_ids = body.get("nodeIds") or body.get("node_ids") or []
            self._send_json(200, {"allowedNodeIds": node_ids})
        else:
            self._send_json(404, {"error": f"Unknown path {self.path}"})

    def do_GET(self):
        if self.path == "/healthz":
            self._send_json(200, {"ok": True})
        else:
            self._send_json(404, {"error": "not found"})

    def _send_json(self, status: int, payload: dict):
        raw = json.dumps(payload).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def log_message(self, format, *args):
        print(f"[stub-auth] {format % args}", flush=True)


if __name__ == "__main__":
    server = HTTPServer(("0.0.0.0", 5100), StubAuthHandler)
    print("[stub-auth] Listening on :5100", flush=True)
    server.serve_forever()
