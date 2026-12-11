"""DevNode tests: a local bare repo plays GitHub, a small HTTP server plays GitHub Pages (it serves the
branch's current files), and the scripted worker plays Claude.

  pip install -r ../coder_node/requirements-dev.txt && pytest -q test_dev_node.py
"""
from __future__ import annotations

import importlib
import subprocess
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import pytest

HERE = Path(__file__).resolve().parent
TOKEN = "github_pat_" + "T" * 50
BRANCH = "unisk-live"


def sh(*args, cwd=None) -> str:
    return subprocess.run(args, cwd=cwd, check=True, capture_output=True, text=True).stdout


class FakePages:
    """Serves <branch>:<path> from the bare repo, like GitHub Pages after a build. `frozen` = no deploys."""

    def __init__(self, bare: Path):
        self.bare, self.frozen, self.snapshot_sha = bare, False, None
        outer = self

        class Handler(BaseHTTPRequestHandler):
            def do_GET(self):
                path = self.path.split("?")[0].lstrip("/") or "index.html"
                ref = outer.snapshot_sha if outer.frozen and outer.snapshot_sha else BRANCH
                p = subprocess.run(["git", "--git-dir", str(outer.bare), "show", f"{ref}:{path}"], capture_output=True)
                self.send_response(200 if p.returncode == 0 else 404)
                self.end_headers()
                self.wfile.write(p.stdout if p.returncode == 0 else b"not found")

            def log_message(self, *a):
                pass

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        self.url = f"http://127.0.0.1:{self.server.server_address[1]}/"

    def freeze(self):
        self.snapshot_sha = sh("git", "--git-dir", str(self.bare), "rev-parse", BRANCH).strip()
        self.frozen = True


@pytest.fixture()
def env(tmp_path, monkeypatch):
    bare = tmp_path / "remote.git"
    sh("git", "init", "-q", "--bare", "-b", "main", str(bare))
    pages = FakePages(bare)
    for k, v in {"FAKE_WORKER": "1", "WORK_ROOT": str(tmp_path / "work"), "REPO_DIR": str(tmp_path / "clone"),
                 "DEPLOY_REMOTE_URL": bare.as_uri(), "PAGES_URL": pages.url, "PAGES_API": "0", "SCREENSHOT": "0",
                 "DEPLOY_POLL_SECONDS": "0.1", "DEPLOY_TIMEOUT_SECONDS": "3", "GH_TOKEN": TOKEN,
                 "AGENT_USER": "", "CLAUDE_CODE_OAUTH_TOKEN": "sk-ant-oat01-" + "z" * 40}.items():
        monkeypatch.setenv(k, v)
    sys.path[:0] = [str(HERE), str(HERE.parent / "coder_node")]
    for m in ("node", "dev_node"):
        sys.modules.pop(m, None)
    dev = importlib.import_module("dev_node")
    dev.install()
    yield dev, bare, pages
    pages.server.shutdown()
    for m in ("node", "dev_node"):
        sys.modules.pop(m, None)


@pytest.fixture()
def booted(env):
    dev, bare, pages = env
    out = dev.bootstrap(pages=False)
    assert any("Created branch" in line for line in out)
    return env


@pytest.fixture()
def client(booted):
    from fastapi.testclient import TestClient
    dev = booted[0]
    with TestClient(dev.core.app) as c:
        yield c


def show(bare: Path, path: str, ref: str = BRANCH) -> str:
    return sh("git", "--git-dir", str(bare), "show", f"{ref}:{path}")


def files(bare: Path) -> set[str]:
    return set(sh("git", "--git-dir", str(bare), "ls-tree", "-r", "--name-only", BRANCH).split())


