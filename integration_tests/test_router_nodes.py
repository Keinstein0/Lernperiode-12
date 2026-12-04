"""Router <-> A2A nodes: discovery, heartbeats and tasks, end to end through the router's MCP tools."""

import base64
import json
import uuid

from conftest import ROUTER, Stack, http, message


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
