"""Router <-> auth node: identities, permissions and the admin tools, driven through the router's MCP tools."""

import uuid

from conftest import Stack, http, ROUTER


# ── registration ────────────────────────────────────────────────────────────

def test_mock_nodes_registered_through_the_router_have_auth_identities(stack: Stack, admin: str):
    listed = stack.tool(admin, "admin_list_nodes")
    assert listed.ok, listed
    nodes = {n["nodeId"]: n for n in listed.data}
    for name in ("mock-coder", "mock-writer"):
        assert name in nodes, f"{name} registered with the router but has no auth identity"
        assert nodes[name]["isAdmin"] is False
        assert nodes[name]["allowedTargetNodes"] == []        # created with 0 permissions


def test_registration_needs_the_registration_token(stack: Stack):
    assert stack.register_node(f"t-{uuid.uuid4().hex[:6]}", token=None)[0] == 401
    assert stack.register_node(f"t-{uuid.uuid4().hex[:6]}", token="wrong")[0] == 401


def test_registering_through_the_router_creates_and_deleting_removes_the_identity(stack: Stack, admin: str):
    node_id = f"temp-{uuid.uuid4().hex[:8]}"
    status, body = stack.register_node(node_id)
    assert status == 200, body
    assert body["nodeId"] == node_id and body["token"]

    got = stack.tool(admin, "admin_get_node", {"target_node_id": node_id})
    assert got.ok and got.data["nodeId"] == node_id, got

    assert stack.register_node(node_id)[0] == 409             # id taken

    deleted = stack.tool(admin, "admin_delete_node", {"target_node_id": node_id, "confirm": True})
    assert deleted.ok and deleted.data is True, deleted
    gone = stack.tool(admin, "admin_get_node", {"target_node_id": node_id})
    assert gone.ok and gone.data is None, gone                  # auth node: 404 -> null
    assert node_id not in {r["node"]["nodeId"] for r in stack.tool(admin, "get_nodes", {"query": "x"}).data}


def test_registration_without_node_id_gets_a_generated_one(stack: Stack, admin: str):
    status, body = stack.register_node(None)
    assert status == 200, body
    assert body["nodeId"].startswith("node-")
    stack.tool(admin, "admin_delete_node", {"target_node_id": body["nodeId"], "confirm": True})


# ── permissions through the router ──────────────────────────────────────────

def test_a_new_caller_sees_nothing_until_granted(stack: Stack, admin: str, caller):
    node_id, token = caller
    assert stack.tool(token, "get_nodes", {"query": "anything"}).data == []

    stack.grant(admin, node_id, "mock-coder")
    visible = stack.tool(token, "get_nodes", {"query": "anything"})
    assert visible.ok, visible
    assert [r["node"]["nodeId"] for r in visible.data] == ["mock-coder"]


def test_get_node_needs_read_permission(stack: Stack, admin: str, caller):
    node_id, token = caller
    assert not stack.tool(token, "get_node", {"node_id": "mock-coder"}).ok
    stack.grant(admin, node_id, "mock-coder")
    got = stack.tool(token, "get_node", {"node_id": "mock-coder"})
    assert got.ok, got
    assert got.data["agentCard"]["name"] == "Mock coder"
    assert not stack.tool(token, "get_node", {"node_id": "mock-writer"}).ok     # still not granted


def test_permission_changes_apply_to_existing_tokens(stack: Stack, admin: str, caller):
    node_id, token = caller
    stack.grant(admin, node_id, "mock-coder")
    assert stack.tool(token, "get_node", {"node_id": "mock-coder"}).ok
    revoked = stack.tool(admin, "admin_update_node_permissions",
                         {"target_node_id": node_id, "remove_allowed_nodes": ["mock-coder"]})
    assert revoked.ok and revoked.data["allowedTargetNodes"] == []
    assert not stack.tool(token, "get_node", {"node_id": "mock-coder"}).ok


