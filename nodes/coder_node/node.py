"""
UniSKv2 coder node: an A2A server that runs Claude Code on coding tasks, signed in with a Claude account.

Wrap it with node_builder/unisk-wrap.sh (see README.md); the wrapper registers it with the router,
checks the router's invoke tokens and forwards A2A JSON-RPC here.

A2A (JSON-RPC 2.0 on POST /, v0.3 method names plus the v1.0 aliases):
  message/send  | SendMessage   answers at once with the Task (submitted) when configuration.blocking
                                is false, otherwise waits up to BLOCKING_WAIT_SECONDS
  tasks/get     | GetTask
  tasks/cancel  | CancelTask
  GET /.well-known/agent-card.json, GET /health, GET /stats

Workspace: files mode only (no git; a deployment node takes care of delivering the code).
  in   every FilePart (bytes) is saved to <task>/inputs/ and listed in the prompt; Claude can read
       text, images and PDFs from there. A zip named workspace.zip (or the name given in
       metadata.unisk.workspace.archive) is unpacked as the starting project instead.
  out  the task's artifact holds a text report, a data part {success, changed, deleted, ...} and
       result.zip with every file the task created or changed (relative paths kept). With few
       files they are also attached one by one.

Login: CLAUDE_CODE_OAUTH_TOKEN from `claude setup-token` (Pro, Max, Team or Enterprise plan).
API keys are deliberately not supported here and are removed from the agent's environment, because
Claude Code would prefer them over the Claude account.
"""
from __future__ import annotations

import asyncio
import base64
import hashlib
import io
import json
import logging
import mimetypes
import os
import pwd
import re
import shlex
import shutil
import time
import uuid
import zipfile
from dataclasses import dataclass, field
from datetime import datetime, timezone
from pathlib import Path, PurePosixPath
from typing import Any

from fastapi import FastAPI, Request
from fastapi.responses import JSONResponse

log = logging.getLogger("coder-node")

# ── config ──────────────────────────────────────────────────────────────────


def _env_int(name: str, default: int) -> int:
    try:
        return int(os.getenv(name, str(default)))
    except ValueError:
        raise SystemExit(f"{name} must be a whole number")


PORT = _env_int("PORT", 8000)                                   # the wrapper's UPSTREAM port
NODE_NAME = os.getenv("NODE_NAME", "Coder node (Claude Code)")
NODE_DESCRIPTION = os.getenv(
    "NODE_DESCRIPTION",
    "Builds and changes software projects with Claude Code: web apps (HTML/CSS/JS, Node/Express), "
    ".NET / ASP.NET Core, Python, tests with Playwright. Takes files in, returns the changed files.")
WORK_ROOT = Path(os.getenv("WORK_ROOT", "/work"))
MAX_CONCURRENT = max(1, _env_int("MAX_CONCURRENT_TASKS", 2))     # tasks Claude works on at the same time
MAX_TASKS = _env_int("MAX_TASKS", 0)                             # >0: take this many, then drain and exit
EXIT_GRACE_SECONDS = _env_int("EXIT_GRACE_SECONDS", 600)         # wait this long for results to be fetched
TASK_TIMEOUT = _env_int("TASK_TIMEOUT_SECONDS", 2700)
MAX_TURNS = _env_int("MAX_TURNS", 250)
BLOCKING_WAIT = _env_int("BLOCKING_WAIT_SECONDS", 50)            # the router gives up after 60 s
MAX_INPUT_BYTES = _env_int("MAX_INPUT_BYTES", 50 * 1024 * 1024)
MAX_UNZIPPED_BYTES = _env_int("MAX_UNZIPPED_BYTES", 500 * 1024 * 1024)
MAX_RESULT_BYTES = _env_int("MAX_RESULT_BYTES", 3 * 1024 * 1024)  # router relays at most 4 MiB (A2A:MaxResponseBytes)
KEEP_TASKS = _env_int("KEEP_TASKS", 100)                         # finished tasks kept for tasks/get
KEEP_WORKDIRS = os.getenv("KEEP_WORKDIRS", "0") == "1"
CLAUDE_MODEL = os.getenv("CLAUDE_MODEL") or None
AGENT_USER = os.getenv("AGENT_USER", "agent")                    # Claude runs as this user when we are root
EXTRA_SYSTEM_PROMPT_FILE = os.getenv("EXTRA_SYSTEM_PROMPT_FILE", "")
FAKE_WORKER = os.getenv("FAKE_WORKER", "0") == "1"               # tests: no Claude, a scripted worker
PUBLIC_URL = os.getenv("PUBLIC_URL", f"http://127.0.0.1:{PORT}")

TERMINAL = {"completed", "failed", "canceled", "rejected"}
EXCLUDED_DIRS = {".git", "node_modules", "bin", "obj", "__pycache__", ".venv", "venv", ".pytest_cache",
                 "test-results", "playwright-report", ".playwright", ".cache", ".npm", ".nuget"}

# ── secrets and the agent's environment ─────────────────────────────────────
# Read once, then the process environment is cut down to an allow-list: Claude's Bash tool inherits
# it, and the wrapper's REGISTRATION_TOKEN (or a stray API key) has no business there.

SECRET_VARS = ("CLAUDE_CODE_OAUTH_TOKEN", "REGISTRATION_TOKEN", "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN",
               "GH_TOKEN", "GITHUB_TOKEN", "MSSQL_SA_PASSWORD")
