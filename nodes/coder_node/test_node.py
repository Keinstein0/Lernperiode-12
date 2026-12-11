"""Tests for the coder node's A2A server, with the scripted fake worker instead of Claude.

  pip install -r requirements.txt pytest && pytest -q test_node.py
"""
from __future__ import annotations

import base64
import importlib
import io
import os
import sys
import time
import zipfile
from pathlib import Path

import pytest

SECRET = "sk-ant-oat01-" + "x" * 40
REG = "registration-token-123456"


@pytest.fixture()
def node(tmp_path, monkeypatch):
    monkeypatch.setenv("FAKE_WORKER", "1")
    monkeypatch.setenv("WORK_ROOT", str(tmp_path / "work"))
    monkeypatch.setenv("CLAUDE_CODE_OAUTH_TOKEN", SECRET)
    monkeypatch.setenv("REGISTRATION_TOKEN", REG)
    monkeypatch.setenv("ANTHROPIC_API_KEY", "sk-ant-api03-" + "y" * 40)
    monkeypatch.setenv("AGENT_USER", "")
    monkeypatch.setenv("MAX_CONCURRENT_TASKS", "2")
    sys.path.insert(0, str(Path(__file__).parent))
    sys.modules.pop("node", None)
    mod = importlib.import_module("node")
    yield mod
    sys.modules.pop("node", None)


@pytest.fixture()
def client(node):
    from fastapi.testclient import TestClient
    with TestClient(node.app) as c:
        yield c


def rpc(client, method, params, req_id=1):
    r = client.post("/", json={"jsonrpc": "2.0", "id": req_id, "method": method, "params": params})
    assert r.status_code == 200
    return r.json()


def b64(data: bytes) -> str:
    return base64.b64encode(data).decode()


def make_zip(files: dict[str, bytes]) -> bytes:
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as zf:
        for name, data in files.items():
            zf.writestr(name, data)
    return buf.getvalue()


def message(text="Build the thing", files=(), workspace=None, task_id=None):
    msg = {"kind": "message", "role": "user", "messageId": "m-1",
           "parts": [{"kind": "text", "text": text}] +
                    [{"kind": "file", "file": {"name": n, "mimeType": m, "bytes": b64(d)}} for n, m, d in files],
           "metadata": {"unisk": {"project": "demo", "taskKey": "t", "workspace": workspace or {"mode": "files"},
                                  "owns": ["src/**"]}}}
    if task_id:
        msg["taskId"] = task_id
    return msg


def send(client, msg, blocking=False):
    return rpc(client, "message/send", {"message": msg, "configuration": {"blocking": blocking}})


def wait(client, task_id, states=("completed", "failed", "canceled", "rejected"), timeout=20):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        task = rpc(client, "tasks/get", {"id": task_id})["result"]
        if task["status"]["state"] in states:
            return task
        time.sleep(0.05)
    raise AssertionError(f"task stuck in {task['status']}")


def parts_of(task, kind):
    return [p for a in task["artifacts"] for p in a["parts"] if p["kind"] == kind]


def result_zip(task) -> zipfile.ZipFile:
    files = [p["file"] for p in parts_of(task, "file") if p["file"]["name"] == "result.zip"]
    assert files, "no result.zip"
    return zipfile.ZipFile(io.BytesIO(base64.b64decode(files[0]["bytes"])))


# ── A2A surface ─────────────────────────────────────────────────────────────

def test_agent_card_has_what_router_and_wrapper_need(client):
    card = client.get("/.well-known/agent-card.json").json()
    for key in ("name", "description", "version", "supportedInterfaces", "capabilities", "skills",
                "defaultInputModes", "defaultOutputModes"):
        assert key in card
    assert card["capabilities"]["streaming"] is False
    assert all(s["tags"] for s in card["skills"])


def test_non_blocking_send_answers_at_once_and_finishes_in_background(client):
    t0 = time.monotonic()
    res = send(client, message("Build a page"))["result"]
    assert time.monotonic() - t0 < 1
    assert res["kind"] == "task" and res["status"]["state"] in ("submitted", "working")
    task = wait(client, res["id"])
    assert task["status"]["state"] == "completed"
    text = parts_of(task, "text")[0]["text"]
    assert "HELLO.md" in text and "src/app.js" in text
    data = parts_of(task, "data")[0]["data"]
    assert data["success"] is True and "HELLO.md" in data["changed"]
    names = result_zip(task).namelist()
    assert sorted(names) == ["HELLO.md", "inputs.txt", "src/app.js"]      # node_modules left out


