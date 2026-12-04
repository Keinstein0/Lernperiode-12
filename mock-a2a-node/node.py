"""
Mock A2A node for the UniSKv2 stack. Python standard library only.

What it does, in the router's terms (newrouter/):
  * registers itself:  POST {ROUTER_URL}/nodes/register   (X-Registration-Token)
  * stays alive:       POST {ROUTER_URL}/nodes/heartbeat  (Bearer <router token>)
  * serves A2A:        GET  /.well-known/agent-card.json
                       POST /   JSON-RPC 2.0, both method-name generations:
                            message/send            | SendMessage
                            message/stream          | SendStreamingMessage   (SSE)
                            tasks/get               | GetTask
                            tasks/cancel            | CancelTask
                            tasks/resubscribe       | SubscribeToTask        (SSE)
                            agent/authenticatedExtendedCard | GetExtendedAgentCard
  * simulates work:    submitted -> working -> completed, with an artifact that
                       echoes the request. Text containing "fail" ends failed,
                       "slow" takes 20x longer (time to cancel it).
  * checks the caller: every JSON-RPC call must carry a router invoke token, an
                       ES256 JWT verified against {ROUTER_URL}/.well-known/jwks.json
                       (aud = this node id, scope a2a:invoke, iss, exp), each token
                       accepted once (jti), so a captured one can't be replayed.
  * keeps its token:   heartbeat answers carry a renewed token; it's saved to
                       STATE_FILE with the node's secret (handed out at the first
                       registration), so a restarted node can carry on, and a node
                       whose token stopped working re-registers with the secret.
  * test hooks:        GET /health; with MOCK_TEST_HOOKS=1 also GET /_mock/calls
                       (what the router sent, incl. task contents) and POST /_mock/reset

The router currently speaks the A2A v0.3 method names and only accepts numeric
heartbeat statuses (Free=0, Busy=1), so that's what this node sends/answers.
"""

from __future__ import annotations

import base64
import hashlib
import json
import os
import threading
import time
import urllib.error
import urllib.request
import uuid
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

# ── config ──────────────────────────────────────────────────────────────────

ROUTER_URL = os.getenv("ROUTER_URL", "http://127.0.0.1:8080").rstrip("/")
REGISTRATION_TOKEN = os.getenv("REGISTRATION_TOKEN", "")
VERIFY_TOKENS = os.getenv("VERIFY_TOKENS", "1") == "1"           # check the router's JWT signature
ROUTER_ISSUER = os.getenv("ROUTER_ISSUER", "uniskv2-router")     # router's RouterAuth:Issuer
JWKS_URL = os.getenv("JWKS_URL", f"{ROUTER_URL}/.well-known/jwks.json")
NODE_ID = os.getenv("NODE_ID", "mock-a2a-1")
PORT = int(os.getenv("PORT", "9000"))
PUBLIC_URL = os.getenv("PUBLIC_URL", f"http://127.0.0.1:{PORT}")  # what the router calls
NODE_NAME = os.getenv("NODE_NAME", "Mock A2A node")
NODE_DESCRIPTION = os.getenv("NODE_DESCRIPTION", "Simulated worker that echoes tasks back")
NODE_SKILLS = [s.strip() for s in os.getenv("NODE_SKILLS", "echo").split(";") if s.strip()]
CAPABILITIES = [s.strip() for s in os.getenv("CAPABILITIES", "echo").split(",") if s.strip()]
WORKSPACE_MODES = [s.strip() for s in os.getenv("WORKSPACE_MODES", "files").split(",") if s.strip()]
STEP_SECONDS = float(os.getenv("TASK_STEP_SECONDS", "1"))
HEARTBEAT_SECONDS = float(os.getenv("HEARTBEAT_SECONDS", "20"))
REGISTER = os.getenv("REGISTER", "1") == "1"                    # 0 for unit tests
STATE_FILE = os.getenv("STATE_FILE", "")                         # keeps the router token across restarts

TERMINAL = {"completed", "failed", "canceled", "rejected"}
FREE, BUSY = 0, 1   # router's NodeStatus enum


def now() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


def log(msg: str) -> None:
    print(f"[{NODE_ID}] {msg}", flush=True)


# ── agent card ──────────────────────────────────────────────────────────────