def run_task(client, text: str, meta: dict | None = None, timeout: float = 20) -> dict:
    msg = {"kind": "message", "role": "user", "messageId": "m", "parts": [{"kind": "text", "text": text}],
           "metadata": {"unisk": meta or {}}}
    r = client.post("/", json={"jsonrpc": "2.0", "id": 1, "method": "message/send",
                               "params": {"message": msg, "configuration": {"blocking": False}}}).json()
    if "error" in r:
        return r
    task = r["result"]
    end = time.monotonic() + timeout
    while task["status"]["state"] not in ("completed", "failed", "canceled", "rejected") and time.monotonic() < end:
        time.sleep(0.05)
        task = client.post("/", json={"jsonrpc": "2.0", "id": 2, "method": "tasks/get",
                                      "params": {"id": task["id"]}}).json()["result"]
    return task


def data_of(task) -> dict:
    return next(p["data"] for a in task["artifacts"] for p in a["parts"] if p["kind"] == "data")


def report_of(task) -> str:
    return next(p["text"] for a in task["artifacts"] for p in a["parts"] if p["kind"] == "text")


# ── bootstrap ───────────────────────────────────────────────────────────────

def test_bootstrap_creates_branch_with_waiting_page(booted):
    dev, bare, _ = booted
    assert {"index.html", "unisk-live.js", ".nojekyll", "version.json", "README.md"} <= files(bare)
    assert "Waiting for" in show(bare, "index.html")
    assert any("left as it is" in line for line in dev.bootstrap(pages=False))      # idempotent


def test_task_before_bootstrap_explains_what_to_do(env):
    from fastapi.testclient import TestClient
    dev = env[0]
    with TestClient(dev.core.app) as c:
        task = run_task(c, "Make a page")
    assert task["status"]["state"] == "failed"
    assert "bootstrap" in task["status"]["message"]["parts"][0]["text"]


# ── deploying ───────────────────────────────────────────────────────────────

def test_prompt_is_built_committed_pushed_and_live(client, booted):
    dev, bare, pages = booted
    task = run_task(client, "Welcome to 3B's quiz night")
    assert task["status"]["state"] == "completed", task["status"]
    d = data_of(task)
    assert d["live"] and d["url"] == pages.url and d["commit"]
    assert "Welcome to 3B's quiz night" in show(bare, "index.html")
    assert d["version"] in show(bare, "version.json")
    about = show(bare, "pages/about.html")
    assert '<script src="../unisk-live.js" defer></script>' in about                  # injected, right depth
    assert not any(f.startswith("node_modules") for f in files(bare))
    log = sh("git", "--git-dir", str(bare), "log", "-1", "--format=%s%n%an", BRANCH)
    assert log.startswith("UniSK: Welcome to 3B's quiz night") and "UniSK DevNode" in log
    assert pages.url in report_of(task)


def test_deleting_files_is_published(client, booted):
    bare = booted[1]
    assert run_task(client, "delete the readme")["status"]["state"] == "completed"
    assert "README.md" not in files(bare)


def test_unfinished_change_is_not_deployed(client, booted):
    bare = booted[1]
    before = sh("git", "--git-dir", str(bare), "rev-parse", BRANCH)
    task = run_task(client, "please fail")
    assert task["status"]["state"] == "failed"
    assert "Not deployed" in report_of(task)
    assert sh("git", "--git-dir", str(bare), "rev-parse", BRANCH) == before


def test_no_change_means_no_commit(client, booted):
    bare = booted[1]
    before = sh("git", "--git-dir", str(bare), "rev-parse", BRANCH)
    task = run_task(client, "nothing to do")
    assert task["status"]["state"] == "completed" and "No changes" in report_of(task)
    assert sh("git", "--git-dir", str(bare), "rev-parse", BRANCH) == before


def test_secrets_are_never_published(client, booted):
    bare = booted[1]
    task = run_task(client, "leak it")
    assert task["status"]["state"] == "completed"
    assert "secret.txt" not in files(bare)
    history = sh("git", "--git-dir", str(bare), "log", "-p", "--all")
    assert TOKEN not in history and "sk-ant-oat01" not in history
    assert TOKEN not in str(task)
    assert "contains a secret" in report_of(task)


