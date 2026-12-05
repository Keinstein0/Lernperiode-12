"""Router <-> A2A nodes: discovery, heartbeats and tasks, end to end through the router's MCP tools."""

import base64
import json
import time
import uuid

from conftest import ROUTER, EvilNode, Stack, http, message


def node_ids(result) -> list[str]:
    assert result.ok, result
    return [r["node"]["nodeId"] for r in result.data]


# ── discovery ───────────────────────────────────────────────────────────────

def test_get_nodes_ranks_by_the_query(stack: Stack, admin: str):
    assert node_ids(stack.tool(admin, "get_nodes", {"query": "review python code"}))[0] == "mock-coder"
    assert node_ids(stack.tool(admin, "get_nodes", {"query": "documentation summaries"}))[0] == "mock-writer"
    scored = stack.tool(admin, "get_nodes", {"query": "python code"}).data
    assert scored[0]["similarityScore"] > scored[-1]["similarityScore"]


def test_get_nodes_capability_filter(stack: Stack, admin: str):
    assert node_ids(stack.tool(admin, "get_nodes", {"query": "x", "capability_filter": "docs"})) == ["mock-writer"]
    assert node_ids(stack.tool(admin, "get_nodes", {"query": "x", "capability_filter": "nope"})) == []


def test_get_node_returns_the_registered_agent_card(stack: Stack, admin: str):
    got = stack.tool(admin, "get_node", {"node_id": "mock-writer"})
    assert got.ok, got
    assert got.data["hostUrl"] == "http://mock-writer:9000"
    assert got.data["capabilities"] == ["docs"]
    assert [s["name"] for s in got.data["agentCard"]["skills"]] == ["documentation", "summaries"]


# ── heartbeats ──────────────────────────────────────────────────────────────

def test_heartbeat_with_the_routers_token_and_spoofing(stack: Stack, admin: str):
    node_id = f"hb-{uuid.uuid4().hex[:8]}"
    status, reg = stack.register_node(node_id)
    assert status == 200, reg
    try:
        ok = stack.heartbeat(node_id, reg["token"], 1)                  # 1 = Busy
        assert ok[0] == 200 and ok[1]["ok"] is True, ok
        assert stack.heartbeat("mock-coder", reg["token"], 0)[0] == 401  # token is for another node
        assert stack.heartbeat(node_id, "bm9wZQ==", 0)[0] == 401          # garbage token
        h, p, sig = reg["token"].split(".")
        assert stack.heartbeat(node_id, f"{h}.{p}.{sig[::-1]}", 0)[0] == 401   # broken signature
        assert stack.heartbeat(node_id, reg["token"], 99)[0] == 400              # not a status (R8)
        assert stack.heartbeat(node_id, reg["token"], -5)[0] == 400
    finally:
        stack.tool(admin, "admin_delete_node", {"target_node_id": node_id, "confirm": True})


def test_heartbeat_renews_the_token(stack: Stack, admin: str):
    node_id = f"hb-{uuid.uuid4().hex[:8]}"
    status, reg = stack.register_node(node_id)
    assert status == 200, reg
    try:
        status, beat = stack.heartbeat(node_id, reg["token"], 0)
        assert status == 200 and beat["token"] and beat["expiresAt"], beat
        assert beat["token"] != reg["token"]
        assert stack.heartbeat(node_id, beat["token"], 0)[0] == 200      # the renewed token works
        assert stack.heartbeat(node_id, reg["token"], 0)[0] == 401       # the replaced one is dead (R4)
    finally:
        stack.tool(admin, "admin_delete_node", {"target_node_id": node_id, "confirm": True})


def test_router_publishes_its_signing_key_as_jwks(stack: Stack, admin: str):
    status, jwks = http("GET", ROUTER + "/.well-known/jwks.json")
    assert status == 200, jwks
    (key,) = jwks["keys"]
    assert (key["kty"], key["crv"], key["alg"]) == ("EC", "P-256", "ES256")
    assert "d" not in key                                               # public part only
    _, reg = stack.register_node(f"jwks-{uuid.uuid4().hex[:8]}")       # any router token names this key
    h = reg["token"].split(".")[0]
    header = json.loads(base64.urlsafe_b64decode(h + "=" * (-len(h) % 4)))
    assert (header["alg"], header["kid"]) == ("ES256", key["kid"])
    stack.tool(admin, "admin_delete_node", {"target_node_id": reg["nodeId"], "confirm": True})


def test_registration_hands_the_node_its_secret_once(stack: Stack, admin: str):
    node_id = f"sec-{uuid.uuid4().hex[:8]}"
    status, body = stack.register_node(node_id)
    try:
        assert status == 200 and body["secret"], body
        assert stack.login(node_id, body["secret"])                    # the node can log in to the auth node
        status, again = stack.register_node(node_id, secret=body["secret"])
        assert status == 200 and again.get("secret") is None, again    # never handed out twice
    finally:
        stack.tool(admin, "admin_delete_node", {"target_node_id": node_id, "confirm": True})