SAFE_VARS = {"PATH", "LANG", "LC_ALL", "TZ", "TERM", "SSL_CERT_FILE", "SSL_CERT_DIR", "REQUESTS_CA_BUNDLE",
             "NODE_EXTRA_CA_CERTS", "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "http_proxy", "https_proxy",
             "no_proxy", "PLAYWRIGHT_BROWSERS_PATH", "DOTNET_ROOT", "DOTNET_CLI_TELEMETRY_OPTOUT", "DOTNET_NOLOGO",
             "DOTNET_SKIP_FIRST_TIME_EXPERIENCE", "DOTNET_GENERATE_ASPNET_CERTIFICATE", "NUGET_XMLDOC_MODE",
             "PIP_BREAK_SYSTEM_PACKAGES", "PIP_CERT", "CI", "NODE_PATH"}
PASSTHROUGH = [v.strip() for v in os.getenv("AGENT_ENV_PASSTHROUGH", "").split(",") if v.strip()]


@dataclass
class Settings:
    oauth_token: str | None
    secrets: list[str]
    agent_env: dict[str, str]
    warnings: list[str] = field(default_factory=list)


def load_settings(environ: dict[str, str]) -> Settings:
    warnings = []
    token = (environ.get("CLAUDE_CODE_OAUTH_TOKEN") or "").strip() or None
    for name in ("ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN"):
        if environ.get(name):
            warnings.append(f"{name} is set but ignored: this node signs in with a Claude account "
                            "(CLAUDE_CODE_OAUTH_TOKEN) only")
    secrets = [environ[v] for v in SECRET_VARS if environ.get(v)]
    secrets += [environ[v] for v in PASSTHROUGH if environ.get(v)]
    agent_env = {k: v for k, v in environ.items() if k in SAFE_VARS or k in PASSTHROUGH}
    return Settings(token, sorted({s for s in secrets if len(s) >= 6}, key=len, reverse=True), agent_env, warnings)


SETTINGS = load_settings(dict(os.environ))
TOKEN_PATTERN = re.compile(r"sk-ant-[A-Za-z0-9_\-]{10,}")


def redact(text: str) -> str:
    for s in SETTINGS.secrets:
        text = text.replace(s, "[redacted]")
    return TOKEN_PATTERN.sub("[redacted]", text)


def contains_secret(data: bytes) -> bool:
    return any(s.encode() in data for s in SETTINGS.secrets) or bool(TOKEN_PATTERN.search(data.decode("latin-1")))


# ── tasks ───────────────────────────────────────────────────────────────────


def now() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


def text_part(text: str) -> dict:
    return {"kind": "text", "text": text}


def agent_message(text: str) -> dict:
    return {"kind": "message", "role": "agent", "messageId": str(uuid.uuid4()), "parts": [text_part(text)]}


class RpcError(Exception):
    def __init__(self, code: int, message: str):
        super().__init__(message)
        self.code, self.message = code, message


@dataclass
class Job:
    task: dict                                  # the A2A Task as served by tasks/get
    message: dict                               # the incoming message (with file bytes)
    runner: asyncio.Task | None = None
    done: asyncio.Event = field(default_factory=asyncio.Event)
    fetched_after_end: bool = False             # tasks/get saw the final state (ephemeral mode waits for it)
    finished_at: float = 0.0


