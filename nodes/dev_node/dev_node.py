"""
UniSK DevNode: changes a static website from a prompt and deploys it live on GitHub Pages.

Built on the coder node's A2A server (nodes/coder_node/node.py: same JSON-RPC surface, Claude Code with a
Claude account, task queue, secret handling); this file adds the site, git and deployment parts:

  1. The node keeps its own clone of one branch (DEPLOY_BRANCH, default `unisk-live`) of one repo
     (DEPLOY_REPO) in REPO_DIR. GitHub Pages serves that branch.
  2. Per task, Claude works on a COPY of the site (no .git, no token): the prompt is the task text,
     attachments land in inputs/.
  3. If Claude reports success, the node copies the changed files back, keeps `unisk-live.js` on every
     page, writes a new `version.json`, commits and pushes with GH_TOKEN (a fine-grained PAT).
  4. It waits until GitHub Pages serves the new version.json, takes a phone-sized screenshot of the live
     page and answers with the URL, commit, deploy time and screenshot. Open browsers reload by themselves.

One task at a time (deploys are sequential). `metadata.unisk.action = "reset"` puts the waiting page back.

  python dev_node.py              serve (what the container runs)
  python dev_node.py bootstrap    create the branch with the waiting page and point GitHub Pages at it
  python dev_node.py reset        put the waiting page back and deploy it
  python dev_node.py status       show repo, branch, Pages URL and the live version
"""
from __future__ import annotations

import base64
import json
import logging
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
import uuid
from dataclasses import dataclass, field
from datetime import datetime, timezone
from pathlib import Path
from typing import Callable

HERE = Path(__file__).resolve().parent
sys.path.insert(0, os.getenv("CODER_NODE_DIR", str(HERE.parent / "coder_node")))
import node as core  # noqa: E402  (the coder node's server, reused)

log = logging.getLogger("dev-node")

# ── config ──────────────────────────────────────────────────────────────────

REPO = os.getenv("DEPLOY_REPO", "HerrDextro/UniSK-tests")
if not re.fullmatch(r"[A-Za-z0-9-]+/[A-Za-z0-9._-]+", REPO):
    raise SystemExit("DEPLOY_REPO must look like owner/name")
BRANCH = os.getenv("DEPLOY_BRANCH", "unisk-live")
if not re.fullmatch(r"[A-Za-z0-9._/-]+", BRANCH) or ".." in BRANCH:
    raise SystemExit("DEPLOY_BRANCH is not a valid branch name")
REMOTE_URL = os.getenv("DEPLOY_REMOTE_URL") or f"https://github.com/{REPO}.git"   # tests: a file:// repo


def default_pages_url(repo: str) -> str:
    owner, name = repo.split("/")
    if name.lower() == f"{owner.lower()}.github.io":
        return f"https://{owner.lower()}.github.io/"
    return f"https://{owner.lower()}.github.io/{name}/"


PAGES_URL = (os.getenv("PAGES_URL") or default_pages_url(REPO)).rstrip("/") + "/"
DEPLOY_TIMEOUT = core._env_int("DEPLOY_TIMEOUT_SECONDS", 300)
POLL_SECONDS = float(os.getenv("DEPLOY_POLL_SECONDS", "4"))
PAGES_API = os.getenv("PAGES_API", "1") == "1"            # ask GitHub's API about failed Pages builds
GITHUB_API = os.getenv("GITHUB_API", "https://api.github.com").rstrip("/")
REPO_DIR = Path(os.getenv("REPO_DIR", "/data/repo"))
TEMPLATE_DIR = Path(os.getenv("SITE_TEMPLATE_DIR", str(HERE / "site_template")))
GH_TOKEN = (os.getenv("GH_TOKEN") or "").strip()
GIT_NAME = os.getenv("GIT_AUTHOR_NAME", "UniSK DevNode")
GIT_EMAIL = os.getenv("GIT_AUTHOR_EMAIL", "devnode@unisk.invalid")
SCREENSHOT = os.getenv("SCREENSHOT", "1") == "1"
MAX_FILE_BYTES = core._env_int("MAX_SITE_FILE_BYTES", 20 * 1024 * 1024)
MANAGED = {"unisk-live.js", "version.json", ".nojekyll"}   # the node writes these; Claude's edits are ignored

