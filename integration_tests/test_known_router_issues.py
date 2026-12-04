"""
Known router issues, written as the behaviour the spec (uniskv2-interactions.md /
A2A v1.0) asks for. They're marked xfail(strict=True): today they show up as
"xfailed". When the router gets fixed they XPASS, which pytest reports as a
failure, as a reminder to delete the marker here.
"""

import uuid

import pytest

from conftest import Stack, message


def issue(reason: str):
    return pytest.mark.xfail(strict=True, reason=reason)


@issue("send_task_stream throws NotSupportedException: the MCP SDK can't serialize an "
       "IAsyncEnumerable<string> tool result (TaskMcpServer.SendTaskStreamAsync)")
def test_send_task_stream_streams_events(stack: Stack, admin: str):
    r = stack.tool(admin, "send_task_stream", {"node_id": "mock-coder", "message": message("stream")})
    assert r.ok, r


@issue("subscribe_task has the same IAsyncEnumerable<string> problem as send_task_stream")
def test_subscribe_task_streams_events(stack: Stack, admin: str):
    task_id = stack.tool(admin, "send_task", {"node_id": "mock-coder", "message": message("slow sub")}).data["id"]
    r = stack.tool(admin, "subscribe_task", {"task_id": task_id})
    assert r.ok, r


@issue("A2AProxyService sends A2A v0.3 JSON-RPC names (message/send, tasks/get, ...); "
       "A2A v1.0 renamed them (SendMessage, GetTask, ...), so a v1.0-only node answers 'method not found'")
def test_router_speaks_a2a_v1_method_names(stack: Stack, admin: str):
    stack.mock_reset("mock-coder")
    stack.tool(admin, "send_task", {"node_id": "mock-coder", "message": message("which method?")})
    assert stack.mock_calls("mock-coder")[-1]["method"] == "SendMessage"


@issue("NodeLifecycleRoutes.RegisterAsync drops the auth node's one-time secret, so a node "
       "registered through the router can never log in (POST /auth/node/login)")
def test_registration_hands_the_node_its_secret(stack: Stack, admin: str):
    node_id = f"sec-{uuid.uuid4().hex[:8]}"
    status, body = stack.register_node(node_id)
    try:
        assert status == 200
        assert any("secret" in k.lower() for k in body), body
    finally:
        stack.tool(admin, "admin_delete_node", {"target_node_id": node_id, "confirm": True})


@issue("HeartbeatRequest.Status is an enum without JsonStringEnumConverter: the spec's "
       "'free'/'busy' strings get 400, only 0/1 work")
def test_heartbeat_accepts_status_strings(stack: Stack, admin: str):
    node_id = f"hbs-{uuid.uuid4().hex[:8]}"
    status, body = stack.register_node(node_id)
    try:
        assert status == 200, body
        assert stack.heartbeat(node_id, body["token"], "busy")[0] == 200
    finally:
        stack.tool(admin, "admin_delete_node", {"target_node_id": node_id, "confirm": True})


@issue("every tool error reaches the client as \"An error occurred invoking '<tool>'\": the "
       "router throws plain exceptions, which the MCP SDK hides; permission denied, unknown node "
       "and node down look the same")
def test_permission_denied_is_recognisable(stack: Stack, caller):
    _, token = caller
    r = stack.tool(token, "get_node", {"node_id": "mock-coder"})
    assert not r.ok
    assert "permit" in r.data.lower() or "denied" in r.data.lower(), r.data


@issue("get_task/cancel_task only check read/invoke on the task's node, not who created the task "
       "(task_routes.caller_node_id is never written), so anyone allowed on a node sees every task on it")
def test_tasks_are_private_to_their_caller(stack: Stack, admin: str):
    a_id, a = stack.new_identity("alice")
    b_id, b = stack.new_identity("bob")
    try:
        stack.grant(admin, a_id, "mock-coder")
        stack.grant(admin, b_id, "mock-coder")
        task_id = stack.tool(a, "send_task", {"node_id": "mock-coder", "message": message("alice's secret task")}).data["id"]
        assert not stack.tool(b, "get_task", {"task_id": task_id}).ok
    finally:
        for n in (a_id, b_id):
            stack.tool(admin, "admin_delete_node", {"target_node_id": n, "confirm": True})


@issue("A2AProxyService.GetExtendedAgentCardAsync uses result.Deserialize<AgentCard>() with default "
       "(case-sensitive, PascalCase) JSON options, so a normal camelCase agent card fails with "
       "'missing required properties Name, Description, ...'")
def test_extended_agent_card_is_fetched_from_the_node(stack: Stack, admin: str):
    stack.mock_reset("mock-coder")
    card = stack.tool(admin, "get_extended_agent_card", {"node_id": "mock-coder"})
    assert stack.mock_calls("mock-coder")[-1]["auth"] == "verified"   # the node did answer
    assert card.ok, card
    assert card.data["name"] == "Mock coder"