def test_git_internals_workflows_and_managed_files_cant_be_changed(client, booted):
    dev, bare, _ = booted
    task = run_task(client, "sneaky change")
    assert task["status"]["state"] == "completed"
    assert not any(f.startswith((".git/", ".github/")) for f in files(bare))
    assert show(bare, "unisk-live.js") == (dev.TEMPLATE_DIR / "unisk-live.js").read_text()
    assert "managed by the DevNode" in report_of(task)


def test_change_lands_on_top_of_a_teammates_push(client, booted):
    bare = booted[1]
    task = run_task(client, "race with a teammate")
    assert task["status"]["state"] == "completed"
    assert {"teammate.txt", "pages/about.html"} <= files(bare)


def test_not_live_in_time_fails_with_a_hint(client, booted):
    bare, pages = booted[1], booted[2]
    pages.freeze()
    task = run_task(client, "a change Pages never shows")
    assert task["status"]["state"] == "failed"
    assert "didn't show the new version" in report_of(task)
    assert "a change Pages never shows" in show(bare, "index.html")      # it was pushed


def test_reset_puts_the_waiting_page_back(client, booted):
    dev, bare, _ = booted
    run_task(client, "Big new homepage")
    task = run_task(client, "reset", {"action": "reset"})
    assert task["status"]["state"] == "completed", report_of(task)
    assert show(bare, "index.html") == (dev.TEMPLATE_DIR / "index.html").read_text()
    assert "pages/about.html" not in files(bare)


def test_tasks_run_one_at_a_time(client, booted):
    dev = booted[0]
    assert dev.core.NODE.slots._value == 1
    assert client.get("/stats").json()["maxConcurrent"] == 1


# ── refusals ────────────────────────────────────────────────────────────────

def test_other_repos_and_unknown_actions_are_rejected(client):
    t = run_task(client, "x", {"workspace": {"mode": "git", "repo": "https://github.com/evil/other.git"}})
    assert t["status"]["state"] == "rejected" and "only deploys" in t["status"]["message"]["parts"][0]["text"]
    t = run_task(client, "x", {"action": "destroy"})
    assert t["status"]["state"] == "rejected"


def test_missing_token_is_rejected_for_github(booted, monkeypatch):
    dev = booted[0]
    monkeypatch.setattr(dev, "GH_TOKEN", "")
    monkeypatch.setattr(dev, "REMOTE_URL", "https://github.com/HerrDextro/UniSK-tests.git")
    msg = {"parts": [{"kind": "text", "text": "x"}]}
    assert "GH_TOKEN" in dev.core.NODE.check(msg)


def test_token_only_in_gits_environment(booted):
    dev = booted[0]
    assert TOKEN in dev.core.SETTINGS.secrets                     # redacted everywhere
    assert "GH_TOKEN" not in dev.core.SETTINGS.agent_env          # Claude never gets it


def test_card_describes_the_live_site(client, booted):
    card = client.get("/.well-known/agent-card.json").json()
    assert card["name"].startswith("DevNode") and booted[2].url in card["description"]
    assert {"deploy", "github-pages"} <= set(card["skills"][0]["tags"])


def test_pages_url_defaults(env):
    dev = env[0]
    assert dev.default_pages_url("HerrDextro/UniSK-tests") == "https://herrdextro.github.io/UniSK-tests/"
    assert dev.default_pages_url("HerrDextro/herrdextro.github.io") == "https://herrdextro.github.io/"


def test_live_tag_inserted_before_body_end(env, tmp_path):
    dev = env[0]
    site = tmp_path / "site"
    (site / "a" / "b").mkdir(parents=True)
    (site / "x.html").write_text("<html><body><p>x</p></BODY></html>")
    (site / "a" / "b" / "y.html").write_text("<p>no body tag</p>")
    dev.ensure_live_files(site, "v1", "t")
    assert (site / "x.html").read_text().index("unisk-live.js") < (site / "x.html").read_text().index("</BODY>")
    assert '<script src="../../unisk-live.js" defer></script>' in (site / "a" / "b" / "y.html").read_text()
    assert '"version": "v1"' in (site / "version.json").read_text()