def agent_card() -> dict:
    """A2A v1.0 AgentCard; the router's A2A library requires all of these fields."""
    return {
        "name": NODE_NAME,
        "description": NODE_DESCRIPTION,
        "version": "1.0.0",
        "supportedInterfaces": [{"url": PUBLIC_URL, "protocolBinding": "JSONRPC", "protocolVersion": "1.0"}],
        "capabilities": {"streaming": True, "pushNotifications": False, "extendedAgentCard": True},
        "skills": [{"id": s.lower().replace(" ", "-"), "name": s, "description": f"{s} ({NODE_DESCRIPTION})",
                    "tags": [s.lower()]} for s in NODE_SKILLS],
        "defaultInputModes": ["text/plain"],
        "defaultOutputModes": ["text/plain"],
    }


# ── state ───────────────────────────────────────────────────────────────────

class State:
    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.tasks: dict[str, dict] = {}
        self.calls: list[dict] = []          # every JSON-RPC call, for tests
        self.router_token: str | None = None
        self.secret: str | None = None             # from the first registration; proves who we are
        self.registered = threading.Event()
        self.heartbeats = 0

    def reset(self) -> None:
        with self.lock:
            self.tasks.clear()
            self.calls.clear()

    def busy(self) -> bool:
        with self.lock:
            return any(t["status"]["state"] not in TERMINAL for t in self.tasks.values())


STATE = State()


# ── tasks ───────────────────────────────────────────────────────────────────

class RpcError(Exception):
    def __init__(self, code: int, message: str):
        super().__init__(message)
        self.code, self.message = code, message


def text_of(message: dict) -> str:
    return " ".join(p.get("text", "") for p in message.get("parts", []) if isinstance(p, dict)).strip()


def snapshot(task: dict, history_length: int | None = None) -> dict:
    t = json.loads(json.dumps(task))
    if history_length is not None:
        t["history"] = t["history"][-history_length:] if history_length > 0 else []
    return t


def create_task(params: dict) -> dict:
    """A new task, or (message.taskId) a further message for a running task, as in A2A: the node
    picks task ids; a caller can't create a task under an id of its choosing."""
    message = params.get("message")
    if not isinstance(message, dict) or not isinstance(message.get("parts"), list):
        raise RpcError(-32602, "params.message with parts is required")
    if message.get("taskId"):
        with STATE.lock:
            task = STATE.tasks.get(str(message["taskId"]))
            if task is None:
                raise RpcError(-32001, "Task not found")
            if task["status"]["state"] in TERMINAL:
                raise RpcError(-32002, "Task is already finished")
            task["history"].append(message)
            return task
    task_id = str(uuid.uuid4())
    with STATE.lock:
        task = {
            "kind": "task",
            "id": task_id,
            "contextId": message.get("contextId") or str(uuid.uuid4()),
            "status": {"state": "submitted", "timestamp": now()},
            "history": [message],
            "artifacts": [],
            "metadata": {"node": NODE_ID},
        }
        STATE.tasks[task_id] = task
    text = text_of(message)
    threading.Thread(target=run_task, args=(task_id, text), daemon=True).start()
    return task


def set_state(task_id: str, state: str, note: str | None = None) -> bool:
    with STATE.lock:
        task = STATE.tasks.get(task_id)
        if task is None or task["status"]["state"] in TERMINAL:
            return False
        task["status"] = {"state": state, "timestamp": now()}
        if note:
            task["status"]["message"] = {"kind": "message", "role": "agent", "messageId": str(uuid.uuid4()),
                                         "parts": [{"kind": "text", "text": note}]}
        return True


def run_task(task_id: str, text: str) -> None:
    step = STEP_SECONDS * (20 if "slow" in text.lower() else 1)
    time.sleep(step)
    if not set_state(task_id, "working"):
        return
    time.sleep(step)
    if "fail" in text.lower():
        set_state(task_id, "failed", "Simulated failure (the request contained 'fail').")
        return
    with STATE.lock:
        task = STATE.tasks.get(task_id)
        if task is None or task["status"]["state"] in TERMINAL:
            return
        task["artifacts"].append({"artifactId": str(uuid.uuid4()), "name": "result",
                                  "parts": [{"kind": "text", "text": f"[{NODE_ID}] done: {text}"}]})
    set_state(task_id, "completed", "Finished.")


def wait_until_terminal(task_id: str, timeout: float) -> None:
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        with STATE.lock:
            if STATE.tasks[task_id]["status"]["state"] in TERMINAL:
                return
        time.sleep(0.05)


def get_task(params: dict) -> dict:
    with STATE.lock:
        task = STATE.tasks.get(str(params.get("id")))
        if task is None:
            raise RpcError(-32001, "Task not found")
        return snapshot(task, params.get("historyLength"))


def cancel_task(params: dict) -> dict:
    task_id = str(params.get("id"))
    with STATE.lock:
        if task_id not in STATE.tasks:
            raise RpcError(-32001, "Task not found")
    if not set_state(task_id, "canceled", "Canceled on request."):
        raise RpcError(-32002, "Task cannot be canceled (already finished)")
    return get_task({"id": task_id})