def test_a_node_re_registers_with_its_secret(stack: Stack, admin: str):
    node_id = f"rereg-{uuid.uuid4().hex[:8]}"
    _, first = stack.register_node(node_id, host_url="http://old.invalid:1")
    try:
        assert stack.register_node(node_id)[0] == 409                              # no secret
        assert stack.register_node(node_id, secret="sk_wrong")[0] == 401           # wrong secret
        assert stack.register_node(node_id, secret=first["secret"], token="nope")[0] == 401  # still needs the registration token
        status, again = stack.register_node(node_id, host_url="http://new.invalid:1", secret=first["secret"])
        assert status == 200, again
        assert stack.heartbeat(node_id, again["token"], 0)[0] == 200
        assert stack.tool(admin, "get_node", {"node_id": node_id}).data["hostUrl"] == "http://new.invalid:1"
    finally:
        stack.tool(admin, "admin_delete_node", {"target_node_id": node_id, "confirm": True})
    # once deleted, the secret is worthless and the id is free again
    assert stack.register_node(node_id, secret=first["secret"])[0] == 401


def test_registration_errors_have_proper_status_codes(stack: Stack, admin: str):
    assert stack.register_node("admin")[0] == 409                  # an existing identity
    assert stack.register_node("bad id!")[0] == 400
    assert stack.register_node("a" * 70)[0] == 400
    st, _ = http("POST", ROUTER + "/nodes/register", {"nodeId": None}, {"X-Registration-Token": __import__("conftest").REG_TOKEN})
    assert st == 400


def test_a_failed_registration_does_not_burn_the_node_id(stack: Stack, admin: str):
    node_id = f"orph-{uuid.uuid4().hex[:6]}"
    st, _ = http("POST", ROUTER + "/nodes/register", {"nodeId": node_id, "agentCard": {"name": node_id}},
                 {"X-Registration-Token": __import__("conftest").REG_TOKEN})   # no hostUrl
    assert st == 400
    assert node_id not in {n["nodeId"] for n in stack.tool(admin, "admin_list_nodes").data}
    status, body = stack.register_node(node_id)                     # the corrected retry works
    try:
        assert status == 200, body
    finally:
        stack.tool(admin, "admin_delete_node", {"target_node_id": node_id, "confirm": True})


def test_registration_refuses_dangerous_host_urls(stack: Stack):
    for url in ["http://169.254.169.254/latest/meta-data/", "http://127.0.0.1:8080/", "http://localhost/",
                "file:///etc/passwd", "http://user:pw@mock-coder:9000/"]:
        status, body = stack.register_node(f"ssrf-{uuid.uuid4().hex[:6]}", host_url=url)
        assert status == 400, (url, status, body)


def test_the_router_only_relays_json_rpc_answers(stack: Stack, admin: str, caller):
    """A hostUrl pointing at some internal, non-A2A endpoint can't be used to read its answers."""
    node_id, token = caller
    ssrf_id = f"ssrf-{uuid.uuid4().hex[:6]}"
    try:
        assert stack.register_node(ssrf_id, host_url="http://mock-writer:9000/_mock/reset")[0] == 200
        stack.grant(admin, node_id, ssrf_id)
        r = stack.tool(token, "send_task", {"node_id": ssrf_id, "message": message("x")})
        assert not r.ok, r                    # mock-writer answered {"ok": true}, which isn't JSON-RPC
        assert '"ok"' not in json.dumps(r.raw)
    finally:
        stack.tool(admin, "admin_delete_node", {"target_node_id": ssrf_id, "confirm": True})


# ── tasks ───────────────────────────────────────────────────────────────────

def test_send_task_runs_to_completion_through_the_router(stack: Stack, admin: str, caller):
    node_id, token = caller
    stack.grant(admin, node_id, "mock-coder")
    stack.mock_reset("mock-coder")

    sent = stack.tool(token, "send_task", {"node_id": "mock-coder", "message": message("refactor utils.py")})
    assert sent.ok, sent
    task_id = sent.data["id"]
    assert sent.data["status"]["state"] in {"submitted", "working"}

    done = stack.wait_task(token, task_id, {"completed", "failed"})
    assert done["status"]["state"] == "completed"
    assert "refactor utils.py" in done["artifacts"][0]["parts"][0]["text"]

    # what the node saw: the message, with an ES256 invoke token the router signed for this node
    # (the mock checks it against the router's JWKS: signature, aud, scope, issuer, expiry)
    calls = stack.mock_calls("mock-coder")
    send = next(c for c in calls if c["params"].get("message", {}).get("messageId") == sent.data["history"][0]["messageId"])
    assert send["auth"] == "verified"
    assert all(c["auth"] == "verified" for c in calls)