def test_blocking_send_waits_for_the_end(client):
    res = send(client, message("quick"), blocking=True)["result"]
    assert res["status"]["state"] == "completed"


def test_v1_method_names_work_too(client):
    res = rpc(client, "SendMessage", {"message": message(), "configuration": {"blocking": False}})["result"]
    assert rpc(client, "GetTask", {"id": res["id"]})["result"]["id"] == res["id"]


def test_attachments_are_saved_and_history_has_no_bytes(client):
    png = b"\x89PNG\r\n\x1a\n" + b"0" * 100
    res = send(client, message(files=[("spec.md", "text/markdown", b"# Spec"), ("../evil/shot.png", "image/png", png),
                                      ("spec.md", "text/markdown", b"# again")]))["result"]
    task = wait(client, res["id"])
    listed = result_zip(task).read("inputs.txt").decode().split()
    assert listed == ["shot.png", "spec-1.md", "spec.md"]                # path stripped, duplicate renamed
    history = str(task["history"])
    assert b64(png) not in history and "attachment shot.png" not in history  # name as sent is kept
    assert "[attachment ../evil/shot.png" in history


def test_workspace_zip_seeds_the_project_and_only_changes_come_back(client):
    ws = make_zip({"README.md": b"# Project\n", "old.txt": b"bye", "keep/unchanged.txt": b"same"})
    task = wait(client, send(client, message(files=[("workspace.zip", "application/zip", ws)]))["result"]["id"])
    data = parts_of(task, "data")[0]["data"]
    assert "README.md" in data["changed"] and "keep/unchanged.txt" not in data["changed"]
    assert data["deleted"] == ["old.txt"]
    z = result_zip(task)
    assert "keep/unchanged.txt" not in z.namelist()
    assert z.read("README.md").decode().endswith("changed by the fake worker\n")
    assert "workspace.zip" not in z.read("inputs.txt").decode()


def test_archive_name_from_metadata(client):
    ws = make_zip({"README.md": b"x"})
    msg = message(files=[("proj.zip", "application/zip", ws)], workspace={"mode": "files", "archive": "proj.zip"})
    task = wait(client, send(client, msg)["result"]["id"])
    assert "README.md" in parts_of(task, "data")[0]["data"]["changed"]


def test_zip_slip_is_refused(client):
    evil = make_zip({"../../etc/owned": b"x"})
    task = wait(client, send(client, message(files=[("workspace.zip", "application/zip", evil)]))["result"]["id"])
    assert task["status"]["state"] == "failed"
    assert "unsafe path" in task["status"]["message"]["parts"][0]["text"]


def test_git_mode_is_rejected_with_an_explanation(client):
    res = send(client, message(workspace={"mode": "git", "repo": "https://x/y.git"}))["result"]
    assert res["status"]["state"] == "rejected"
    assert "files" in res["status"]["message"]["parts"][0]["text"]


def test_worker_reporting_failure_ends_failed_with_report(client):
    task = wait(client, send(client, message("please fail"))["result"]["id"])
    assert task["status"]["state"] == "failed"
    assert parts_of(task, "data")[0]["data"]["success"] is False
    assert "Not done" in parts_of(task, "text")[0]["text"]


def test_crash_ends_failed_and_node_keeps_working(client):
    task = wait(client, send(client, message("crash now"))["result"]["id"])
    assert task["status"]["state"] == "failed"
    assert wait(client, send(client, message("ok"))["result"]["id"])["status"]["state"] == "completed"


def test_secrets_never_leave_the_node(client):
    task = wait(client, send(client, message("leak it"))["result"]["id"])
    blob = str(task) + "".join(result_zip(task).read(n).decode() for n in result_zip(task).namelist())
    assert SECRET not in blob and "[redacted]" in blob
    assert "contained a secret" in parts_of(task, "text")[0]["text"]


def test_too_big_result_fails_clearly(client, node):
    node.MAX_RESULT_BYTES = 200_000
    task = wait(client, send(client, message("big output"))["result"]["id"])
    assert task["status"]["state"] == "failed"
    assert "MAX_RESULT_BYTES" in parts_of(task, "text")[0]["text"]
    assert not [p for p in parts_of(task, "file") if p["file"]["name"] == "result.zip"]