# ── router token: ES256 (ECDSA P-256 + SHA-256) JWT ─────────────────────────
# Plain-Python P-256 so the mock needs no packages. Only verification matters here;
# it's not constant-time, which is fine for a test double.

P = 2**256 - 2**224 + 2**192 + 2**96 - 1
N = 0xFFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551
A = P - 3
B = 0x5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B
G = (0x6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296,
     0x4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5)


def ec_add(p1, p2):
    if p1 is None:
        return p2
    if p2 is None:
        return p1
    (x1, y1), (x2, y2) = p1, p2
    if x1 == x2 and (y1 + y2) % P == 0:
        return None
    if p1 == p2:
        lam = (3 * x1 * x1 + A) * pow(2 * y1, -1, P) % P
    else:
        lam = (y2 - y1) * pow(x2 - x1, -1, P) % P
    x3 = (lam * lam - x1 - x2) % P
    return x3, (lam * (x1 - x3) - y1) % P


def ec_mul(k: int, point):
    result = None
    while k:
        if k & 1:
            result = ec_add(result, point)
        point = ec_add(point, point)
        k >>= 1
    return result


def on_curve(q) -> bool:
    x, y = q
    return 0 <= x < P and 0 <= y < P and (y * y - (x * x * x + A * x + B)) % P == 0


def es256_verify(q, data: bytes, sig: bytes) -> bool:
    """ECDSA P-256/SHA-256 with the JWS signature format (r || s, 32 bytes each)."""
    if len(sig) != 64 or not on_curve(q):
        return False
    r, s_ = int.from_bytes(sig[:32], "big"), int.from_bytes(sig[32:], "big")
    if not (0 < r < N and 0 < s_ < N):
        return False
    z = int.from_bytes(hashlib.sha256(data).digest(), "big")
    w = pow(s_, -1, N)
    point = ec_add(ec_mul(z * w % N, G), ec_mul(r * w % N, q))
    return point is not None and point[0] % N == r


def b64url(data: str) -> bytes:
    return base64.urlsafe_b64decode(data + "=" * (-len(data) % 4))


_JWKS: dict[str, tuple[int, int]] = {}
_SEEN_JTIS: dict[str, int] = {}        # jti -> exp: each invoke token works once (no replay)
_SEEN_LOCK = threading.Lock()


def jwks_key(kid: str):
    """The router's public key for kid; refetches the JWKS once for an unknown kid."""
    if kid not in _JWKS:
        with urllib.request.urlopen(JWKS_URL, timeout=5) as r:
            for k in json.load(r).get("keys", []):
                if k.get("kty") == "EC" and k.get("crv") == "P-256":
                    _JWKS[k["kid"]] = (int.from_bytes(b64url(k["x"]), "big"), int.from_bytes(b64url(k["y"]), "big"))
    return _JWKS.get(kid)


def token_ok(auth_header: str) -> tuple[bool, str]:
    """The router calls nodes with an ES256 JWT: aud = this node, scope a2a:invoke (RouterTokenService)."""
    if not auth_header.startswith("Bearer ") or len(auth_header) <= 7:
        return False, "missing bearer token"
    if not VERIFY_TOKENS:
        return True, "present (not verified: VERIFY_TOKENS=0)"
    try:
        h64, p64, s64 = auth_header[7:].strip().split(".")
        header, claims = json.loads(b64url(h64)), json.loads(b64url(p64))
    except Exception:
        return False, "malformed token"
    if header.get("alg") != "ES256":
        return False, f"alg {header.get('alg')!r} is not ES256"
    try:
        key = jwks_key(str(header.get("kid")))
    except OSError as e:
        return False, f"JWKS not reachable ({e.__class__.__name__})"
    if key is None:
        return False, "unknown kid"
    if not es256_verify(key, f"{h64}.{p64}".encode(), b64url(s64)):
        return False, "bad signature"
    if claims.get("iss") != ROUTER_ISSUER:
        return False, f"issuer {claims.get('iss')!r}"
    if claims.get("aud") != NODE_ID:
        return False, f"token is for {claims.get('aud')}, not {NODE_ID}"
    if claims.get("scope") != "a2a:invoke":
        return False, f"scope {claims.get('scope')!r} is not a2a:invoke"
    if not isinstance(claims.get("exp"), int) or claims["exp"] < time.time():
        return False, "expired"
    jti = claims.get("jti")
    if not isinstance(jti, str) or not jti:
        return False, "missing jti"
    with _SEEN_LOCK:
        now_ = time.time()
        for old in [j for j, exp in _SEEN_JTIS.items() if exp < now_]:
            del _SEEN_JTIS[old]
        if jti in _SEEN_JTIS:
            return False, "replayed token"
        _SEEN_JTIS[jti] = claims["exp"]
    return True, "verified"