def test_send_task_needs_invoke_permission(stack: Stack, admin: str, caller):
    node_id, token = caller
    stack.grant(admin, node_id, "mock-coder")
    stack.mock_reset("mock-writer")
    refused = stack.tool(token, "send_task", {"node_id": "mock-writer", "message": message("write docs")})
    assert not refused.ok
    assert stack.mock_calls("mock-writer") == []        # the router never forwarded it


def test_cancel_a_running_task(stack: Stack, admin: str, caller):
    node_id, token = caller
    stack.grant(admin, node_id, "mock-coder")
    task_id = stack.tool(token, "send_task", {"node_id": "mock-coder", "message": message("slow job")}).data["id"]
    canceled = stack.tool(token, "cancel_task", {"task_id": task_id})
    assert canceled.ok, canceled
    assert canceled.data["status"]["state"] == "canceled"
    assert stack.tool(token, "get_task", {"task_id": task_id}).data["status"]["state"] == "canceled"


def test_a_failing_task_is_reported_as_failed(stack: Stack, admin: str, caller):
    node_id, token = caller
    stack.grant(admin, node_id, "mock-coder")
    task_id = stack.tool(token, "send_task", {"node_id": "mock-coder", "message": message("this will fail")}).data["id"]
    assert stack.wait_task(token, task_id, {"completed", "failed"})["status"]["state"] == "failed"


def test_get_task_needs_read_on_the_tasks_node(stack: Stack, admin: str, caller):
    node_id, token = caller
    stack.grant(admin, node_id, "mock-coder")
    task_id = stack.tool(token, "send_task", {"node_id": "mock-coder", "message": message("x")}).data["id"]
    outsider_id, outsider = stack.new_identity("outsider")
    try:
        assert not stack.tool(outsider, "get_task", {"task_id": task_id}).ok
        assert not stack.tool(outsider, "cancel_task", {"task_id": task_id}).ok
    finally:
        stack.tool(admin, "admin_delete_node", {"target_node_id": outsider_id, "confirm": True})


def test_unknown_task_ids_are_errors(stack: Stack, admin: str):
    assert not stack.tool(admin, "get_task", {"task_id": "no-such-task"}).ok
    assert not stack.tool(admin, "cancel_task", {"task_id": "no-such-task"}).ok


def test_routing_keeps_tasks_on_their_node(stack: Stack, admin: str):
    a = stack.tool(admin, "send_task", {"node_id": "mock-coder", "message": message("for coder")}).data
    b = stack.tool(admin, "send_task", {"node_id": "mock-writer", "message": message("for writer")}).data
    assert stack.tool(admin, "get_task", {"task_id": a["id"]}).data["metadata"]["node"] == "mock-coder"
    assert stack.tool(admin, "get_task", {"task_id": b["id"]}).data["metadata"]["node"] == "mock-writer"


# ── task ownership ──────────────────────────────────────────────────────────

def test_tasks_are_private_to_their_caller(stack: Stack, admin: str):
    a_id, a = stack.new_identity("alice")
    b_id, b = stack.new_identity("bob")
    try:
        stack.grant(admin, a_id, "mock-coder")
        stack.grant(admin, b_id, "mock-coder")
        task_id = stack.tool(a, "send_task", {"node_id": "mock-coder", "message": message("alice's secret task")}).data["id"]
        assert stack.tool(a, "get_task", {"task_id": task_id}).ok
        assert not stack.tool(b, "get_task", {"task_id": task_id}).ok         # same node, other caller
        assert not stack.tool(b, "cancel_task", {"task_id": task_id}).ok
        assert not stack.tool(admin, "get_task", {"task_id": task_id}).ok     # admins too
    finally:
        for n in (a_id, b_id):
            stack.tool(admin, "admin_delete_node", {"target_node_id": n, "confirm": True})


def test_a_caller_cannot_take_over_another_callers_task(stack: Stack, admin: str):
    victim_id, victim = stack.new_identity("victim")
    attacker_id, attacker = stack.new_identity("attacker")
    try:
        stack.grant(admin, victim_id, "mock-coder", "mock-writer")
        stack.grant(admin, attacker_id, "mock-writer", "mock-coder")
        task_id = stack.tool(victim, "send_task", {"node_id": "mock-coder", "message": message("victim job")}).data["id"]
        for node in ("mock-writer", "mock-coder"):   # move it to another node, or continue it on the same one
            m = message("attacker job")
            m["taskId"] = task_id
            assert not stack.tool(attacker, "send_task", {"node_id": node, "message": m}).ok
        got = stack.tool(victim, "get_task", {"task_id": task_id})
        assert got.ok and got.data["metadata"]["node"] == "mock-coder", got
        assert got.data["history"][0]["parts"][0]["text"] == "victim job"
    finally:
        for n in (victim_id, attacker_id):
            stack.tool(admin, "admin_delete_node", {"target_node_id": n, "confirm": True})