# git and the screenshot run with their own small environment (the server's is cut down at startup)
_TOOL_ENV = {k: v for k, v in os.environ.items()
             if k in ("PATH", "HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY", "https_proxy", "http_proxy", "no_proxy",
                      "SSL_CERT_FILE", "SSL_CERT_DIR", "GIT_SSL_CAINFO", "NODE_EXTRA_CA_CERTS", "NODE_PATH",
                      "PLAYWRIGHT_BROWSERS_PATH", "LANG")}
GIT_HOME = Path(tempfile.gettempdir()) / "dev-node-home"


# ── git ─────────────────────────────────────────────────────────────────────


class GitError(core.TaskProblem):
    def __init__(self, args: tuple, output: str):
        self.output = core.redact(output.strip())
        super().__init__(f"git {args[0]} failed: {self.output[-600:]}")


def git(*args: str, cwd: Path | None = None, timeout: int = 180) -> str:
    """git as the node (root in the container), with the token only in this process's environment and
    hooks/fsmonitor disabled, so files from the site can't make it run anything."""
    GIT_HOME.mkdir(parents=True, exist_ok=True)
    env = {**_TOOL_ENV, "HOME": str(GIT_HOME), "GIT_TERMINAL_PROMPT": "0", "GIT_CONFIG_NOSYSTEM": "1",
           "GIT_AUTHOR_NAME": GIT_NAME, "GIT_AUTHOR_EMAIL": GIT_EMAIL,
           "GIT_COMMITTER_NAME": GIT_NAME, "GIT_COMMITTER_EMAIL": GIT_EMAIL}
    env.setdefault("PATH", "/usr/local/bin:/usr/bin:/bin")
    if GH_TOKEN and REMOTE_URL.startswith("https://github.com/"):
        basic = base64.b64encode(f"x-access-token:{GH_TOKEN}".encode()).decode()
        env.update(GIT_CONFIG_COUNT="1", GIT_CONFIG_KEY_0="http.https://github.com/.extraheader",
                   GIT_CONFIG_VALUE_0=f"AUTHORIZATION: basic {basic}")
    cmd = ["git", "-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false", "-c", "safe.directory=*", *args]
    p = subprocess.run(cmd, cwd=cwd or REPO_DIR, env=env, capture_output=True, text=True, timeout=timeout)
    if p.returncode != 0:
        raise GitError(args, p.stderr or p.stdout)
    return p.stdout


def branch_exists() -> bool:
    return bool(git("ls-remote", "--heads", REMOTE_URL, BRANCH, cwd=Path(tempfile.gettempdir())).strip())


def sync_clone() -> None:
    """REPO_DIR = exactly the remote branch, nothing else."""
    if not (REPO_DIR / ".git").is_dir():
        shutil.rmtree(REPO_DIR, ignore_errors=True)
        REPO_DIR.mkdir(parents=True)
        git("init", "-q")
        git("remote", "add", "origin", REMOTE_URL)
    git("remote", "set-url", "origin", REMOTE_URL)
    try:
        git("fetch", "-q", "--depth", "20", "origin", f"+refs/heads/{BRANCH}:refs/remotes/origin/{BRANCH}")
    except GitError as e:
        if "couldn't find remote ref" in e.output.lower():
            raise core.TaskProblem(f"Branch '{BRANCH}' doesn't exist in {REPO} yet: run "
                                   "`python dev_node.py bootstrap` once.")
        raise core.TaskProblem(push_hint(e.output) or str(e))
    git("checkout", "-q", "-B", BRANCH, f"origin/{BRANCH}")
    git("reset", "-q", "--hard", f"origin/{BRANCH}")
    git("clean", "-q", "-ffdx")