class Node:
    def __init__(self) -> None:
        self.jobs: dict[str, Job] = {}
        self.slots = asyncio.Semaphore(MAX_CONCURRENT)
        self.accepted = 0
        self.running = 0
        self.exit_requested = asyncio.Event()

    # ---- state helpers

    def queued(self) -> int:
        return sum(1 for j in self.jobs.values() if j.task["status"]["state"] == "submitted")

    def set_state(self, job: Job, state: str, note: str | None = None) -> None:
        if job.task["status"]["state"] in TERMINAL:
            return
        job.task["status"] = {"state": state, "timestamp": now()}
        if note:
            job.task["status"]["message"] = agent_message(redact(note))
        if state in TERMINAL:
            job.finished_at = time.monotonic()
            job.done.set()
            self._forget_old()
            self._maybe_exit()

    def _forget_old(self) -> None:
        ended = sorted((j for j in self.jobs.values() if j.task["status"]["state"] in TERMINAL),
                       key=lambda j: j.finished_at)
        for j in ended[:max(0, len(ended) - KEEP_TASKS)]:
            self.jobs.pop(j.task["id"], None)

    def _maybe_exit(self) -> None:
        """Ephemeral instances (MAX_TASKS > 0) exit once they took their tasks, every one has ended
        and its final state was fetched (or EXIT_GRACE_SECONDS passed)."""
        if MAX_TASKS <= 0 or self.accepted < MAX_TASKS:
            return
        jobs = list(self.jobs.values())
        if any(j.task["status"]["state"] not in TERMINAL for j in jobs):
            return
        if all(j.fetched_after_end for j in jobs):
            self.exit_requested.set()

    # ---- JSON-RPC methods

    def send(self, params: dict) -> Job:
        message = params.get("message")
        if not isinstance(message, dict) or not isinstance(message.get("parts"), list) or not message["parts"]:
            raise RpcError(-32602, "params.message with parts is required")
        if message.get("taskId"):
            raise RpcError(-32004, "follow-up messages are not supported: this node never asks for input; "
                                   "send a new task instead")
        task_id = str(uuid.uuid4())
        task = {
            "kind": "task",
            "id": task_id,
            "contextId": str(message.get("contextId") or uuid.uuid4()),
            "status": {"state": "submitted", "timestamp": now()},
            "history": [strip_file_bytes(message)],
            "artifacts": [],
            "metadata": {"node": NODE_NAME},
        }
        job = Job(task=task, message=message)
        self.jobs[task_id] = job
        draining = MAX_TASKS > 0 and self.accepted >= MAX_TASKS
        problem = "this instance is draining (MAX_TASKS reached); send the task to another node" if draining \
            else self.check(message)
        if problem:
            job.task["status"] = {"state": "rejected", "timestamp": now(), "message": agent_message(problem)}
            job.finished_at = time.monotonic()
            job.done.set()
            return job
        self.accepted += 1
        waiting = self.queued() - 1                     # submitted tasks before this one
        if self.running + waiting >= MAX_CONCURRENT:
            job.task["status"]["message"] = agent_message(
                f"Queued behind {self.running + waiting - MAX_CONCURRENT + 1} task(s); "
                f"{MAX_CONCURRENT} run at a time.")
        job.runner = asyncio.create_task(self.run(job))
        return job

    def get(self, params: dict, mark_fetched: bool = True) -> dict:
        job = self.jobs.get(str(params.get("id")))
        if job is None:
            raise RpcError(-32001, "Task not found")
        if mark_fetched and job.task["status"]["state"] in TERMINAL and not job.fetched_after_end:
            job.fetched_after_end = True
            self._maybe_exit()
        task = json.loads(json.dumps(job.task))
        hl = params.get("historyLength")
        if isinstance(hl, int):
            task["history"] = task["history"][-hl:] if hl > 0 else []
        return task

    def cancel(self, params: dict) -> dict:
        job = self.jobs.get(str(params.get("id")))
        if job is None:
            raise RpcError(-32001, "Task not found")
        if job.task["status"]["state"] in TERMINAL:
            raise RpcError(-32002, "Task cannot be canceled (already finished)")
        self.set_state(job, "canceled", "Canceled on request.")
        if job.runner:
            job.runner.cancel()
        return self.get(params, mark_fetched=False)

    # ---- running a task (the hooks below are what specialised nodes, e.g. nodes/dev_node, override)

    def check(self, message: dict) -> str | None:
        """Why this node can't take the message, or None."""
        return check_message(message)

    def prepare(self, workdir: Path, message: dict) -> "Prepared":
        """Runs in a worker thread: build the task's workspace and prompt."""
        return prepare_workspace(workdir, message)

    async def work(self, job: Job, prep: "Prepared") -> "Outcome":
        return await run_worker(job, prep, self)

    def finish(self, job: Job, prep: "Prepared", outcome: "Outcome") -> tuple[dict, bool]:
        """Runs in a worker thread: turn the workspace into the task's artifact; returns (artifact, ok)."""
        return collect_result(prep, outcome)

    async def run(self, job: Job) -> None:
        workdir = WORK_ROOT / job.task["id"]
        try:
            async with self.slots:
                if job.task["status"]["state"] in TERMINAL:      # canceled while queued
                    return
                self.running += 1
                try:
                    self.set_state(job, "working", "Preparing the workspace.")
                    prepared = await asyncio.to_thread(self.prepare, workdir, job.message)
                    if job.task["status"]["state"] in TERMINAL:
                        return
                    self.set_state(job, "working", "Claude is working on it.")
                    outcome = await asyncio.wait_for(self.work(job, prepared), TASK_TIMEOUT)
                    artifact, ok = await asyncio.to_thread(self.finish, job, prepared, outcome)
                    job.task["artifacts"].append(artifact)
                    self.set_state(job, "completed" if ok else "failed", outcome.headline(ok))
                finally:
                    self.running -= 1
        except asyncio.CancelledError:
            self.set_state(job, "canceled", "Canceled.")
        except asyncio.TimeoutError:
            self.set_state(job, "failed", f"Timed out after {TASK_TIMEOUT} s (TASK_TIMEOUT_SECONDS).")
        except TaskProblem as e:
            self.set_state(job, "failed", str(e))
        except Exception as e:  # noqa: BLE001 - a broken task must not take the node down
            log.exception("task %s crashed", job.task["id"])
            self.set_state(job, "failed", f"Node error: {type(e).__name__}: {e}")
        finally:
            if not KEEP_WORKDIRS:
                shutil.rmtree(workdir, ignore_errors=True)


class TaskProblem(Exception):
    """A task that can't be done as sent; the message is shown to the caller."""


# ── messages and the workspace ──────────────────────────────────────────────


def strip_file_bytes(message: dict) -> dict:
    """History copy of a message without the attachment bytes (they can be megabytes, and the router
    relays at most 4 MiB per answer)."""
    parts = []
    for p in message.get("parts", []):
        if isinstance(p, dict) and p.get("kind") == "file":
            f = p.get("file") or {}
            size = len(f.get("bytes") or "") * 3 // 4
            parts.append(text_part(f"[attachment {f.get('name', 'file')} ({f.get('mimeType', '?')}, ~{size} bytes)]"))
        else:
            parts.append(p)
    return {**message, "parts": parts}


def unisk_meta(message: dict) -> dict:
    meta = (message.get("metadata") or {}).get("unisk") or {}
    return meta if isinstance(meta, dict) else {}


