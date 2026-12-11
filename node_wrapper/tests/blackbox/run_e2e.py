#!/usr/bin/env python3
"""
Dockerized blackbox E2E test for UniSKv2 NodeWrapper + newrouter against the real
pullable third-party A2A image ghcr.io/inference-gateway/mock-agent:latest.
"""

import json
import os
import subprocess
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

HERE = Path(__file__).resolve().parent
WRAPPER_DIR = HERE.parent.parent
REPO_ROOT = WRAPPER_DIR.parent
BUILDER_SCRIPT = REPO_ROOT / "node_builder" / "unisk-wrap.sh"
COMPOSE_FILE = HERE / "docker-compose.e2e.yml"

ROUTER_URL = "http://127.0.0.1:18080"
NODE_URL = "http://127.0.0.1:19000"
BASE_IMAGE = os.environ.get("MOCK_A2A_IMAGE", "ghcr.io/inference-gateway/mock-agent:latest")
UPSTREAM_PORT = os.environ.get("MOCK_A2A_PORT", "8080")


def run(cmd: list[str], cwd: Path | None = None):
    print(f"$ {' '.join(cmd)}", flush=True)
    subprocess.run(cmd, cwd=cwd, check=True)


def http_json(method: str, url: str, body: dict | None = None, headers: dict | None = None):
    data = json.dumps(body).encode("utf-8") if body is not None else None
    req_headers = {"Accept": "application/json, text/event-stream"}
    if data is not None:
        req_headers["Content-Type"] = "application/json"
    if headers:
        req_headers.update(headers)

    req = urllib.request.Request(url, data=data, headers=req_headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=15) as resp:
            return resp.status, resp.read().decode("utf-8", errors="replace"), dict(resp.headers)
    except urllib.error.HTTPError as err:
        return err.code, err.read().decode("utf-8", errors="replace"), dict(err.headers)


def wait_for(desc: str, predicate, timeout_s: float = 60.0):
    deadline = time.time() + timeout_s
    last_err = None
    while time.time() < deadline:
        try:
            if predicate():
                print(f"[ok] {desc}", flush=True)
                return
        except Exception as exc:
            last_err = exc
        time.sleep(1.0)
    raise RuntimeError(f"Timed out waiting for {desc} (last error: {last_err})")


# UNISK_E2E_PREBUILT=1: use the images unisk-wrapper:latest and blackbox-newrouter:latest as they are
# (CI builds them beforehand with a shared cache: `docker buildx bake router wrapper --load`).
PREBUILT = os.environ.get("UNISK_E2E_PREBUILT") == "1"


def main():
    # 1. Build wrapper image + wrap real third-party mock-agent image
    if not PREBUILT:
        run(["docker", "build", "-t", "unisk-wrapper:latest", str(WRAPPER_DIR)])
    run([
        str(BUILDER_SCRIPT),
        BASE_IMAGE,
        "unisk-mock-agent:e2e",
        "--upstream-port",
        UPSTREAM_PORT,
    ])

    compose = ["docker", "compose", "-f", str(COMPOSE_FILE)]
    try:
        run(compose + ["up", "-d"] + ([] if PREBUILT else ["--build"]))

        # 2. Verify Router JWKS endpoint
        def check_jwks():
            status, body, _ = http_json("GET", f"{ROUTER_URL}/.well-known/jwks.json")
            if status != 200:
                return False
            doc = json.loads(body)
            return doc["keys"][0]["kty"] == "EC" and doc["keys"][0]["alg"] == "ES256"

        wait_for("newrouter /.well-known/jwks.json", check_jwks)

        # 3. Verify wrapped mock-agent registered & ready
        def check_node_ready():
            status, body, _ = http_json("GET", f"{NODE_URL}/healthz")
            if status != 200:
                return False
            doc = json.loads(body)
            return doc.get("ready") is True and doc.get("nodeId") == "mock-agent"

        wait_for("wrapped mock-agent /healthz ready", check_node_ready)

        # 4. Verify direct unauthenticated A2A request is rejected with 401
        status, _, _ = http_json(
            "POST",
            NODE_URL,
            {"jsonrpc": "2.0", "id": "1", "method": "message/send", "params": {}},
        )
        assert status == 401, f"Expected 401 for unauthenticated direct call, got {status}"
        print("[ok] Direct unauthenticated call rejected with 401", flush=True)

        # 5. Verify wrapped agent card is reachable & rewritten to node public URL
        status, body, _ = http_json("GET", f"{NODE_URL}/.well-known/agent-card.json")
        assert status == 200, f"Expected 200 for agent-card.json, got {status}"
        card = json.loads(body)
        assert card.get("url") == "http://mock-agent:9000", f"Unexpected card url: {card.get('url')}"
        print(f"[ok] Rewritten AgentCard verified (name={card.get('name')!r})", flush=True)

        # 6. Call newrouter MCP get_nodes + send_task against wrapped mock-agent
        mcp_headers = {"Authorization": "Bearer e2e-caller-token"}
        init_status, init_body, init_resp_headers = http_json(
            "POST",
            f"{ROUTER_URL}/mcp",
            {
                "jsonrpc": "2.0",
                "id": "init-1",
                "method": "initialize",
                "params": {
                    "protocolVersion": "2025-03-26",
                    "capabilities": {},
                    "clientInfo": {"name": "blackbox-e2e", "version": "1.0"},
                },
            },
            headers=mcp_headers,
        )
        assert init_status == 200, f"MCP initialize failed: {init_status} {init_body}"
        session_id = init_resp_headers.get("Mcp-Session-Id") or init_resp_headers.get("mcp-session-id")
        if session_id:
            mcp_headers["Mcp-Session-Id"] = session_id

        call_status, call_body, _ = http_json(
            "POST",
            f"{ROUTER_URL}/mcp",
            {
                "jsonrpc": "2.0",
                "id": "call-1",
                "method": "tools/call",
                "params": {
                    "name": "get_nodes",
                    "arguments": {"query": "mock agent"},
                },
            },
            headers=mcp_headers,
        )
        assert call_status == 200 and "mock-agent" in call_body, f"get_nodes failed: {call_status} {call_body}"
        print("[ok] newrouter MCP get_nodes discovered wrapped mock-agent", flush=True)

        send_status, send_body, _ = http_json(
            "POST",
            f"{ROUTER_URL}/mcp",
            {
                "jsonrpc": "2.0",
                "id": "call-2",
                "method": "tools/call",
                "params": {
                    "name": "send_task",
                    "arguments": {
                        "node_id": "mock-agent",
                        "message": {
                            "role": "user",
                            "parts": [{"kind": "text", "text": "ping from UniSKv2 E2E"}],
                        },
                    },
                },
            },
            headers=mcp_headers,
        )
        assert send_status == 200 and '"isError":true' not in send_body, f"send_task failed: {send_status} {send_body}"
        print("[ok] newrouter MCP send_task succeeded end-to-end against wrapped mock-agent!", flush=True)
    except Exception:
        # show what the containers said before they're removed (CI has no other way to see it)
        subprocess.run(compose + ["logs", "--no-color", "--timestamps"], check=False)
        raise
    finally:
        run(compose + ["down", "-v", "--remove-orphans"])


if __name__ == "__main__":
    main()