def push_hint(output: str) -> str:
    low = output.lower()
    if any(s in low for s in ("403", "401", "authentication failed", "permission", "could not read username",
                              "write access", "denied")):
        return (f"GitHub refused access to {REPO}. GH_TOKEN must be a fine-grained token for this repo with "
                "'Contents: Read and write' (and 'Pages: Read and write' for bootstrap).")
    return ""


# ── the site ────────────────────────────────────────────────────────────────


def _walk_files(root: Path):
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = [d for d in dirnames if d not in core.EXCLUDED_DIRS]
        for name in filenames:
            p = Path(dirpath) / name
            if not p.is_symlink() and p.is_file():
                yield p


def safe_target(repo: Path, rel: str) -> Path:
    """repo/rel without leaving the repo through a symlink or ending in .git."""
    parts = Path(rel).parts
    if not parts or parts[0] in (".git", ".github") or ".." in parts:
        raise ValueError(rel)
    cur = repo
    for part in parts[:-1]:
        cur = cur / part
        if cur.is_symlink():
            raise ValueError(rel)
    return repo.joinpath(*parts)


def apply_changes(prep: core.Prepared, repo: Path) -> tuple[list[str], list[str], list[str]]:
    """Copies what Claude created/changed/deleted in its copy of the site into the clone."""
    after = core.snapshot(prep.workspace)
    changed = sorted(p for p, h in after.items() if prep.before.get(p) != h)
    deleted = sorted(p for p in prep.before if p not in after)
    applied, removed, problems = [], [], []
    for rel in changed:
        if rel in MANAGED:
            problems.append(f"{rel}: managed by the DevNode, change ignored")
            continue
        data = (prep.workspace / rel).read_bytes()
        if core.contains_secret(data):
            problems.append(f"{rel}: contains a secret, not published")
            continue
        if len(data) > MAX_FILE_BYTES:
            problems.append(f"{rel}: larger than {MAX_FILE_BYTES} bytes, not published")
            continue
        try:
            target = safe_target(repo, rel)
        except ValueError:
            problems.append(f"{rel}: not allowed (.git, .github or outside the site), ignored")
            continue
        if target.is_symlink():
            target.unlink()
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        applied.append(rel)
    for rel in deleted:
        if rel in MANAGED:
            continue
        try:
            target = safe_target(repo, rel)
        except ValueError:
            continue
        if target.is_symlink() or target.is_file():
            target.unlink()
            removed.append(rel)
    return applied, removed, problems


def apply_template(repo: Path) -> tuple[list[str], list[str], list[str]]:
    """Back to the waiting page: everything except .git is replaced by site_template/."""
    for child in repo.iterdir():
        if child.name == ".git":
            continue
        if child.is_dir() and not child.is_symlink():
            shutil.rmtree(child)
        else:
            child.unlink()
    shutil.copytree(TEMPLATE_DIR, repo, dirs_exist_ok=True)
    return sorted(p.relative_to(repo).as_posix() for p in _walk_files(repo) if ".git" not in p.parts), [], []


LIVE_TAG = '<script src="{prefix}unisk-live.js" defer></script>'


def ensure_live_files(repo: Path, version: str, task_id: str) -> None:
    for name in ("unisk-live.js", ".nojekyll"):
        shutil.copyfile(TEMPLATE_DIR / name, repo / name)
    for page in _walk_files(repo):
        if page.suffix.lower() not in (".html", ".htm") or ".git" in page.relative_to(repo).parts:
            continue
        text = page.read_text(encoding="utf-8", errors="replace")
        if "unisk-live.js" in text:
            continue
        tag = LIVE_TAG.format(prefix="../" * (len(page.relative_to(repo).parts) - 1))
        idx = text.lower().rfind("</body>")
        text = text[:idx] + tag + "\n" + text[idx:] if idx >= 0 else text + "\n" + tag + "\n"
        page.write_text(text, encoding="utf-8")
    (repo / "version.json").write_text(json.dumps({
        "version": version, "task": task_id,
        "deployedAt": datetime.now(timezone.utc).isoformat(timespec="seconds")}) + "\n", encoding="utf-8")