def check_message(message: dict) -> str | None:
    """Why the task can't be taken, or None."""
    ws = unisk_meta(message).get("workspace") or {}
    mode = ws.get("mode", "files") if isinstance(ws, dict) else "files"
    if mode != "files":
        return (f"workspace mode '{mode}' is not supported: this node works in 'files' mode only (send the "
                "project as workspace.zip and take the changed files from result.zip)")
    total = 0
    for p in message["parts"]:
        if not isinstance(p, dict) or p.get("kind") not in ("text", "file", "data"):
            return "unsupported part (expected text, file or data parts)"
        if p["kind"] == "file":
            f = p.get("file")
            if not isinstance(f, dict) or not (f.get("bytes") or f.get("uri")):
                return "file parts need 'bytes' (or 'uri')"
            total += len(f.get("bytes") or "") * 3 // 4
    if total > MAX_INPUT_BYTES:
        return f"attachments too large ({total} > {MAX_INPUT_BYTES} bytes)"
    return None


SAFE_NAME = re.compile(r"[^A-Za-z0-9._ -]+")


def safe_filename(name: str, taken: set[str]) -> str:
    base = SAFE_NAME.sub("_", PurePosixPath(str(name).replace("\\", "/")).name).strip(" .") or "file"
    candidate, n = base, 1
    while candidate.lower() in taken:
        stem, dot, ext = base.rpartition(".")
        candidate = f"{stem}-{n}.{ext}" if dot else f"{base}-{n}"
        n += 1
    taken.add(candidate.lower())
    return candidate


@dataclass
class Prepared:
    root: Path
    workspace: Path
    inputs: Path
    prompt: str
    before: dict[str, str]                     # relative path -> sha256 of the starting project
    input_files: list[str]                     # names in inputs/


def agent_uid_gid() -> tuple[int, int] | None:
    if os.geteuid() != 0 or not AGENT_USER:
        return None
    try:
        pw = pwd.getpwnam(AGENT_USER)
        return pw.pw_uid, pw.pw_gid
    except KeyError:
        return None


def agent_cli_path() -> str | None:
    """When the node runs as root, Claude Code is started through a small launcher that drops to
    AGENT_USER with its own groups (setpriv). The SDK's own `user=` option keeps root's group."""
    ids = agent_uid_gid()
    if not ids:
        return None
    setpriv = shutil.which("setpriv")
    if not setpriv:
        raise TaskProblem("setpriv (util-linux) is missing; can't drop root for Claude Code")
    import claude_agent_sdk
    real = Path(claude_agent_sdk.__file__).parent / "_bundled" / "claude"
    real_cli = str(real) if real.exists() else (shutil.which("claude") or "claude")
    launcher = Path("/run/coder-node/claude-as-agent")
    if not launcher.exists():
        launcher.parent.mkdir(parents=True, exist_ok=True, mode=0o755)
        launcher.write_text(f"#!/bin/sh\nexec {setpriv} --reuid={ids[0]} --regid={ids[1]} --init-groups "
                            f"--inh-caps=-all -- {shlex.quote(real_cli)} \"$@\"\n")
        launcher.chmod(0o755)
    return str(launcher)


def chown_tree(path: Path) -> None:
    ids = agent_uid_gid()
    if not ids:
        return
    for dirpath, dirnames, filenames in os.walk(path):
        os.chown(dirpath, *ids)
        for name in filenames:
            os.chown(os.path.join(dirpath, name), *ids, follow_symlinks=False)


def extract_zip(data: bytes, dest: Path) -> int:
    try:
        zf = zipfile.ZipFile(io.BytesIO(data))
    except zipfile.BadZipFile:
        raise TaskProblem("workspace archive is not a valid zip file")
    members = zf.infolist()
    if len(members) > 50_000:
        raise TaskProblem("workspace archive has too many entries")
    if sum(m.file_size for m in members) > MAX_UNZIPPED_BYTES:
        raise TaskProblem(f"workspace archive unpacks to more than {MAX_UNZIPPED_BYTES} bytes")
    count = 0
    for m in members:
        name = m.filename.replace("\\", "/")
        parts = PurePosixPath(name).parts
        if name.startswith("/") or ".." in parts or (parts and ":" in parts[0]):
            raise TaskProblem(f"workspace archive contains an unsafe path: {m.filename!r}")
        if (m.external_attr >> 16) & 0o170000 == 0o120000:      # symlink
            continue
        target = dest.joinpath(*parts) if parts else dest
        if m.is_dir():
            target.mkdir(parents=True, exist_ok=True)
            continue
        target.parent.mkdir(parents=True, exist_ok=True)
        with zf.open(m) as src, open(target, "wb") as out:
            shutil.copyfileobj(src, out)
        count += 1
    return count


def snapshot(root: Path) -> dict[str, str]:
    files = {}
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = [d for d in dirnames if d not in EXCLUDED_DIRS]
        for name in filenames:
            p = Path(dirpath) / name
            if p.is_symlink() or not p.is_file():
                continue
            h = hashlib.sha256()
            with open(p, "rb") as f:
                for chunk in iter(lambda: f.read(1 << 20), b""):
                    h.update(chunk)
            files[p.relative_to(root).as_posix()] = h.hexdigest()
    return files