def test_hooks() -> bool:
    """/_mock/calls (full task contents) and /_mock/reset are for the test stack only."""
    return os.getenv("MOCK_TEST_HOOKS", "0") == "1"


# ── HTTP ────────────────────────────────────────────────────────────────────

SEND = {"message/send", "SendMessage"}
STREAM = {"message/stream", "SendStreamingMessage"}
GET = {"tasks/get", "GetTask"}
CANCEL = {"tasks/cancel", "CancelTask"}
RESUBSCRIBE = {"tasks/resubscribe", "SubscribeToTask"}
EXT_CARD = {"agent/authenticatedExtendedCard", "agent/getAuthenticatedExtendedCard", "GetExtendedAgentCard"}


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args) -> None:  # quiet
        pass

    # body that may be chunked (the router's HttpClient sends chunked JSON)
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

    def _json(self, code: int, obj) -> None:
        body = json.dumps(obj).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self) -> None:
        if self.path in ("/.well-known/agent-card.json", "/.well-known/agent.json"):
            return self._json(200, agent_card())
        if self.path == "/health":
            return self._json(200, {"ok": True, "registered": STATE.registered.is_set(),
                                     "heartbeats": STATE.heartbeats, "busy": STATE.busy()})
        if self.path == "/_mock/calls" and test_hooks():
            with STATE.lock:
                return self._json(200, list(STATE.calls))
        self._json(404, {"error": "not found"})

    def do_POST(self) -> None:
        raw = self._body()
        if self.path == "/_mock/reset" and test_hooks():
            STATE.reset()
            return self._json(200, {"ok": True})
        if self.path not in ("/", "/a2a"):
            return self._json(404, {"error": "not found"})
        try:
            req = json.loads(raw or b"null")
        except json.JSONDecodeError:
            return self._json(200, {"jsonrpc": "2.0", "id": None, "error": {"code": -32700, "message": "Parse error"}})
        if not isinstance(req, dict) or req.get("jsonrpc") != "2.0" or "method" not in req:
            return self._json(200, {"jsonrpc": "2.0", "id": None, "error": {"code": -32600, "message": "Invalid Request"}})

        rid, method, params = req.get("id"), req["method"], req.get("params") or {}
        ok, why = token_ok(self.headers.get("Authorization", ""))
        with STATE.lock:
            STATE.calls.append({"method": method, "params": params, "auth": why, "at": now()})
        if not ok:
            body = json.dumps({"jsonrpc": "2.0", "id": rid, "error": {"code": -32001, "message": f"Unauthorized: {why}"}}).encode()
            self.send_response(401)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return

        if method in STREAM or method in RESUBSCRIBE:
            return self._stream(rid, method, params)
        try:
            if method in SEND:
                task = create_task(params)
                blocking = (params.get("configuration") or {}).get("blocking")
                if blocking:
                    wait_until_terminal(task["id"], timeout=60)
                result = get_task({"id": task["id"]})
            elif method in GET:
                result = get_task(params)
            elif method in CANCEL:
                result = cancel_task(params)
            elif method in EXT_CARD:
                result = {**agent_card(), "metadata": {"extended": True, "node": NODE_ID}}
            else:
                raise RpcError(-32601, f"Method not found: {method}")
            self._json(200, {"jsonrpc": "2.0", "id": rid, "result": result})
        except RpcError as e:
            self._json(200, {"jsonrpc": "2.0", "id": rid, "error": {"code": e.code, "message": e.message}})

    def _stream(self, rid, method: str, params: dict) -> None:
        """Server-sent events: the task, then status/artifact updates until it ends."""
        try:
            task = create_task(params) if method in STREAM else get_task(params)
        except RpcError as e:
            return self._json(200, {"jsonrpc": "2.0", "id": rid, "error": {"code": e.code, "message": e.message}})
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-cache")
        self.send_header("Connection", "close")
        self.end_headers()

        def emit(result: dict) -> None:
            self.wfile.write(f"data: {json.dumps({'jsonrpc': '2.0', 'id': rid, 'result': result})}\n\n".encode())
            self.wfile.flush()

        emit(get_task({"id": task["id"]}))
        last_state, sent_artifacts = None, 0
        while True:
            current = get_task({"id": task["id"]})
            for art in current["artifacts"][sent_artifacts:]:
                emit({"kind": "artifact-update", "taskId": current["id"], "contextId": current["contextId"],
                      "artifact": art, "lastChunk": True})
            sent_artifacts = len(current["artifacts"])
            state = current["status"]["state"]
            if state != last_state:
                emit({"kind": "status-update", "taskId": current["id"], "contextId": current["contextId"],
                      "status": current["status"], "final": state in TERMINAL})
                last_state = state
            if state in TERMINAL:
                break
            time.sleep(0.1)
        self.close_connection = True


