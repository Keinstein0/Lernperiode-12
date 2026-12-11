"""The real coder node (nodes/coder_node), wrapped and registered through the router.

Runs only when CODER_NODES is set (docker-compose.coder.yml sets it to coder-1). Start the coders with
CODER_FAKE_WORKER=1 to test the plumbing without a Claude account:

  CODER_FAKE_WORKER=1 docker compose -f docker-compose.v2.yml -f docker-compose.coder.yml up -d
  docker compose -f docker-compose.v2.yml -f docker-compose.coder.yml --profile test run --rm tests \
      pytest -q test_coder_node.py
"""
from __future__ import annotations

import base64
import io
import os
import time
import uuid
import zipfile

import pytest

from conftest import Stack

CODER_NODES = [n for n in os.getenv("CODER_NODES", "").split(",") if n]
pytestmark = pytest.mark.skipif(not CODER_NODES, reason="CODER_NODES not set (coder nodes not in this stack)")


def b64(data: bytes) -> str:
    return base64.b64encode(data).decode()


def zipped(files: dict[str, bytes]) -> bytes:
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as zf:
        for name, data in files.items():
            zf.writestr(name, data)
    return buf.getvalue()


@pytest.fixture(scope="module")
def coder(stack: Stack, admin: str) -> str:
    node = CODER_NODES[0]
    end = time.monotonic() + 120
    while time.monotonic() < end:
        listed = stack.tool(admin, "admin_list_nodes")
        if listed.ok and node in {n["nodeId"] for n in listed.data}:
            break
        time.sleep(1)
    else:
        pytest.fail(f"{node} never registered")
    stack.grant(admin, "admin", *CODER_NODES)
    return node


def test_coder_is_found_by_capability(stack: Stack, admin: str, coder: str):
    for cap in ("code", "web", "dotnet", "node"):
        found = stack.tool(admin, "get_nodes", {"query": "build a web app", "capability_filter": cap})
        assert found.ok and coder in {n["node"]["nodeId"] for n in found.data}, (cap, found)
    card = stack.tool(admin, "get_node", {"node_id": coder})
    assert card.ok and "files" in str(card.data)


def test_task_with_attachments_runs_in_background_and_returns_files(stack: Stack, admin: str, coder: str):
    msg = {
        "kind": "message", "role": "user", "messageId": f"itest-{uuid.uuid4().hex[:8]}",
        "parts": [
            {"kind": "text", "text": "Build the page described in spec.md"},
            {"kind": "file", "file": {"name": "spec.md", "mimeType": "text/markdown", "bytes": b64(b"# Spec\n")}},
            {"kind": "file", "file": {"name": "workspace.zip", "mimeType": "application/zip",
                                      "bytes": b64(zipped({"README.md": b"# Demo\n", "old.txt": b"x"}))}},
        ],
        "metadata": {"unisk": {"project": "itest", "taskKey": "page", "workspace": {"mode": "files"}}},
    }
    t0 = time.monotonic()
    sent = stack.tool(admin, "send_task", {"node_id": coder, "message": msg, "configuration": {"blocking": False}})
    assert sent.ok, sent
    assert time.monotonic() - t0 < 10
    task = sent.data.get("result", sent.data) if isinstance(sent.data, dict) else sent.data
    assert task["status"]["state"] in ("submitted", "working")

    done = stack.wait_task(admin, task["id"], {"completed", "failed", "canceled", "rejected"}, timeout=300)
    assert done["status"]["state"] == "completed", done["status"]
    parts = [p for a in done["artifacts"] for p in a["parts"]]
    data = next(p["data"] for p in parts if p["kind"] == "data")
    assert data["deleted"] == ["old.txt"] and "README.md" in data["changed"]
    archive = next(p["file"] for p in parts if p["kind"] == "file" and p["file"]["name"] == "result.zip")
    names = zipfile.ZipFile(io.BytesIO(base64.b64decode(archive["bytes"]))).namelist()
    assert {"HELLO.md", "README.md", "inputs.txt"} <= set(names)
    assert "spec.md" in zipfile.ZipFile(io.BytesIO(base64.b64decode(archive["bytes"]))).read("inputs.txt").decode()
    history = str(done.get("history", []))
    assert b64(b"# Spec\n") not in history and "[attachment spec.md" in history   # attachments aren't echoed back


def test_git_tasks_are_refused(stack: Stack, admin: str, coder: str):
    msg = {"kind": "message", "role": "user", "messageId": f"itest-{uuid.uuid4().hex[:8]}",
           "parts": [{"kind": "text", "text": "clone and push"}],
           "metadata": {"unisk": {"workspace": {"mode": "git", "repo": "https://example.invalid/x.git"}}}}
    sent = stack.tool(admin, "send_task", {"node_id": coder, "message": msg, "configuration": {"blocking": False}})
    assert sent.ok, sent
    task = sent.data.get("result", sent.data)
    assert task["status"]["state"] == "rejected"