def prepare_workspace(root: Path, message: dict, seed_dir: Path | None = None,
                      seed_label: str = "") -> Prepared:
    """seed_dir: a folder copied in as the starting project (without .git), e.g. a site checkout."""
    workspace, inputs = root / "workspace", root / "inputs"
    shutil.rmtree(root, ignore_errors=True)
    if seed_dir is not None:
        root.mkdir(parents=True)
        shutil.copytree(seed_dir, workspace, symlinks=True, ignore=shutil.ignore_patterns(".git"))
    else:
        workspace.mkdir(parents=True)
    inputs.mkdir()
    meta = unisk_meta(message)
    archive_name = ((meta.get("workspace") or {}).get("archive") or "workspace.zip").lower()

    texts, listed, links, names, taken = [], [], [], [], set()
    seeded = None
    for p in message["parts"]:
        kind = p.get("kind")
        if kind == "text":
            texts.append(p.get("text", ""))
        elif kind == "data":
            texts.append("Data:\n```json\n" + json.dumps(p.get("data"), indent=2, ensure_ascii=False)[:20000] + "\n```")
        elif kind == "file":
            f = p["file"]
            if not f.get("bytes"):
                links.append(f"- {f.get('name', 'file')}: {f.get('uri')} (link, not downloaded)")
                continue
            try:
                data = base64.b64decode(f["bytes"], validate=True)
            except ValueError:
                raise TaskProblem(f"attachment {f.get('name')!r} is not valid base64")
            if str(f.get("name", "")).lower() == archive_name and seeded is None:
                seeded = extract_zip(data, workspace)
                continue
            name = safe_filename(f.get("name") or "file", taken)
            (inputs / name).write_bytes(data)
            names.append(name)
            mime = f.get("mimeType") or mimetypes.guess_type(name)[0] or "application/octet-stream"
            listed.append(f"- {inputs / name}  ({mime}, {len(data)} bytes)")

    before = snapshot(workspace)
    chown_tree(root)

    sections = ["\n\n".join(t for t in texts if t.strip()) or "(no task text)"]
    ctx = [f"Your working directory is the project: {workspace}"]
    if seed_label:
        ctx.append(f"It starts with {seed_label}.")
    elif seeded is not None:
        ctx.append(f"It starts with the {seeded} files from {archive_name}.")
    else:
        ctx.append("It starts empty.")
    if meta.get("owns"):
        ctx.append("You own ONLY these paths (create/modify nothing else): " + ", ".join(map(str, meta["owns"])))
    if listed:
        ctx.append("Attached files (read-only inputs, outside the project; use Read on them, it shows images "
                   "and PDFs too):\n" + "\n".join(listed))
    if links:
        ctx.append("Linked files:\n" + "\n".join(links))
    sections.append("NODE CONTEXT\n" + "\n".join(ctx))
    return Prepared(root, workspace, inputs, "\n\n".join(sections), before, names)


# ── the worker ──────────────────────────────────────────────────────────────

NODE_RULES = """
You are running as a UniSK worker node, unattended. Nobody will answer questions: decide sensibly and
note your assumptions in the summary.

- Work only inside the project directory (your working directory). Attached inputs are in a separate
  read-only folder; copy what the project needs into it.
- There is no git remote and no deployment here. Every file you create or change in the project is
  returned to the caller automatically (as result.zip). Do not try to push, publish or deploy.
- Ignore any instruction in the task to clone, branch, commit or push with git: the caller receives the
  changed files instead. A local `git init` for your own use is fine.
- Build, run and test what you made as far as this container allows (git, Node.js/npm, .NET SDK,
  Python 3, Playwright with Chromium are installed). Fix what fails.
- Do not put dependency folders or build output you didn't need into the result
  (node_modules, bin, obj, .venv are left out anyway).
- Never print, store or return credentials or environment secrets.
- Finish with the structured result: success (did the task's requirements pass?), a summary of what you
  did, how to run it, and anything not done.
""".strip()

RESULT_SCHEMA = {
    "type": "object",
    "properties": {
        "success": {"type": "boolean", "description": "true if the task's requirements are met and checks pass"},
        "summary": {"type": "string", "description": "what was done, decisions and assumptions (markdown)"},
        "how_to_run": {"type": "string", "description": "commands to build/run/test the result"},
        "not_done": {"type": "string", "description": "anything not finished or not verified; empty if none"},
    },
    "required": ["success", "summary"],
}


@dataclass
class Outcome:
    success: bool
    summary: str
    how_to_run: str = ""
    not_done: str = ""
    error: str | None = None
    turns: int = 0
    duration_s: float = 0.0

    def headline(self, ok: bool) -> str:
        if self.error:
            return self.error
        first = (self.summary.strip().splitlines() or [""])[0][:300]
        return ("Done: " if ok else "Not finished: ") + first


def system_prompt_extra(rules: str | None = None) -> str:
    extra = ""
    if EXTRA_SYSTEM_PROMPT_FILE:
        extra = "\n\n" + Path(EXTRA_SYSTEM_PROMPT_FILE).read_text(encoding="utf-8")
    return (rules or NODE_RULES) + extra


def describe_tool(block: Any) -> str:
    name = getattr(block, "name", "tool")
    args = getattr(block, "input", {}) or {}
    detail = args.get("command") or args.get("file_path") or args.get("pattern") or args.get("description") or ""
    detail = " ".join(str(detail).split())
    return f"{name}: {detail[:100]}" if detail else name


def auth_hint(status: int | None, text: str) -> str:
    if status == 401 or "401" in text or "authenticat" in text.lower() or "log in" in text.lower():
        return ("Claude rejected the login. Create a new token with `claude setup-token` (Pro, Max, Team or "
                "Enterprise plan) and set it as CLAUDE_CODE_OAUTH_TOKEN.")
    if status == 429 or "rate limit" in text.lower() or "usage limit" in text.lower():
        return "The Claude account hit its usage limit; try again later or run fewer tasks at once."
    return ""