# ── router client ───────────────────────────────────────────────────────────

def post(path: str, body: dict, headers: dict) -> tuple[int, dict | str]:
    req = urllib.request.Request(ROUTER_URL + path, data=json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **headers}, method="POST")
    try:
        with urllib.request.urlopen(req, timeout=10) as r:
            txt = r.read().decode()
            return r.status, json.loads(txt) if txt else {}
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode()[:300]


def load_state() -> None:
    """Restore the router token and the node's secret saved by an earlier run."""
    try:
        saved = json.load(open(STATE_FILE))
        if saved.get("nodeId") == NODE_ID and saved.get("routerUrl") == ROUTER_URL:
            STATE.router_token, STATE.secret = saved.get("token"), saved.get("secret")
    except (OSError, ValueError, TypeError):
        pass


def save_state() -> None:
    if STATE_FILE:
        fd = os.open(STATE_FILE, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
        with os.fdopen(fd, "w") as f:
            json.dump({"nodeId": NODE_ID, "routerUrl": ROUTER_URL,
                       "token": STATE.router_token, "secret": STATE.secret}, f)


def register() -> bool:
    """Register, or re-register with the saved secret (after a restart, a lost token or a
    new router key). The secret is handed out once, at the first registration."""
    body = {"nodeId": NODE_ID, "hostUrl": PUBLIC_URL, "capabilities": CAPABILITIES,
            "workspaceModes": WORKSPACE_MODES, "agentCard": agent_card()}
    if STATE.secret:
        body["secret"] = STATE.secret
    status, answer = post("/nodes/register", body, {"X-Registration-Token": REGISTRATION_TOKEN})
    if status == 200:
        STATE.router_token = answer["token"]
        STATE.secret = answer.get("secret") or STATE.secret
        save_state()
        log(f"{'re-registered' if 'secret' in body else 'registered'} with {ROUTER_URL} as {answer['nodeId']}")
        return True
    if status == 401 and STATE.secret:
        log("the saved secret is no longer valid (node deleted?); registering as a new node")
        STATE.secret = None
        save_state()
        return register()
    if status == 409:
        log("router already knows this node id and there is no saved secret for it. "
            "An admin can delete the node, or reset with `docker compose down -v`.")
    else:
        log(f"registration failed: HTTP {status} {answer}")
    return False


def heartbeat() -> int:
    status, body = post("/nodes/heartbeat", {"nodeId": NODE_ID, "status": BUSY if STATE.busy() else FREE},
                        {"Authorization": f"Bearer {STATE.router_token}"})
    if status == 200:
        STATE.heartbeats += 1
        if isinstance(body, dict) and body.get("token"):   # the router renews the token on every heartbeat
            STATE.router_token = body["token"]
            save_state()
    else:
        log(f"heartbeat rejected: HTTP {status} {body}")
    return status


def register_loop() -> None:
    """Get a router token (saved one, or register), then heartbeat forever.
    If the router stops accepting the token (401) or forgot the node (404), register again."""
    load_state()
    if STATE.router_token:
        log("reusing saved router token")
    delay = 1.0
    while True:
        try:
            if not STATE.router_token:
                if not register():
                    time.sleep(delay)
                    delay = min(delay * 2, 30)
                    continue
            elif not STATE.registered.is_set():
                if heartbeat() in (401, 404):        # saved token no longer good
                    STATE.router_token = None
                    continue
            STATE.registered.set()
            delay = 1.0
            time.sleep(HEARTBEAT_SECONDS)
            if heartbeat() in (401, 404):
                STATE.router_token = None
                STATE.registered.clear()
        except OSError as e:
            log(f"router not reachable ({e.__class__.__name__}); retrying")
            time.sleep(delay)
            delay = min(delay * 2, 30)


def serve() -> ThreadingHTTPServer:
    server = ThreadingHTTPServer(("0.0.0.0", PORT), Handler)
    server.daemon_threads = True
    return server


if __name__ == "__main__":
    srv = serve()
    log(f"A2A on {PUBLIC_URL} (listening on :{PORT})")
    if REGISTER:
        threading.Thread(target=register_loop, daemon=True).start()
    srv.serve_forever()
