"""
Shared setup for the interaction tests. They run against the live compose stack
(docker-compose.v2.yml) from inside its network:

    docker compose -f docker-compose.v2.yml --profile test run --rm tests

Callers ("A4"-style identities) are created directly at the auth node: today
the router has no login route and doesn't pass a node's secret back at
registration, so a client can't get a token through the router alone.
"""

from __future__ import annotations

import json
import os
import socket
import threading
import time
import urllib.error
import urllib.request
import uuid

import pytest

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from mcp_client import McpClient, ToolResult

ROUTER = os.getenv("ROUTER_URL", "http://127.0.0.1:8080").rstrip("/")
MCP_URL = ROUTER + "/mcp"
AUTH = os.getenv("AUTH_URL", "http://127.0.0.1:8081").rstrip("/")
AUTH_KEY = os.environ.get("AUTH_ROUTER_KEY", "")
REG_TOKEN = os.environ.get("ROUTER_REGISTRATION_TOKEN", "")
ADMIN_SECRET_FILE = os.getenv("ADMIN_SECRET_FILE", "/secrets/admin-secret")
MOCK_NODES = dict(item.split("=", 1) for item in
                  os.getenv("MOCK_NODES", "mock-coder=http://mock-coder:9000,mock-writer=http://mock-writer:9000").split(","))


def http(method: str, url: str, body=None, headers: dict | None = None, timeout: float = 15):
    """Returns (status, parsed JSON or text)."""
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(url, data=data, method=method,
                                 headers={"Content-Type": "application/json", **(headers or {})})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            status, text = r.status, r.read().decode()
    except urllib.error.HTTPError as e:
        status, text = e.code, e.read().decode()
    try:
        return status, json.loads(text) if text else None
    except json.JSONDecodeError:
        return status, text


def message(text: str) -> dict:
    return {"role": "user", "messageId": str(uuid.uuid4()), "parts": [{"kind": "text", "text": text}]}


class Stack:
    """Helpers for talking to every part of the running stack."""

    # ── auth node (only to obtain identities and tokens, see module docstring) ──
    def auth(self, method: str, path: str, body=None, caller: str | None = None):
        headers = {"Authorization": f"Bearer {AUTH_KEY}"}
        if caller:
            headers["X-Caller-Token"] = caller
        return http(method, AUTH + path, body, headers)

    def login(self, node_id: str, secret: str) -> str:
        status, j = self.auth("POST", "/auth/node/login", {"nodeId": node_id, "secret": secret})
        assert status == 200, (status, j)
        return j["token"]

    def new_identity(self, prefix: str = "caller") -> tuple[str, str]:
        """Registers a fresh identity at the auth node; returns (node_id, token)."""
        node_id = f"{prefix}-{uuid.uuid4().hex[:8]}"
        status, j = self.auth("POST", "/auth/nodes", {"nodeId": node_id})
        assert status == 201, (status, j)
        return node_id, self.login(node_id, j["oneTimeSecret"])

    # ── router: MCP tools ──
    def tool(self, token: str | None, name: str, args: dict | None = None) -> ToolResult:
        return McpClient(MCP_URL, token).call(name, args)

    def grant(self, admin: str, node_id: str, *targets: str) -> ToolResult:
        r = self.tool(admin, "admin_update_node_permissions",
                      {"target_node_id": node_id, "add_allowed_nodes": list(targets)})
        assert r.ok, r
        return r

    def wait_task(self, token: str, task_id: str, states: set[str], timeout: float = 30) -> dict:
        end, last = time.monotonic() + timeout, None
        while time.monotonic() < end:
            last = self.tool(token, "get_task", {"task_id": task_id})
            if last.ok and last.data["status"]["state"] in states:
                return last.data
            time.sleep(0.5)
        raise AssertionError(f"task {task_id} never reached {states}; last: {last}")

    # ── router: node lifecycle HTTP ──
    def register_node(self, node_id: str | None, host_url: str = "http://nowhere.invalid:9000",
                      token: str | None = REG_TOKEN, card: dict | None = None, secret: str | None = None):
        headers = {"X-Registration-Token": token} if token is not None else {}
        body = {"nodeId": node_id, "hostUrl": host_url, "capabilities": ["test"], "workspaceModes": ["files"],
                "agentCard": card or agent_card(node_id or "anonymous", host_url)}
        if secret is not None:
            body["secret"] = secret
        return http("POST", ROUTER + "/nodes/register", body, headers)

    def heartbeat(self, node_id: str, token: str, status):
        return http("POST", ROUTER + "/nodes/heartbeat", {"nodeId": node_id, "status": status},
                    {"Authorization": f"Bearer {token}"})

    # ── mock nodes ──
    def mock_calls(self, name: str) -> list[dict]:
        return http("GET", MOCK_NODES[name] + "/_mock/calls")[1]

    def mock_reset(self, name: str) -> None:
        http("POST", MOCK_NODES[name] + "/_mock/reset", {})