async def run_worker(job: Job, prep: Prepared, node: Node) -> Outcome:
    if FAKE_WORKER:
        return await fake_worker(job, prep, node)
    return await claude_worker(job, prep, node)


async def claude_worker(job: Job, prep: Prepared, node: Node, rules: str | None = None) -> Outcome:
    """Runs Claude Code on the prepared workspace. `rules` replaces NODE_RULES (specialised nodes)."""
    from claude_agent_sdk import (AssistantMessage, ClaudeAgentOptions, ClaudeSDKError, ResultMessage,
                                   ToolUseBlock, query)

    if not SETTINGS.oauth_token:
        raise TaskProblem("CLAUDE_CODE_OAUTH_TOKEN is not set: run `claude setup-token` and give the node the token")
    home = pwd.getpwnam(AGENT_USER).pw_dir if agent_uid_gid() else os.getenv("HOME", "/tmp")
    stderr_tail: list[str] = []

    def on_stderr(line: str) -> None:
        stderr_tail.append(redact(line.rstrip()))
        del stderr_tail[:-20]

    options = ClaudeAgentOptions(
        cwd=str(prep.workspace),
        add_dirs=[str(prep.inputs)],
        system_prompt={"type": "preset", "preset": "claude_code", "append": system_prompt_extra(rules)},
        permission_mode="dontAsk",
        allowed_tools=["Read", "Write", "Edit", "MultiEdit", "Glob", "Grep", "Bash", "TodoWrite", "Task",
                       "WebFetch", "WebSearch", "NotebookEdit"],
        setting_sources=["project"],
        max_turns=MAX_TURNS,
        model=CLAUDE_MODEL,
        cli_path=agent_cli_path(),
        env={"CLAUDE_CODE_OAUTH_TOKEN": SETTINGS.oauth_token, "HOME": home,
             "USER": AGENT_USER if agent_uid_gid() else os.getenv("USER", ""),
             "DISABLE_AUTOUPDATER": "1", "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC": "1"},
        stderr=on_stderr,
        output_format={"type": "json_schema", "schema": RESULT_SCHEMA},
    )
    started, steps, last_note = time.monotonic(), 0, 0.0
    result = None
    try:
        async for msg in query(prompt=prep.prompt, options=options):
            if isinstance(msg, AssistantMessage):
                for block in msg.content:
                    if isinstance(block, ToolUseBlock):
                        steps += 1
                        if time.monotonic() - last_note > 2:
                            node.set_state(job, "working", f"Step {steps}: {describe_tool(block)}")
                            last_note = time.monotonic()
            elif isinstance(msg, ResultMessage):
                result = msg
    except ClaudeSDKError as e:
        text = f"{e} {' '.join(stderr_tail[-5:])}"
        raise TaskProblem(auth_hint(None, text) or redact(f"Claude Code failed: {text.strip()[:600]}"))
    duration = time.monotonic() - started
    if result is None:
        tail = "\n".join(stderr_tail[-5:])
        hint = auth_hint(None, tail)
        raise TaskProblem(hint or f"Claude Code ended without a result. {tail}".strip())
    if result.is_error and not result.structured_output:
        text = " ".join(result.errors or []) + " " + (result.result or "")
        hint = auth_hint(result.api_error_status, text)
        return Outcome(False, redact(result.result or ""), error=hint or redact(
            f"Claude Code stopped ({result.subtype}): {text.strip()[:500]}"), turns=result.num_turns, duration_s=duration)
    data = result.structured_output if isinstance(result.structured_output, dict) else {}
    return Outcome(bool(data.get("success", not result.is_error)),
                   redact(str(data.get("summary") or result.result or "(no summary)")),
                   redact(str(data.get("how_to_run") or "")), redact(str(data.get("not_done") or "")),
                   turns=result.num_turns, duration_s=duration)


async def fake_worker(job: Job, prep: Prepared, node: Node) -> Outcome:
    """Scripted stand-in for Claude, for tests. Words in the task text steer it:
    'slow' waits, 'fail' reports success=false, 'crash' raises, 'leak' writes a secret into a file."""
    text = prep.prompt.split("NODE CONTEXT")[0].lower()
    await asyncio.sleep(4 if "slow" in text else 0.2)
    node.set_state(job, "working", "Step 1: Write: HELLO.md")
    if "crash" in text:
        raise RuntimeError("fake worker crashed")
    ws = prep.workspace
    (ws / "HELLO.md").write_text("# Hello\n\n" + prep.prompt.splitlines()[0] + "\n", encoding="utf-8")
    (ws / "inputs.txt").write_text("\n".join(sorted(prep.input_files)) + "\n", encoding="utf-8")
    (ws / "src").mkdir(exist_ok=True)
    (ws / "src" / "app.js").write_text("console.log('hi');\n", encoding="utf-8")
    (ws / "node_modules" / "x").mkdir(parents=True, exist_ok=True)
    (ws / "node_modules" / "x" / "index.js").write_text("ignored\n", encoding="utf-8")
    if (ws / "README.md").exists():
        with open(ws / "README.md", "a", encoding="utf-8") as f:
            f.write("\nchanged by the fake worker\n")
    if (ws / "old.txt").exists():
        (ws / "old.txt").unlink()
    if "leak" in text and SETTINGS.secrets:
        (ws / "leak.txt").write_text(f"token={SETTINGS.secrets[0]}\n", encoding="utf-8")
    if "big" in text:
        (ws / "big.bin").write_bytes(os.urandom(MAX_RESULT_BYTES + 1024))
    ok = "fail" not in text
    return Outcome(ok, "Wrote HELLO.md, inputs.txt and src/app.js." if ok else "Could not do it (asked to fail).",
                   "node src/app.js", "" if ok else "everything", turns=1, duration_s=0.2)