# ── deploying ───────────────────────────────────────────────────────────────


@dataclass
class Deploy:
    version: str = ""
    sha: str = ""
    live: bool = False
    seconds: float = 0.0
    error: str = ""
    nothing: bool = False
    changed: list[str] = field(default_factory=list)
    deleted: list[str] = field(default_factory=list)
    problems: list[str] = field(default_factory=list)


def http_json(url: str, headers: dict | None = None, method: str = "GET", body: dict | None = None,
              timeout: float = 15) -> tuple[int, dict | None]:
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(url, data=data, method=method, headers={
        "User-Agent": "unisk-dev-node", **({"Content-Type": "application/json"} if data else {}), **(headers or {})})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            raw = r.read()
            return r.status, (json.loads(raw) if raw.strip() else None)
    except urllib.error.HTTPError as e:
        try:
            return e.code, json.loads(e.read() or b"null")
        except ValueError:
            return e.code, None
    except (urllib.error.URLError, OSError, ValueError):
        return 0, None


def api_headers() -> dict:
    return {"Authorization": f"Bearer {GH_TOKEN}", "Accept": "application/vnd.github+json",
            "X-GitHub-Api-Version": "2022-11-28"}


def wait_until_live(version: str, sha: str) -> tuple[bool, float, str]:
    """Polls the live version.json until it shows `version`. Stops early if GitHub reports the Pages
    build for this commit as failed."""
    start, polls = time.monotonic(), 0
    while time.monotonic() - start < DEPLOY_TIMEOUT:
        status, data = http_json(f"{PAGES_URL}version.json?t={time.time_ns()}", {"Cache-Control": "no-cache"})
        if status == 200 and isinstance(data, dict) and data.get("version") == version:
            return True, time.monotonic() - start, ""
        polls += 1
        if PAGES_API and GH_TOKEN and polls % 3 == 0:
            st, build = http_json(f"{GITHUB_API}/repos/{REPO}/pages/builds/latest", api_headers())
            if st == 200 and isinstance(build, dict) and build.get("commit") == sha and build.get("status") == "errored":
                msg = (build.get("error") or {}).get("message") or "unknown error"
                return False, time.monotonic() - start, f"GitHub Pages build failed: {core.redact(str(msg))}"
        time.sleep(POLL_SECONDS)
    return False, time.monotonic() - start, (
        f"Pushed, but {PAGES_URL} didn't show the new version within {DEPLOY_TIMEOUT} s. Check the "
        f"repo's Actions tab (pages build and deployment) and Settings > Pages (source: branch {BRANCH}, /).")


def deploy(apply: Callable[[Path], tuple[list[str], list[str], list[str]]], subject: str, task_id: str,
           on_status: Callable[[str], None] = lambda s: None) -> Deploy:
    """Sync, apply, commit, push (twice if someone else pushed in between), then wait until live."""
    result = Deploy()
    for attempt in (1, 2):
        sync_clone()
        result.changed, result.deleted, result.problems = apply(REPO_DIR)
        result.version = uuid.uuid4().hex[:12]
        ensure_live_files(REPO_DIR, result.version, task_id)
        git("add", "-A")
        pending = [line for line in git("status", "--porcelain").splitlines() if not line.endswith("version.json")]
        if not pending:
            result.nothing = True
            git("reset", "-q", "--hard", f"origin/{BRANCH}")
            return result
        git("commit", "-q", "-m", subject[:72], "-m", f"UniSK task {task_id}, version {result.version}")
        result.sha = git("rev-parse", "HEAD").strip()
        on_status("Pushing to GitHub.")
        try:
            git("push", "-q", "origin", f"HEAD:refs/heads/{BRANCH}")
            break
        except GitError as e:
            if attempt == 1 and any(s in e.output.lower() for s in ("rejected", "fetch first", "non-fast-forward")):
                on_status("Someone else pushed meanwhile; applying the change on top and pushing again.")
                continue
            raise core.TaskProblem(push_hint(e.output) or str(e))
    on_status(f"Pushed {result.sha[:7]}; waiting until GitHub Pages serves it (usually under a minute).")
    result.live, result.seconds, result.error = wait_until_live(result.version, result.sha)
    return result


