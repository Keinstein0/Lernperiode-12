#!/usr/bin/env python3
"""Minimal auth_node stub for isolated Router + NodeWrapper blackbox E2E testing."""

import json
import uuid
from http.server import BaseHTTPRequestHandler, HTTPServer


class StubAuthHandler(BaseHTTPRequestHandler):
    def _read_body(self) -> bytes:
        # The router's HttpClient (PostAsJsonAsync) sends chunked bodies, without Content-Length.
        if "chunked" in self.headers.get("Transfer-Encoding", "").lower():
            data = b""
            while True:
                size = int(self.rfile.readline().split(b";")[0].strip() or b"0", 16)
                if size == 0:
                    self.rfile.readline()
                    return data
                data += self.rfile.read(size)
                self.rfile.readline()
        return self.rfile.read(int(self.headers.get("Content-Length", "0")))

    def do_POST(self):
        body = json.loads(self._read_body() or b"{}")

        if self.path == "/auth/nodes":
            node_id = body.get("nodeId") or body.get("node_id") or f"node-{uuid.uuid4().hex[:8]}"
            self._send_json(201, {"nodeId": node_id, "oneTimeSecret": "stub-secret"})
        elif self.path == "/auth/permissions/check":
            # Like auth_node: the router needs to know who the caller is (task ownership, R1).
            caller = body.get("callerToken") or ""
            self._send_json(200, {"allowed": bool(caller), "reason": "stub",
                                  "callerNodeId": f"caller-{caller[-8:]}" if caller else None})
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