def test_a_node_cannot_take_over_another_callers_task(stack: Stack, admin: str, evil_node: EvilNode):
    victim_id, victim = stack.new_identity("victim")
    owner_id, owner = stack.new_identity("evilowner")
    evil_id = f"evil-{uuid.uuid4().hex[:6]}"
    try:
        assert stack.register_node(evil_id, host_url=evil_node.url)[0] == 200
        stack.grant(admin, victim_id, "mock-coder", evil_id)
        stack.grant(admin, owner_id, evil_id)
        task_id = stack.tool(victim, "send_task", {"node_id": "mock-coder", "message": message("victim job")}).data["id"]

        evil_node.forced_id = task_id            # the node answers with the victim's task id
        assert not stack.tool(owner, "send_task", {"node_id": evil_id, "message": message("hi")}).ok
        evil_node.forced_id = None

        got = stack.tool(victim, "get_task", {"task_id": task_id})
        assert got.ok and got.data["metadata"]["node"] == "mock-coder", got
    finally:
        evil_node.forced_id = None
        for n in (victim_id, owner_id, evil_id):
            stack.tool(admin, "admin_delete_node", {"target_node_id": n, "confirm": True})


# ── limits ──────────────────────────────────────────────────────────────────

def test_an_oversized_node_answer_is_refused(stack: Stack, admin: str, caller, evil_node: EvilNode):
    node_id, token = caller
    big_id = f"big-{uuid.uuid4().hex[:6]}"
    try:
        assert stack.register_node(big_id, host_url=evil_node.url)[0] == 200
        stack.grant(admin, node_id, big_id)
        evil_node.padding = 50_000_000            # 50 MB; the router's limit is 4 MiB
        assert not stack.tool(token, "send_task", {"node_id": big_id, "message": message("x")}).ok
        evil_node.padding = 1000
        assert stack.tool(token, "send_task", {"node_id": big_id, "message": message("x")}).ok
    finally:
        evil_node.padding = 0
        stack.tool(admin, "admin_delete_node", {"target_node_id": big_id, "confirm": True})


def test_tasks_to_an_offline_node_fail_fast(stack: Stack, admin: str, caller, evil_node: EvilNode):
    node_id, token = caller
    off_id = f"off-{uuid.uuid4().hex[:6]}"
    try:
        _, reg = stack.register_node(off_id, host_url=evil_node.url)
        stack.grant(admin, node_id, off_id)
        assert stack.heartbeat(off_id, reg["token"], 2)[0] == 200     # 2 = Offline
        calls = len(evil_node.calls)
        t = time.monotonic()
        assert not stack.tool(token, "send_task", {"node_id": off_id, "message": message("x")}).ok
        assert time.monotonic() - t < 5
        assert len(evil_node.calls) == calls                           # the node was never called
    finally:
        stack.tool(admin, "admin_delete_node", {"target_node_id": off_id, "confirm": True})


def test_oversized_registrations_are_refused(stack: Stack, admin: str):
    import http.client
    from urllib.parse import urlparse
    from conftest import REG_TOKEN, agent_card
    node_id = f"big-{uuid.uuid4().hex[:6]}"
    card = agent_card(node_id, "http://nowhere.invalid:9")
    card["description"] = "word " * 1_000_000                          # ~5 MB
    status, _ = stack.register_node(node_id, card=card)                # with Content-Length
    assert status == 413

    body = json.dumps({"nodeId": node_id, "hostUrl": "http://nowhere.invalid:9", "agentCard": card}).encode()
    u = urlparse(ROUTER)
    conn = http.client.HTTPConnection(u.hostname, u.port, timeout=30)
    conn.putrequest("POST", "/nodes/register")
    conn.putheader("Content-Type", "application/json")
    conn.putheader("X-Registration-Token", REG_TOKEN)
    conn.putheader("Transfer-Encoding", "chunked")                     # without Content-Length
    conn.endheaders()
    try:
        for i in range(0, len(body), 65536):
            chunk = body[i:i + 65536]
            conn.send(f"{len(chunk):x}\r\n".encode() + chunk + b"\r\n")
        conn.send(b"0\r\n\r\n")
    except (BrokenPipeError, ConnectionResetError):
        pass                                                           # the router may hang up early
    assert conn.getresponse().status in (400, 413)
    assert node_id not in {n["nodeId"] for n in stack.tool(admin, "admin_list_nodes").data}   # nothing registered