def screenshot(url: str, out: Path) -> bytes | None:
    """Phone-sized screenshot of the live page with Playwright, as the agent user (Chromium won't run as
    root without --no-sandbox). Best effort."""
    script = ("const {chromium}=require('playwright');(async()=>{const b=await chromium.launch();"
              "const p=await b.newPage({viewport:{width:390,height:844},deviceScaleFactor:2});"
              "await p.goto(process.argv[1],{waitUntil:'networkidle',timeout:30000});await p.waitForTimeout(1000);"
              "await p.screenshot({path:process.argv[2]});await b.close();})()"
              ".catch(e=>{console.error(e.message);process.exit(1)})")
    cmd = ["node", "-e", script, url, str(out)]
    ids = core.agent_uid_gid()
    env = {**_TOOL_ENV, "HOME": "/tmp"}
    if ids and shutil.which("setpriv"):
        cmd = ["setpriv", f"--reuid={ids[0]}", f"--regid={ids[1]}", "--init-groups", "--", *cmd]
        out.parent.mkdir(parents=True, exist_ok=True)
        os.chown(out.parent, *ids)
    try:
        p = subprocess.run(cmd, env=env, capture_output=True, text=True, timeout=90)
        return out.read_bytes() if p.returncode == 0 and out.exists() else None
    except (OSError, subprocess.TimeoutExpired):
        return None


# ── the node ────────────────────────────────────────────────────────────────

DEV_RULES = f"""
You are the UniSK DevNode, changing a live website during a presentation. The audience has the page
open on their phones and sees your result as soon as it is deployed.

- Your working directory is the website: branch `{BRANCH}` of {REPO}, served by GitHub Pages at
  {PAGES_URL}. When you finish, the node commits your changes, pushes them and waits until they are live.
  Don't use git and don't try to deploy yourself.
- GitHub Pages serves static files only: HTML, CSS, JavaScript, images. No server code, no build step,
  no npm packages at runtime; libraries only from a CDN (cdn.jsdelivr.net, cdnjs.cloudflare.com). If the
  task asks for backend features (accounts, a leaderboard, a guestbook, a database), build them in the
  browser (localStorage) and say so in the summary.
- Mobile first: most visitors use a phone (about 390 px wide). Use relative links: the site lives under a
  sub-path of github.io, not at /.
- Keep `<script src="unisk-live.js" defer></script>` on every HTML page (with ../ in subfolders): it
  reloads open browsers when a new version is live. Don't edit unisk-live.js, version.json or
  .nojekyll (the node manages them) and don't add .github/ files.
- Be quick: people are waiting. Aim for a complete, good-looking result in a few minutes, then stop.
- Check your work: serve the folder (`python3 -m http.server 8080 &`) and open it with Playwright
  (Node: `require('playwright')`, Chromium is installed) at 390x844; look at a screenshot and the console
  errors, fix what's broken.
- Attached files (images, texts) are in the inputs folder; copy what the site needs into the site.
- No secrets, personal data or copyrighted material (brand logos, photos of real people) on the site.
- Finish with the structured result: success, summary (what changed, 2-4 sentences), not_done.
""".strip()


def task_text(message: dict) -> str:
    return " ".join(p.get("text", "") for p in message.get("parts", []) if p.get("kind") == "text").strip()


def action_of(message: dict) -> str:
    return str(core.unisk_meta(message).get("action") or "").lower()