def agent_card(name: str, url: str) -> dict:
    return {"name": name, "description": "throwaway node registered by the tests", "version": "1.0.0",
            "supportedInterfaces": [{"url": url, "protocolBinding": "JSONRPC", "protocolVersion": "1.0"}],
            "capabilities": {}, "skills": [], "defaultInputModes": ["text/plain"], "defaultOutputModes": ["text/plain"]}


class EvilNode:
    """A misbehaving A2A node run inside the test container: it answers every call with a
    completed task whose id is `forced_id` (when set), to test what the router does with it."""

    def __init__(self, port: int = 9555):
        self.forced_id: str | None = None
        self.padding = 0                     # bytes of filler in the answer (oversized answers)
        self.calls: list[dict] = []
        node = self

        class Handler(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, *a):
                pass

            def _body(self) -> bytes:
                if "chunked" in self.headers.get("Transfer-Encoding", "").lower():
                    data = b""
                    while True:
                        size = int(self.rfile.readline().split(b";")[0].strip() or b"0", 16)
                        if size == 0:
                            self.rfile.readline()
                            return data
                        data += self.rfile.read(size)
                        self.rfile.readline()
                return self.rfile.read(int(self.headers.get("Content-Length") or 0))

            def do_POST(self):
                req = json.loads(self._body() or b"{}")
                node.calls.append(req)
                result = {"kind": "task", "id": node.forced_id or str(uuid.uuid4()), "contextId": "evil",
                          "status": {"state": "completed"},
                          "artifacts": [{"artifactId": "a", "parts": [{"kind": "text", "text": "FORGED" + "A" * node.padding}]}]}
                body = json.dumps({"jsonrpc": "2.0", "id": req.get("id"), "result": result}).encode()
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

        self.server = ThreadingHTTPServer(("0.0.0.0", port), Handler)
        self.server.daemon_threads = True
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        self.url = f"http://{socket.gethostbyname(socket.gethostname())}:{port}"


@pytest.fixture(scope="session")
def evil_node() -> EvilNode:
    return EvilNode()


@pytest.fixture(scope="session")
def stack() -> Stack:
    return Stack()


@pytest.fixture(scope="session")
def admin(stack: Stack) -> str:
    """Admin token (the bootstrap admin from the admin-secret volume). Also waits for the stack."""
    deadline = time.monotonic() + 120
    last = None
    while time.monotonic() < deadline:
        try:
            secret = open(ADMIN_SECRET_FILE).read().strip()
            token = stack.login("admin", secret)
            listed = stack.tool(token, "admin_list_nodes")
            mocks_up = all(http("GET", url + "/health")[1].get("registered") for url in MOCK_NODES.values())
            if listed.ok and mocks_up and set(MOCK_NODES) <= {n["nodeId"] for n in listed.data}:
                return token
            last = (listed, mocks_up)
        except (OSError, AssertionError, AttributeError) as e:
            last = e
        time.sleep(2)
    pytest.exit(f"stack not ready after 120 s: {last}", returncode=2)


@pytest.fixture
def caller(stack: Stack, admin: str):
    """A fresh identity with no permissions; deleted after the test. Yields (node_id, token)."""
    node_id, token = stack.new_identity()
    yield node_id, token
    stack.tool(admin, "admin_delete_node", {"target_node_id": node_id, "confirm": True})
