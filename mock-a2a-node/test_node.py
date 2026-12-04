"""Unit tests for the mock A2A node. Standard library only:  python -m unittest -v test_node.py"""

import base64
import hashlib
import http.client
import json
import os
import secrets
import socket
import threading
import time
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


def free_port() -> int:
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


ROUTER_PORT, NODE_PORT = free_port(), free_port()
STATE_PATH = os.path.join(__import__("tempfile").mkdtemp(), "registration.json")
os.environ.update(ROUTER_URL=f"http://127.0.0.1:{ROUTER_PORT}", REGISTRATION_TOKEN="reg-secret", STATE_FILE=STATE_PATH, MOCK_TEST_HOOKS="1",
                  NODE_ID="unit-node", PORT=str(NODE_PORT),
                  TASK_STEP_SECONDS="0.05", HEARTBEAT_SECONDS="0.1", REGISTER="0",
                  NODE_DESCRIPTION="writes python code", NODE_SKILLS="code review;refactoring")

import node  # noqa: E402  (configured through the environment above)


# ── a router signing key, like RouterTokenService's ──

def b64u(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


class Key:
    def __init__(self, kid: str):
        self.kid, self.d = kid, secrets.randbelow(node.N - 1) + 1
        self.q = node.ec_mul(self.d, node.G)

    def jwk(self) -> dict:
        x, y = (c.to_bytes(32, "big") for c in self.q)
        return {"kty": "EC", "crv": "P-256", "use": "sig", "alg": "ES256", "kid": self.kid, "x": b64u(x), "y": b64u(y)}

    def sign(self, data: bytes) -> bytes:
        z = int.from_bytes(hashlib.sha256(data).digest(), "big")
        while True:
            k = secrets.randbelow(node.N - 1) + 1
            r = node.ec_mul(k, node.G)[0] % node.N
            s_ = pow(k, -1, node.N) * (z + r * self.d) % node.N
            if r and s_:
                return r.to_bytes(32, "big") + s_.to_bytes(32, "big")


ROUTER_KEY = Key("router-kid")


def router_token(aud="unit-node", exp_in=60, scope="a2a:invoke", iss="uniskv2-router",
                 key=ROUTER_KEY, kid=None, alg="ES256") -> str:
    """What RouterTokenService.IssueNodeInvokeToken produces."""
    now = int(time.time())
    h = b64u(json.dumps({"alg": alg, "typ": "JWT", "kid": kid or key.kid}).encode())
    p = b64u(json.dumps({"iss": iss, "sub": "router", "aud": aud, "scope": scope,
                         "iat": now, "exp": now + exp_in, "jti": secrets.token_hex(8)}).encode())
    return f"{h}.{p}.{b64u(key.sign(f'{h}.{p}'.encode()))}"


# A fake router: serves its JWKS, records registration + heartbeats, renews tokens.
ROUTER_SEEN: list[tuple[str, dict, dict]] = []


class FakeRouter(BaseHTTPRequestHandler):
    def log_message(self, *a): pass

    def _send(self, obj):
        data = json.dumps(obj).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        self._send({"keys": [ROUTER_KEY.jwk()]})

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        ROUTER_SEEN.append((self.path, dict(self.headers), body))
        if self.path == "/nodes/register":
            if body.get("secret") not in (None, "sk_unit"):
                return self._send_status(401)
            answer = {"nodeId": body.get("nodeId"), "token": "re-token" if body.get("secret") else "router-token",
                      "expiresAt": "2099-01-01T00:00:00Z"}
            if not body.get("secret"):
                answer["secret"] = "sk_unit"           # only on the first registration
            return self._send(answer)
        if ROUTER_MODE["reject_heartbeats"]:          # e.g. the router got a new signing key
            ROUTER_MODE["reject_heartbeats"] -= 1
            return self._send_status(401)
        n = sum(p == "/nodes/heartbeat" for p, _, _ in ROUTER_SEEN)
        self._send({"ok": True, "lastSeen": "2099-01-01T00:00:00Z", "token": f"renewed-{n}"})

    def _send_status(self, code):
        self.send_response(code)
        self.send_header("Content-Length", "0")
        self.end_headers()


ROUTER_MODE = {"reject_heartbeats": 0}
ROUTER = ThreadingHTTPServer(("127.0.0.1", ROUTER_PORT), FakeRouter)


def setUpModule():
    threading.Thread(target=ROUTER.serve_forever, daemon=True).start()


def tearDownModule():
    ROUTER.shutdown()


def call(method, path, body=None, token=None, chunked=False, raw=None):
    conn = http.client.HTTPConnection("127.0.0.1", NODE_PORT, timeout=10)
    headers = {"Content-Type": "application/json"}
    if token is not None:
        headers["Authorization"] = f"Bearer {token}"
    data = raw if raw is not None else (json.dumps(body).encode() if body is not None else None)
    if chunked and data is not None:
        headers["Transfer-Encoding"] = "chunked"
        conn.putrequest(method, path)
        for k, v in headers.items():
            conn.putheader(k, v)
        conn.endheaders()
        for i in range(0, len(data), 7):
            part = data[i:i + 7]
            conn.send(f"{len(part):x}\r\n".encode() + part + b"\r\n")
        conn.send(b"0\r\n\r\n")
    else:
        conn.request(method, path, body=data, headers=headers)
    r = conn.getresponse()
    text = r.read().decode()
    conn.close()
    return r.status, r.getheader("Content-Type", ""), text


def rpc(method, params=None, token="valid", **kw):
    tok = router_token() if token == "valid" else token
    status, ctype, text = call("POST", "/", {"jsonrpc": "2.0", "id": "1", "method": method, "params": params or {}},
                               token=tok, **kw)
    return status, json.loads(text) if "json" in ctype else text


def message(text, **extra):
    return {"message": {"role": "user", "messageId": "m-" + text[:8], "parts": [{"kind": "text", "text": text}], **extra}}


def wait_state(task_id, states, timeout=5):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        _, j = rpc("tasks/get", {"id": task_id})
        if j["result"]["status"]["state"] in states:
            return j["result"]
        time.sleep(0.02)
    raise AssertionError(f"task {task_id} never reached {states}")


class NodeTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.server = node.serve()
        threading.Thread(target=cls.server.serve_forever, daemon=True).start()

    @classmethod
    def tearDownClass(cls):
        cls.server.shutdown()

    def setUp(self):
        node.STATE.reset()

    # ── discovery ──
    def test_agent_card_has_every_field_the_router_requires(self):
        status, _, text = call("GET", "/.well-known/agent-card.json")
        card = json.loads(text)
        self.assertEqual(status, 200)
        for field in ("name", "description", "version", "supportedInterfaces", "capabilities", "skills",
                      "defaultInputModes"):
            self.assertIn(field, card)
        self.assertEqual(card["supportedInterfaces"][0]["protocolBinding"], "JSONRPC")
        self.assertEqual([s["name"] for s in card["skills"]], ["code review", "refactoring"])

    def test_extended_card_under_both_method_names(self):
        for m in ("agent/authenticatedExtendedCard", "GetExtendedAgentCard"):
            _, j = rpc(m)
            self.assertTrue(j["result"]["metadata"]["extended"], m)

    # ── tasks ──
    def test_send_runs_a_task_to_completed_with_an_echo_artifact(self):
        for method in ("message/send", "SendMessage"):
            _, j = rpc(method, message(f"hello via {method}"))
            task = j["result"]
            self.assertEqual(task["kind"], "task")
            self.assertEqual(task["status"]["state"], "submitted")
            done = wait_state(task["id"], {"completed"})
            self.assertIn(f"hello via {method}", done["artifacts"][0]["parts"][0]["text"])

    def test_blocking_send_returns_the_finished_task(self):
        _, j = rpc("message/send", {**message("block"), "configuration": {"blocking": True}})
        self.assertEqual(j["result"]["status"]["state"], "completed")

    def test_context_id_is_kept(self):
        _, j = rpc("message/send", message("ctx", contextId="ctx-42"))
        self.assertEqual(j["result"]["contextId"], "ctx-42")

    def test_fail_text_ends_failed(self):
        _, j = rpc("message/send", message("please fail"))
        self.assertEqual(wait_state(j["result"]["id"], {"failed", "completed"})["status"]["state"], "failed")

    def test_cancel_running_then_finished(self):
        _, j = rpc("tasks/cancel", {"id": rpc("message/send", message("slow job"))[1]["result"]["id"]})
        self.assertEqual(j["result"]["status"]["state"], "canceled")
        _, j = rpc("CancelTask", {"id": j["result"]["id"]})
        self.assertEqual(j["error"]["code"], -32002)

    def test_get_unknown_task_and_history_length(self):
        self.assertEqual(rpc("tasks/get", {"id": "nope"})[1]["error"]["code"], -32001)
        task_id = rpc("message/send", message("hist"))[1]["result"]["id"]
        self.assertEqual(rpc("GetTask", {"id": task_id, "historyLength": 0})[1]["result"]["history"], [])
        self.assertEqual(len(rpc("tasks/get", {"id": task_id, "historyLength": 5})[1]["result"]["history"]), 1)

    def test_streaming_sends_task_then_updates_until_final(self):
        status, text = rpc("message/stream", message("stream me"))
        self.assertEqual(status, 200)
        events = [json.loads(l[5:])["result"] for l in text.splitlines() if l.startswith("data:")]
        self.assertEqual(events[0]["kind"], "task")
        self.assertTrue(events[-1]["final"])
        self.assertEqual(events[-1]["status"]["state"], "completed")
        self.assertTrue(any(e.get("kind") == "artifact-update" for e in events))

    def test_resubscribe_to_a_running_task(self):
        task_id = rpc("message/send", message("resub"))[1]["result"]["id"]
        _, text = rpc("SubscribeToTask", {"id": task_id})
        self.assertIn('"final": true', text)

    # ── protocol errors ──
    def test_json_rpc_errors(self):
        self.assertEqual(rpc("tasks/frobnicate")[1]["error"]["code"], -32601)
        self.assertEqual(rpc("message/send", {"message": {"no": "parts"}})[1]["error"]["code"], -32602)
        _, _, text = call("POST", "/", raw=b"{nope", token=router_token())
        self.assertEqual(json.loads(text)["error"]["code"], -32700)

    def test_chunked_request_body(self):
        # the router's .NET HttpClient sends JSON with Transfer-Encoding: chunked
        _, j = rpc("message/send", message("chunky"), chunked=True)
        self.assertEqual(j["result"]["status"]["state"], "submitted")

    # ── router token ──
    def test_router_token_is_verified(self):
        cases = {
            "missing": None, "garbage": "xyz",
            "signed by another key": router_token(key=Key("router-kid")),
            "unknown kid": router_token(key=Key("other-kid")),
            "for another node": router_token(aud="someone-else"),
            "heartbeat token": router_token(aud="uniskv2-router", scope="node:heartbeat"),
            "wrong scope": router_token(scope="node:heartbeat"),
            "wrong issuer": router_token(iss="evil"),
            "expired": router_token(exp_in=-10),
            "alg none": router_token(alg="none"),
        }
        for name, tok in cases.items():
            status, j = rpc("tasks/get", {"id": "x"}, token=tok)
            self.assertEqual(status, 401, name)
        self.assertEqual(rpc("tasks/get", {"id": "x"})[0], 200)

    def test_test_hooks_are_off_by_default(self):
        os.environ["MOCK_TEST_HOOKS"] = "0"
        try:
            self.assertEqual(call("GET", "/_mock/calls")[0], 404)
            self.assertEqual(call("POST", "/_mock/reset", {})[0], 404)
        finally:
            os.environ["MOCK_TEST_HOOKS"] = "1"
        self.assertEqual(call("GET", "/_mock/calls")[0], 200)

    def test_a_caller_cannot_choose_a_task_id(self):
        status, j = rpc("message/send", message("hi", taskId="my-own-id"))
        self.assertEqual(j["error"]["code"], -32001)                       # unknown task, not created

    def test_a_running_task_can_be_continued_a_finished_one_not(self):
        tid = rpc("message/send", message("slow job"))[1]["result"]["id"]
        cont = rpc("message/send", message("more input", taskId=tid))[1]["result"]
        self.assertEqual(cont["id"], tid)
        self.assertEqual(len(cont["history"]), 2)
        rpc("tasks/cancel", {"id": tid})
        self.assertEqual(rpc("message/send", message("again", taskId=tid))[1]["error"]["code"], -32002)

    def test_a_token_works_once(self):
        tok = router_token()
        self.assertEqual(rpc("tasks/get", {"id": "x"}, token=tok)[0], 200)
        status, j = rpc("tasks/get", {"id": "x"}, token=tok)
        self.assertEqual(status, 401)
        self.assertIn("replayed", j["error"]["message"])

    def test_tampered_token_is_rejected(self):
        h, p, sig = router_token().split(".")
        claims = json.loads(base64.urlsafe_b64decode(p + "=" * (-len(p) % 4)))
        claims["aud"] = "unit-node"; claims["exp"] += 99999
        forged = f"{h}.{b64u(json.dumps(claims).encode())}.{sig}"
        self.assertEqual(rpc("tasks/get", {"id": "x"}, token=forged)[0], 401)

    def test_es256_matches_a_known_vector(self):
        # RFC 6979 A.2.5, P-256 / SHA-256 / "sample"
        q = (0x60FED4BA255A9D31C961EB74C6356D68C049B8923B61FA6CE669622E60F29FB6,
             0x7903FE1008B8BC99A41AE9E95628BC64F2F1B20C2D7E9F5177A3C294D4462299)
        sig = bytes.fromhex("EFD48B2AACB6A8FD1140DD9CD45E81D69D2C877B56AAF991C34D0EA84EAF3716"
                            "F7CB1C942D657C41D436C7A1B6E29F65F3E900DBB9AFF4064DC4AB2F843ACDA8")
        self.assertTrue(node.es256_verify(q, b"sample", sig))
        self.assertFalse(node.es256_verify(q, b"samplf", sig))

    def test_calls_are_logged_for_tests(self):
        rpc("message/send", message("log me"))
        _, _, text = call("GET", "/_mock/calls")
        calls = json.loads(text)
        self.assertEqual(calls[-1]["method"], "message/send")
        self.assertEqual(calls[-1]["auth"], "verified")


class RegistrationTests(unittest.TestCase):
    def test_registers_then_heartbeats_with_numeric_status(self):
        threading.Thread(target=node.register_loop, daemon=True).start()
        wait_for(lambda: sum(p == "/nodes/heartbeat" for p, _, _ in ROUTER_SEEN) >= 3)

        path, headers, body = ROUTER_SEEN[0]
        self.assertEqual(path, "/nodes/register")
        self.assertEqual(headers["X-Registration-Token"], "reg-secret")
        self.assertEqual(body["nodeId"], "unit-node")
        self.assertNotIn("secret", body)
        self.assertIn("supportedInterfaces", body["agentCard"])

        beats = [(h, b) for p, h, b in ROUTER_SEEN if p == "/nodes/heartbeat"]
        self.assertGreaterEqual(len(beats), 3)
        self.assertEqual(beats[0][0]["Authorization"], "Bearer router-token")
        self.assertEqual(beats[1][0]["Authorization"], "Bearer renewed-1")   # uses the renewed token
        self.assertIn(beats[0][1]["status"], (0, 1))   # router only accepts numbers

        # the secret and the latest token are kept, readable only by the node's user
        saved = json.load(open(STATE_PATH))
        self.assertEqual(saved["secret"], "sk_unit")
        self.assertTrue(saved["token"].startswith("renewed-"))
        self.assertEqual(os.stat(STATE_PATH).st_mode & 0o777, 0o600)

        # the router stops accepting the token (new signing key): the node re-registers with its secret
        ROUTER_MODE["reject_heartbeats"] = 1
        wait_for(lambda: any(p == "/nodes/register" and b.get("secret") for p, _, b in ROUTER_SEEN))
        wait_for(lambda: any(h.get("Authorization") == "Bearer re-token" for p, h, _ in ROUTER_SEEN if p == "/nodes/heartbeat"))
        rereg = [b for p, _, b in ROUTER_SEEN if p == "/nodes/register"][-1]
        self.assertEqual((rereg["nodeId"], rereg["secret"]), ("unit-node", "sk_unit"))


def wait_for(cond, timeout=5):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        if cond():
            return
        time.sleep(0.05)
    raise AssertionError("condition not met in time")


if __name__ == "__main__":
    unittest.main(verbosity=2)