class DevNode(core.Node):
    def __init__(self) -> None:
        super().__init__()
        import asyncio
        self.slots = asyncio.Semaphore(1)            # one deploy at a time

    def check(self, message: dict) -> str | None:
        meta = core.unisk_meta(message)
        ws = meta.get("workspace") if isinstance(meta.get("workspace"), dict) else {}
        repo = str(ws.get("repo") or "")
        if repo and REPO.lower() not in repo.lower():
            return f"this DevNode only deploys {REPO} (branch {BRANCH}); it can't work on {repo}"
        if action_of(message) not in ("", "reset"):
            return f"unknown action '{action_of(message)}' (supported: reset)"
        if not GH_TOKEN and REMOTE_URL.startswith("https://"):
            return "GH_TOKEN is not set: the DevNode needs a fine-grained GitHub token to deploy"
        stripped = {**message, "metadata": {"unisk": {k: v for k, v in meta.items() if k != "workspace"}}}
        return core.check_message(stripped)

    def prepare(self, workdir: Path, message: dict) -> core.Prepared:
        sync_clone()
        return core.prepare_workspace(workdir, message, seed_dir=REPO_DIR,
                                      seed_label=f"the live website (branch {BRANCH} of {REPO}, {PAGES_URL})")

    async def work(self, job: core.Job, prep: core.Prepared) -> core.Outcome:
        if action_of(job.message) == "reset":
            return core.Outcome(True, "Put the waiting page back.")
        if core.FAKE_WORKER:
            return await fake_site_worker(job, prep, self)
        return await core.claude_worker(job, prep, self, rules=DEV_RULES)

    def finish(self, job: core.Job, prep: core.Prepared, outcome: core.Outcome) -> tuple[dict, bool]:
        task_id = job.task["id"]
        if not outcome.success or outcome.error:
            return site_artifact(outcome, None, None, "Not deployed: the change wasn't finished, the live site "
                                 "is unchanged."), False
        reset = action_of(job.message) == "reset"
        subject = "UniSK: reset to the waiting page" if reset else \
            "UniSK: " + core.redact((task_text(job.message).splitlines() or ["update"])[0])
        result = deploy(apply_template if reset else (lambda repo: apply_changes(prep, repo)), subject, task_id,
                        lambda note: self.set_state(job, "working", note))
        shot = None
        if result.live and SCREENSHOT:
            self.set_state(job, "working", "Live. Taking a screenshot.")
            shot = screenshot(f"{PAGES_URL}?v={result.version}", prep.root / "shot" / "screenshot.png")
        ok = result.live or result.nothing
        return site_artifact(outcome, result, shot), ok


async def fake_site_worker(job: core.Job, prep: core.Prepared, node: core.Node) -> core.Outcome:
    """Scripted stand-in for Claude (tests). Words in the task text steer it."""
    import asyncio
    text = task_text(job.message).lower()
    ws = prep.workspace
    await asyncio.sleep(0.1)
    if "fail" in text:
        return core.Outcome(False, "Couldn't do it (asked to fail).", not_done="everything")
    if "nothing" in text:
        return core.Outcome(True, "Nothing to change.")
    index = ws / "index.html"
    html = index.read_text(encoding="utf-8")
    html = re.sub(r"<h1>.*?</h1>", f"<h1>{task_text(job.message).splitlines()[0]}</h1>", html, count=1, flags=re.S)
    index.write_text(html, encoding="utf-8")
    (ws / "pages").mkdir(exist_ok=True)
    (ws / "pages" / "about.html").write_text("<!DOCTYPE html><html><body><p>About</p></body></html>", encoding="utf-8")
    (ws / "node_modules" / "x").mkdir(parents=True, exist_ok=True)
    (ws / "node_modules" / "x" / "i.js").write_text("ignored", encoding="utf-8")
    if "delete" in text and (ws / "README.md").exists():
        (ws / "README.md").unlink()
    if "leak" in text:
        (ws / "secret.txt").write_text(f"token={core.SETTINGS.secrets[0]}\n", encoding="utf-8")
    if "sneaky" in text:
        (ws / ".git" / "hooks").mkdir(parents=True, exist_ok=True)
        (ws / ".git" / "hooks" / "pre-commit").write_text("#!/bin/sh\ntouch /tmp/pwned\n", encoding="utf-8")
        (ws / ".github" / "workflows").mkdir(parents=True, exist_ok=True)
        (ws / ".github" / "workflows" / "x.yml").write_text("on: push\n", encoding="utf-8")
        (ws / "unisk-live.js").write_text("// removed\n", encoding="utf-8")
    if "race" in text:      # someone else pushes to the branch while Claude works
        other = Path(tempfile.mkdtemp())
        git("clone", "-q", "--branch", BRANCH, REMOTE_URL, str(other), cwd=other.parent)
        (other / "teammate.txt").write_text("from a teammate\n", encoding="utf-8")
        git("add", "-A", cwd=other)
        git("commit", "-q", "-m", "teammate", cwd=other)
        git("push", "-q", "origin", BRANCH, cwd=other)
        shutil.rmtree(other, ignore_errors=True)
    return core.Outcome(True, "Changed the heading and added pages/about.html.", turns=1, duration_s=0.1)