def test_calls_without_or_with_a_bad_token_are_refused(stack: Stack):
    assert not stack.tool(None, "get_node", {"node_id": "mock-coder"}).ok
    assert not stack.tool("at_not-a-real-token", "get_node", {"node_id": "mock-coder"}).ok
    assert stack.tool("at_not-a-real-token", "get_nodes", {"query": "x"}).data == []


def test_deleting_an_identity_kills_its_token_immediately(stack: Stack, admin: str):
    node_id, token = stack.new_identity("doomed")
    stack.grant(admin, node_id, "mock-coder")
    assert stack.tool(token, "get_node", {"node_id": "mock-coder"}).ok
    assert stack.tool(admin, "admin_delete_node", {"target_node_id": node_id, "confirm": True}).ok
    assert not stack.tool(token, "get_node", {"node_id": "mock-coder"}).ok


# ── admin tools ─────────────────────────────────────────────────────────────

def test_admin_tools_refuse_non_admins(stack: Stack, caller):
    _, token = caller
    for tool, args in [("admin_list_nodes", {}), ("admin_get_node", {"target_node_id": "mock-coder"}),
                       ("admin_update_node_permissions", {"target_node_id": "mock-coder", "add_allowed_nodes": ["mock-writer"]}),
                       ("admin_promote_node", {"target_node_id": "mock-coder", "confirm": True}),
                       ("admin_delete_node", {"target_node_id": "mock-coder", "confirm": True})]:
        assert not stack.tool(token, tool, args).ok, tool


def test_promote_and_delete_need_confirm(stack: Stack, admin: str, caller):
    node_id, _ = caller
    assert not stack.tool(admin, "admin_promote_node", {"target_node_id": node_id}).ok
    assert not stack.tool(admin, "admin_delete_node", {"target_node_id": node_id}).ok
    assert stack.tool(admin, "admin_get_node", {"target_node_id": node_id}).data["nodeId"] == node_id


def test_promoted_node_can_use_admin_tools(stack: Stack, admin: str, caller):
    node_id, token = caller
    assert not stack.tool(token, "admin_list_nodes").ok
    promoted = stack.tool(admin, "admin_promote_node", {"target_node_id": node_id, "confirm": True})
    assert promoted.ok and promoted.data["isAdmin"] is True, promoted
    assert stack.tool(token, "admin_list_nodes").ok
    assert stack.tool(token, "get_node", {"node_id": "mock-writer"}).ok     # admins can read every node


def test_granting_an_unknown_node_fails(stack: Stack, admin: str, caller):
    node_id, _ = caller
    r = stack.tool(admin, "admin_update_node_permissions",
                   {"target_node_id": node_id, "add_allowed_nodes": ["no-such-node"]})
    assert not r.ok


def test_router_publishes_every_tool_from_the_spec(stack: Stack, admin: str):
    from mcp_client import McpClient
    tools = set(McpClient(ROUTER + "/mcp", admin).list_tools())
    assert {"get_nodes", "get_node", "get_extended_agent_card", "send_task", "send_task_stream", "get_task",
            "subscribe_task", "cancel_task", "admin_list_nodes", "admin_get_node", "admin_update_node_permissions",
            "admin_promote_node", "admin_delete_node"} <= tools


def test_mcp_refuses_browser_requests_from_unlisted_origins(stack: Stack):
    """DNS-rebinding protection (MCP Streamable HTTP): an Origin header must be in Mcp:AllowedOrigins."""
    from conftest import MCP_URL, http
    init = {"jsonrpc": "2.0", "id": 1, "method": "initialize",
            "params": {"protocolVersion": "2025-03-26", "capabilities": {}, "clientInfo": {"name": "t", "version": "1"}}}
    accept = {"Accept": "application/json, text/event-stream"}
    assert http("POST", MCP_URL, init, {**accept, "Origin": "https://evil.example", "Host": "evil.example"})[0] == 403
    assert http("POST", MCP_URL, init, accept)[0] == 200          # no Origin: not a browser