def test_tasks_queue_beyond_max_concurrent(client, node):
    node.NODE = node.Node()
    node.NODE.slots = __import__("asyncio").Semaphore(1)
    node.MAX_CONCURRENT = 1
    first = send(client, message("slow one"))["result"]
    wait(client, first["id"], ("working",))
    second = send(client, message("slow two"))["result"]
    assert "Queued" in second["status"]["message"]["parts"][0]["text"]
    time.sleep(1)
    assert rpc(client, "tasks/get", {"id": second["id"]})["result"]["status"]["state"] == "submitted"
    assert client.get("/stats").json()["queued"] == 1
    assert wait(client, second["id"])["status"]["state"] == "completed"


def test_cancel_running_and_unknown(client):
    res = send(client, message("slow work"))["result"]
    wait(client, res["id"], ("working",))
    out = rpc(client, "tasks/cancel", {"id": res["id"]})["result"]
    assert out["status"]["state"] == "canceled"
    time.sleep(0.3)
    assert rpc(client, "tasks/get", {"id": res["id"]})["result"]["status"]["state"] == "canceled"
    assert rpc(client, "tasks/cancel", {"id": res["id"]})["error"]["code"] == -32002
    assert rpc(client, "tasks/get", {"id": "nope"})["error"]["code"] == -32001


def test_bad_requests(client):
    assert client.post("/", content=b"{nope").json()["error"]["code"] == -32700
    assert rpc(client, "nothing/here", {})["error"]["code"] == -32601
    assert rpc(client, "message/stream", {"message": message()})["error"]["code"] == -32004
    assert rpc(client, "message/send", {"message": {"parts": []}})["error"]["code"] == -32602
    assert send(client, message(task_id="abc"))["error"]["code"] == -32004


def test_ephemeral_instance_drains_and_asks_to_exit(client, node):
    node.MAX_TASKS = 1
    node.NODE = node.Node()
    res = send(client, message("one"))["result"]
    other = send(client, message("two"))["result"]
    assert other["status"]["state"] == "rejected" and "draining" in other["status"]["message"]["parts"][0]["text"]
    end = time.monotonic() + 10
    while node.NODE.jobs[res["id"]].task["status"]["state"] != "completed" and time.monotonic() < end:
        time.sleep(0.05)
    assert not node.NODE.exit_requested.is_set()            # result not fetched yet
    rpc(client, "tasks/get", {"id": res["id"]})
    assert node.NODE.exit_requested.is_set()


# ── settings ────────────────────────────────────────────────────────────────

def test_only_the_claude_account_is_used_and_agent_env_is_clean(node):
    s = node.load_settings({"CLAUDE_CODE_OAUTH_TOKEN": SECRET, "ANTHROPIC_API_KEY": "sk-ant-api03-zzzzzzzzzzzz",
                            "REGISTRATION_TOKEN": REG, "PATH": "/bin", "ROUTER_URL": "http://r", "HOME": "/root"})
    assert s.oauth_token == SECRET
    assert any("ANTHROPIC_API_KEY" in w for w in s.warnings)
    assert s.agent_env == {"PATH": "/bin"}
    assert REG in s.secrets and SECRET in s.secrets


def test_passthrough_vars_reach_the_agent_and_are_redacted(node, monkeypatch):
    monkeypatch.setattr(node, "PASSTHROUGH", ["MSSQL_SA_PASSWORD"])
    s = node.load_settings({"MSSQL_SA_PASSWORD": "Sup3r-Secret!", "PATH": "/bin"})
    assert s.agent_env["MSSQL_SA_PASSWORD"] == "Sup3r-Secret!"
    assert "Sup3r-Secret!" in s.secrets


def test_missing_login_fails_task_with_setup_hint(node, client, monkeypatch):
    monkeypatch.setattr(node, "FAKE_WORKER", False)
    monkeypatch.setattr(node, "SETTINGS", node.load_settings({"PATH": "/bin"}))
    task = wait(client, send(client, message("x"))["result"]["id"])
    assert task["status"]["state"] == "failed"
    assert "claude setup-token" in task["status"]["message"]["parts"][0]["text"]


def test_auth_hint(node):
    assert "setup-token" in node.auth_hint(401, "")
    assert "usage limit" in node.auth_hint(429, "")
    assert node.auth_hint(500, "boom") == ""


@pytest.mark.skipif(os.name != "posix", reason="posix only")
def test_env_is_restricted_after_startup(node, monkeypatch):
    monkeypatch.setattr(node, "SETTINGS", node.load_settings({"PATH": "/usr/bin", "REGISTRATION_TOKEN": REG}))
    saved = dict(os.environ)
    try:
        node.restrict_process_env()
        assert dict(os.environ) == {"PATH": "/usr/bin"}
    finally:
        os.environ.clear()
        os.environ.update(saved)