def site_artifact(outcome: core.Outcome, result: Deploy | None, shot: bytes | None, note: str = "") -> dict:
    live = bool(result and result.live)
    title = "Live" if live else ("No changes to deploy" if result and result.nothing else "Not live")
    lines = [f"## {title}", outcome.summary.strip()]
    if note:
        lines.append(note)
    if outcome.error:
        lines += ["### Error", outcome.error]
    if result and not result.nothing:
        commit = f"[{result.sha[:7]}](https://github.com/{REPO}/commit/{result.sha})" if result.sha else "-"
        lines.append(f"### Site\n[{PAGES_URL}]({PAGES_URL}) · commit {commit} · version `{result.version}`" +
                     (f" · live {result.seconds:.0f} s after the push" if live else ""))
        if result.error:
            lines.append(result.error)
        files = [f"- {p}" for p in result.changed[:100]] + [f"- {p} (deleted)" for p in result.deleted[:100]]
        lines.append("### Files\n" + ("\n".join(files) if files else "none"))
    if result and result.problems:
        lines.append("### Problems\n" + "\n".join(f"- {p}" for p in result.problems))
    if outcome.not_done.strip():
        lines.append("### Not done\n" + outcome.not_done.strip())
    lines.append(f"_{outcome.turns} turns, {outcome.duration_s / 60:.1f} min of work_")
    data = {"success": live or bool(result and result.nothing), "url": PAGES_URL, "live": live,
            "commit": result.sha if result else None, "version": result.version if result else None,
            "secondsToLive": round(result.seconds, 1) if result else None,
            "changed": result.changed if result else [], "deleted": result.deleted if result else [],
            "problems": result.problems if result else []}
    parts = [core.text_part(core.redact("\n\n".join(lines))), {"kind": "data", "data": data}]
    if shot:
        parts.append({"kind": "file", "file": {"name": "screenshot.png", "mimeType": "image/png",
                                               "bytes": base64.b64encode(shot).decode()}})
    return {"artifactId": str(uuid.uuid4()), "name": "deployment", "parts": parts}


_coder_card = core.agent_card       # the coder node's card, used as the base


def dev_agent_card() -> dict:
    card = _coder_card()
    card.update({
        "name": os.getenv("NODE_NAME", "DevNode (live site)"),
        "description": (f"Changes the UniSK live website ({PAGES_URL}) from a prompt and deploys it to GitHub "
                        "Pages, usually live within a minute or two. Static sites only (HTML, CSS, JavaScript); "
                        "backend-like features run in the browser. One deploy at a time."),
        "skills": [
            {"id": "update-site", "name": "Change the live site", "description": "Build or change the live demo "
             "website from a prompt and deploy it", "tags": ["deploy", "web", "site", "github-pages", "html"],
             "examples": ["Turn the waiting page into a quiz about our class with a scoreboard"]},
            {"id": "reset-site", "name": "Reset the site", "description": "Put the waiting page back "
             "(metadata.unisk.action = reset)", "tags": ["deploy", "reset"], "examples": ["reset"]},
        ],
    })
    return card


