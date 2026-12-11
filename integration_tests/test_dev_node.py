"""The DevNode (nodes/dev_node), wrapped and registered through the router.

Runs only when DEV_NODE is set (docker-compose.devnode.yml sets it). It never deploys anything: it checks
discovery, the card and that the node refuses work on other repos.
"""
from __future__ import annotations

import os
import time
import uuid

import pytest

from conftest import Stack

DEV_NODE = os.getenv("DEV_NODE", "")
pytestmark = pytest.mark.skipif(not DEV_NODE, reason="DEV_NODE not set (DevNode not in this stack)")


@pytest.fixture(scope="module")
def dev(stack: Stack, admin: str) -> str:
    end = time.monotonic() + 120
    while time.monotonic() < end:
        listed = stack.tool(admin, "admin_list_nodes")
        if listed.ok and DEV_NODE in {n["nodeId"] for n in listed.data}:
            break
        time.sleep(1)
    else:
        pytest.fail(f"{DEV_NODE} never registered")
    stack.grant(admin, "admin", DEV_NODE)
    return DEV_NODE


def test_dev_node_is_found_for_deploy_tasks(stack: Stack, admin: str, dev: str):
    found = stack.tool(admin, "get_nodes", {"query": "change and deploy the live website", "capability_filter": "deploy"})
    assert found.ok and found.data[0]["node"]["nodeId"] == dev, found
    card = stack.tool(admin, "get_node", {"node_id": dev})
    assert card.ok and "github.io" in str(card.data)


def test_dev_node_refuses_other_repos(stack: Stack, admin: str, dev: str):
    msg = {"kind": "message", "role": "user", "messageId": f"itest-{uuid.uuid4().hex[:8]}",
           "parts": [{"kind": "text", "text": "deploy this elsewhere"}],
           "metadata": {"unisk": {"workspace": {"mode": "git", "repo": "https://github.com/someone/else.git"}}}}
    sent = stack.tool(admin, "send_task", {"node_id": dev, "message": msg, "configuration": {"blocking": False}})
    assert sent.ok, sent
    assert sent.data.get("result", sent.data)["status"]["state"] == "rejected"