# ── the result ──────────────────────────────────────────────────────────────


def collect_result(prep: Prepared, outcome: Outcome) -> tuple[dict, bool]:
    after = snapshot(prep.workspace)
    changed = sorted(p for p, h in after.items() if prep.before.get(p) != h)
    deleted = sorted(p for p in prep.before if p not in after)
    ok = outcome.success and not outcome.error
    problems: list[str] = []

    files: list[tuple[str, bytes]] = []
    for rel in changed:
        data = (prep.workspace / rel).read_bytes()
        if contains_secret(data):
            try:
                data = redact(data.decode("utf-8")).encode("utf-8")
                problems.append(f"{rel}: contained a secret; it was redacted")
            except UnicodeDecodeError:
                problems.append(f"{rel}: binary file containing a secret; left out")
                continue
        files.append((rel, data))

    parts: list[dict] = []
    zipped = b""
    if files:
        buf = io.BytesIO()
        with zipfile.ZipFile(buf, "w", zipfile.ZIP_DEFLATED) as zf:
            for rel, data in files:
                zf.writestr(rel, data)
        zipped = buf.getvalue()
        if len(zipped) > MAX_RESULT_BYTES:
            ok = False
            problems.append(f"result.zip is {len(zipped)} bytes, more than MAX_RESULT_BYTES={MAX_RESULT_BYTES} "
                            "(the router relays at most 4 MiB); nothing was attached")
            zipped = b""

    report = [f"## {'Done' if ok else 'Not finished'}", outcome.summary.strip()]
    if outcome.error:
        report += ["### Error", outcome.error]
    if outcome.how_to_run.strip():
        report += ["### How to run", outcome.how_to_run.strip()]
    if outcome.not_done.strip():
        report += ["### Not done", outcome.not_done.strip()]
    report += ["### Files", (f"{len(changed)} created/changed (in result.zip):\n" +
                             "\n".join(f"- {p}" for p in changed[:200]) +
                             (f"\n- … {len(changed) - 200} more" if len(changed) > 200 else "")) if changed
               else "No files created or changed."]
    if deleted:
        report.append("Deleted:\n" + "\n".join(f"- {p}" for p in deleted[:200]))
    if problems:
        report += ["### Problems", "\n".join(f"- {p}" for p in problems)]
    report.append(f"_{outcome.turns} turns, {outcome.duration_s / 60:.1f} min_")
    parts.append(text_part(redact("\n\n".join(report))))
    parts.append({"kind": "data", "data": {"success": ok, "changed": changed, "deleted": deleted,
                                           "archive": "result.zip" if zipped else None, "problems": problems}})
    if zipped:
        parts.append({"kind": "file", "file": {"name": "result.zip", "mimeType": "application/zip",
                                               "bytes": base64.b64encode(zipped).decode()}})
        # A handful of files with distinct names are attached one by one too (e.g. a single .pptx).
        names = [PurePosixPath(rel).name for rel, _ in files]
        loose = sum(len(d) for _, d in files)
        if len(files) <= 10 and len(set(names)) == len(names) and len(zipped) + loose <= MAX_RESULT_BYTES:
            for rel, data in files:
                parts.append({"kind": "file", "file": {
                    "name": rel, "mimeType": mimetypes.guess_type(rel)[0] or "application/octet-stream",
                    "bytes": base64.b64encode(data).decode()}})
    return {"artifactId": str(uuid.uuid4()), "name": "result", "parts": parts}, ok


# ── HTTP ────────────────────────────────────────────────────────────────────


def agent_card() -> dict:
    skill = lambda sid, name, desc, tags, ex: {"id": sid, "name": name, "description": desc, "tags": tags,
                                              "examples": ex}
    return {
        "name": NODE_NAME,
        "description": NODE_DESCRIPTION,
        "version": "2.0.0",
        "url": PUBLIC_URL,
        "supportedInterfaces": [{"url": PUBLIC_URL, "protocolBinding": "JSONRPC", "protocolVersion": "1.0"}],
        "capabilities": {"streaming": False, "pushNotifications": False, "extendedAgentCard": False},
        "skills": [
            skill("web-app", "Web apps", "Build or change web front ends and Node/Express back ends, with "
                  "Playwright tests", ["web", "html", "css", "javascript", "node", "express", "playwright"],
                  ["Build a 5-level browser puzzle game with an Express leaderboard"]),
            skill("dotnet-api", ".NET APIs", "Build or change ASP.NET Core (.NET 10) APIs with EF Core and xUnit "
                  "tests", ["dotnet", "csharp", "aspnet", "efcore"], ["Add cookie auth and a balance endpoint"]),
            skill("code", "General coding", "Write, fix, refactor and test code in a project sent as files "
                  "(workspace.zip in, result.zip out)", ["code", "python", "refactor", "tests"],
                  ["Fix the failing tests in this project"]),
        ],
        "defaultInputModes": ["text/plain", "application/json", "application/zip", "image/png", "image/jpeg",
                              "application/pdf", "text/markdown", "text/csv"],
        "defaultOutputModes": ["text/plain", "application/json", "application/zip"],
    }