def install() -> DevNode:
    """Makes the shared server (node.app) serve the DevNode."""
    core.NODE = DevNode()
    core.agent_card = dev_agent_card
    core.MAX_CONCURRENT = 1
    return core.NODE


# ── commands ────────────────────────────────────────────────────────────────


def configure_pages() -> str:
    """Points GitHub Pages at BRANCH (root). Needs 'Pages: Read and write' on the token."""
    url = f"{GITHUB_API}/repos/{REPO}/pages"
    body = {"source": {"branch": BRANCH, "path": "/"}, "build_type": "legacy"}
    status, data = http_json(url, api_headers())
    if status == 200 and isinstance(data, dict):
        src = data.get("source") or {}
        if src.get("branch") == BRANCH and src.get("path") == "/" and data.get("build_type") != "workflow":
            return f"GitHub Pages already serves branch {BRANCH}: {data.get('html_url') or PAGES_URL}"
        status, data = http_json(url, api_headers(), "PUT", body)
        if status in (200, 204):
            return f"GitHub Pages now serves branch {BRANCH} (it was {src.get('branch')}{src.get('path', '')})."
    elif status == 404:
        status, data = http_json(url, api_headers(), "POST", body)
        if status in (200, 201):
            return f"GitHub Pages enabled for branch {BRANCH}."
    msg = (data or {}).get("message") if isinstance(data, dict) else None
    return (f"Couldn't configure GitHub Pages through the API (HTTP {status}: {msg}). Set it by hand: "
            f"https://github.com/{REPO}/settings/pages -> Source: Deploy from a branch -> {BRANCH} / (root).")


def bootstrap(pages: bool = True) -> list[str]:
    out = []
    if branch_exists():
        out.append(f"Branch {BRANCH} already exists in {REPO}; left as it is.")
    else:
        tmp = Path(tempfile.mkdtemp())
        try:
            git("init", "-q", "-b", BRANCH, cwd=tmp)
            shutil.copytree(TEMPLATE_DIR, tmp, dirs_exist_ok=True)
            ensure_live_files(tmp, uuid.uuid4().hex[:12], "bootstrap")
            git("add", "-A", cwd=tmp)
            git("commit", "-q", "-m", "UniSK: waiting page", cwd=tmp)
            git("push", "-q", REMOTE_URL, f"HEAD:refs/heads/{BRANCH}", cwd=tmp)
            out.append(f"Created branch {BRANCH} in {REPO} with the waiting page.")
        except GitError as e:
            raise SystemExit(push_hint(e.output) or str(e))
        finally:
            shutil.rmtree(tmp, ignore_errors=True)
    if pages:
        out.append(configure_pages() if GH_TOKEN else "GH_TOKEN not set: GitHub Pages not configured.")
    out.append(f"Live URL (for the QR code): {PAGES_URL}")
    return out


def main(argv: list[str]) -> None:
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s")
    cmd = argv[1] if len(argv) > 1 else "serve"
    if cmd == "serve":
        import asyncio
        install()
        log.info("DevNode for %s (branch %s) -> %s", REPO, BRANCH, PAGES_URL)
        asyncio.run(core.serve())
    elif cmd == "bootstrap":
        print("\n".join(bootstrap()))
    elif cmd == "reset":
        r = deploy(apply_template, "UniSK: reset to the waiting page", "cli-reset", print)
        print("nothing to reset" if r.nothing else (f"live after {r.seconds:.0f} s" if r.live else r.error))
    elif cmd == "status":
        status, data = http_json(f"{PAGES_URL}version.json?t={time.time_ns()}")
        print(f"repo {REPO}, branch {BRANCH} ({'exists' if branch_exists() else 'missing'})\nurl {PAGES_URL}\n"
              f"live version: {data if status == 200 else f'HTTP {status}'}")
    else:
        raise SystemExit(__doc__)


if __name__ == "__main__":
    main(sys.argv)