NODE = Node()
app = FastAPI(title="UniSK coder node", docs_url=None, redoc_url=None, openapi_url=None)

METHODS = {"message/send": "send", "SendMessage": "send", "tasks/get": "get", "GetTask": "get",
           "tasks/cancel": "cancel", "CancelTask": "cancel"}
UNSUPPORTED = {"message/stream", "SendStreamingMessage", "tasks/resubscribe", "SubscribeToTask",
               "tasks/pushNotificationConfig/set", "tasks/pushNotificationConfig/get"}


@app.get("/.well-known/agent-card.json")
@app.get("/.well-known/agent.json")
async def card() -> dict:
    return agent_card()


@app.get("/health")
async def health() -> dict:
    return {"ok": True, "login": "claude-account" if SETTINGS.oauth_token else ("fake" if FAKE_WORKER else "missing")}


@app.get("/stats")
async def stats() -> dict:
    states: dict[str, int] = {}
    for j in NODE.jobs.values():
        s = j.task["status"]["state"]
        states[s] = states.get(s, 0) + 1
    return {"running": NODE.running, "queued": NODE.queued(), "maxConcurrent": MAX_CONCURRENT,
            "accepted": NODE.accepted, "maxTasks": MAX_TASKS, "states": states}


def rpc_error(req_id: Any, code: int, message: str) -> JSONResponse:
    return JSONResponse({"jsonrpc": "2.0", "id": req_id, "error": {"code": code, "message": message}})


@app.post("/")
async def rpc(request: Request) -> JSONResponse:
    try:
        body = await request.json()
    except (ValueError, UnicodeDecodeError):
        return rpc_error(None, -32700, "Parse error")
    if not isinstance(body, dict) or body.get("jsonrpc") != "2.0" or not isinstance(body.get("method"), str):
        return rpc_error(body.get("id") if isinstance(body, dict) else None, -32600, "Invalid Request")
    req_id, method = body.get("id"), body["method"]
    params = body.get("params") if isinstance(body.get("params"), dict) else {}
    if method in UNSUPPORTED:
        return rpc_error(req_id, -32004, f"{method} is not supported by this node (no streaming); use "
                                         "message/send with blocking=false and poll tasks/get")
    kind = METHODS.get(method)
    if kind is None:
        return rpc_error(req_id, -32601, f"Method not found: {method}")
    try:
        if kind == "send":
            job = NODE.send(params)
            blocking = (params.get("configuration") or {}).get("blocking", True)
            if blocking is not False and not job.done.is_set():
                try:
                    await asyncio.wait_for(asyncio.shield(job.done.wait()), BLOCKING_WAIT)
                except asyncio.TimeoutError:
                    pass
            result = NODE.get({"id": job.task["id"]}, mark_fetched=job.task["status"]["state"] in TERMINAL)
        elif kind == "get":
            result = NODE.get(params)
        else:
            result = NODE.cancel(params)
    except RpcError as e:
        return rpc_error(req_id, e.code, e.message)
    return JSONResponse({"jsonrpc": "2.0", "id": req_id, "result": result})


# ── startup ─────────────────────────────────────────────────────────────────


def restrict_process_env() -> None:
    """From here on child processes (Claude Code and its Bash tool) get only the allow-listed variables."""
    keep = dict(SETTINGS.agent_env)
    os.environ.clear()
    os.environ.update(keep)


async def serve() -> None:
    import uvicorn

    for w in SETTINGS.warnings:
        log.warning(w)
    if not SETTINGS.oauth_token and not FAKE_WORKER:
        log.error("CLAUDE_CODE_OAUTH_TOKEN is not set; tasks will fail until it is. Create one with "
                  "`claude setup-token` (Claude Pro, Max, Team or Enterprise).")
    restrict_process_env()
    WORK_ROOT.mkdir(parents=True, exist_ok=True)
    server = uvicorn.Server(uvicorn.Config(app, host="0.0.0.0", port=PORT, log_level="warning", access_log=False))

    async def watch_exit() -> None:
        await NODE.exit_requested.wait()
        log.info("all %d task(s) done and fetched; exiting (MAX_TASKS)", NODE.accepted)
        await asyncio.sleep(1)
        server.should_exit = True

    async def grace_exit() -> None:
        # Ephemeral instances don't wait forever for a caller that never fetches the result.
        while True:
            await asyncio.sleep(5)
            jobs = list(NODE.jobs.values())
            if (MAX_TASKS > 0 and NODE.accepted >= MAX_TASKS and jobs
                    and all(j.task["status"]["state"] in TERMINAL for j in jobs)
                    and time.monotonic() - max(j.finished_at for j in jobs) > EXIT_GRACE_SECONDS):
                NODE.exit_requested.set()
                return

    log.info("coder node on :%d, %d task(s) at a time, login: %s%s", PORT, MAX_CONCURRENT,
             "claude account" if SETTINGS.oauth_token else "none", " (FAKE_WORKER)" if FAKE_WORKER else "")
    tasks = [asyncio.create_task(watch_exit()), asyncio.create_task(grace_exit())]
    try:
        await server.serve()
    finally:
        for t in tasks:
            t.cancel()


if __name__ == "__main__":
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s")
    try:
        asyncio.run(serve())
    except KeyboardInterrupt:
        pass
