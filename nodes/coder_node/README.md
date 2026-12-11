# Coder node (Claude Code, Claude account)

A UniSK worker that does coding tasks with [Claude Code](https://code.claude.com/docs), signed in with
**your Claude account** (no API key). It's a small A2A server (`node.py`) wrapped with
`node_builder/unisk-wrap.sh`, so the router sees an ordinary UniSK node with the capabilities
`code,web,dotnet,node` and workspace mode `files`.

```
router ──A2A──► unisk-wrapper :9000 ──► node.py :8000 ──► Claude Code (as user "agent", one per task)
                (registration, tokens)   (tasks, files)     .NET 10 SDK, Node 22, Python 3, Playwright
```

The DevNode (`nodes/dev_node`) builds on this same server through its hooks (`check`, `prepare`, `work`,
`finish`).

It meets `coder-node-requirements.md` from the demo pack except git (we don't use git; a deployment node
delivers the code):

| Requirement | How |
|---|---|
| Answer at once, work in the background | `message/send` with `configuration.blocking: false` returns the Task (`submitted`) immediately; poll `tasks/get`. With `blocking` true/absent it waits up to 50 s (router timeout is 60 s). |
| Results in the task's artifacts | One artifact: a markdown report, a data part `{success, changed, deleted, archive, problems}` and `result.zip`. |
| Read file attachments, look at images | Every `FilePart` is saved to the task's `inputs/` folder and listed in the prompt; Claude's Read tool shows text, images and PDFs. |
| Toolchains | .NET 10 SDK, Node.js 22 + npm, Python 3, Playwright with Chromium, git (local only), build-essential. |
| SQL Server | `--profile mssql` in `docker-compose.coder.yml`; the agent sees `MSSQL_HOST`, `MSSQL_PORT`, `MSSQL_SA_PASSWORD`. |
| Several tasks at once | `MAX_CONCURRENT_TASKS` per container (default 2) and three replicas `coder-1..3`. More tasks wait in `submitted` with a "Queued behind N" note. |
| Registered with capabilities + AgentCard | `build.sh` wraps with `--capabilities code,web,dotnet,node --workspace-modes files`; the card has web/.NET/general skills. |

## Files in, files out

There's no repository. A task brings its files and gets the changed ones back:

- **In:** attach the current project as **`workspace.zip`** (or name the archive in
  `metadata.unisk.workspace.archive`). It's unpacked as Claude's working directory. Every other attachment
  (spec.md, screenshots, PDFs, CSVs) goes to a separate `inputs/` folder.
- **Out:** `result.zip` holds every file the task **created or changed**, with paths relative to the
  project. Deleted files are listed in the data part. `node_modules`, `bin`, `obj`, `.venv`, `.git` and
  test reports are left out. If there are at most 10 files with different names, they're also attached one
  by one (handy for a single `.pptx`).
- To continue on a project: unpack the previous result over the project and send it as `workspace.zip`
  again. Parallel tasks that own different paths can be overlaid in any order, which is how a deployment
  node can combine them.
- `metadata.unisk.workspace.mode` must be `files` (or absent). Tasks in `git` mode are **rejected** with an
  explanation, so they don't run half-way and push nowhere.
- The router relays at most 4 MiB per answer, so `result.zip` is capped at 3 MiB (`MAX_RESULT_BYTES`). A
  bigger result fails with a clear message.

## Signing in with your Claude account

Claude Code can't open a browser inside a container, so you create a long-lived token once on a machine
with a browser:

```bash
claude setup-token          # opens the browser, then prints the token (it isn't saved anywhere)
```

Copy the printed token from the screen; don't capture it with `$(...)`, because the command prints its UI
to the same output. Put it in `.env` as `CLAUDE_CODE_OAUTH_TOKEN=sk-ant-oat01-...`. Notes:

- It needs a **Pro, Max, Team or Enterprise** plan, lasts a year and is limited to inference.
- It's tied to **your** subscription: every task on every coder node uses your plan's usage limits. Six
  parallel sessions use them up a lot faster than one person does. If you hit the limit, tasks fail with
  "usage limit"; lower `CODER_MAX_CONCURRENT_TASKS` or the number of replicas.
- API keys are **not** used: `ANTHROPIC_API_KEY` / `ANTHROPIC_AUTH_TOKEN` are ignored (with a warning) and
  removed from Claude's environment, because Claude Code would prefer them over the account.
- A rejected token ends the task as failed with "Claude rejected the login. Create a new token with
  `claude setup-token`...". `GET /health` (port 8000 inside the container) shows `"login": "claude-account"`
  or `"missing"`.

## Run it

```bash
python scripts/make_env.py                  # new setups: .env with secrets + an empty CLAUDE_CODE_OAUTH_TOKEN=
nodes/coder_node/build.sh                   # uniskv2/coder-node:dev (~4 GB with Chromium; INSTALL_PLAYWRIGHT=0 skips it)
docker compose -f docker-compose.v2.yml -f docker-compose.coder.yml up -d
docker compose -f docker-compose.v2.yml --profile test run --rm tests \
    python get_token.py --grant admin coder-1 coder-2 coder-3          # new nodes start with no permissions
```

Then, for the demo pack: `python fire.py ... --node code=coder-1,coder-2,coder-3`. Its file-mode tasks
(`mode: files` in the task front matter) work as they are. Its git-mode tasks are refused by this node
until the deployment node handles git.

Without Docker (development):

```bash
cd nodes/coder_node && pip install -r requirements-dev.txt
CLAUDE_CODE_OAUTH_TOKEN=... AGENT_USER= WORK_ROOT=/tmp/coder-work python node.py
```

## Settings

| Variable | Default | Meaning |
|---|---|---|
| `CLAUDE_CODE_OAUTH_TOKEN` | — | Token from `claude setup-token` (required for real tasks) |
| `MAX_CONCURRENT_TASKS` | `2` | Claude Code sessions at the same time in this container |
| `TASK_TIMEOUT_SECONDS` | `2700` | A task is failed after this long |
| `MAX_TURNS` | `250` | Claude Code turn limit per task |
| `CLAUDE_MODEL` | Claude Code's default | e.g. `opus`, `sonnet` |
| `AGENT_ENV_PASSTHROUGH` | — | Comma-separated variables Claude's tools may see (values are redacted from answers) |
| `EXTRA_SYSTEM_PROMPT_FILE` | — | Text appended to the node rules (specialised nodes, e.g. a Roblox node later) |
| `MAX_RESULT_BYTES` | `3145728` | Upper bound for `result.zip` |
| `MAX_TASKS` | `0` | > 0: take this many tasks, refuse more, exit once all are done and fetched (or after `EXIT_GRACE_SECONDS`, default 600). For task-scoped instances; see the autoscaling design. |
| `KEEP_TASKS` | `100` | Finished tasks kept for `tasks/get` |
| `KEEP_WORKDIRS` | `0` | `1` keeps `/work/<task>` after the task (debugging) |
| `FAKE_WORKER` | `0` | `1` = scripted worker, no Claude (tests) |

`GET /stats` gives `{running, queued, maxConcurrent, accepted, maxTasks, states}`.

## Safety

- Claude Code runs as the unprivileged user `agent` (dropped with `setpriv`, including root's groups),
  one work folder per task under `/work`, deleted when the task ends.
- At startup the server cuts its environment down to an allow-list (PATH, proxy/CA, toolchain variables
  and `AGENT_ENV_PASSTHROUGH`). The wrapper's `REGISTRATION_TOKEN` and any API keys never reach Claude's
  tools. The OAuth token has to be in Claude Code's own environment; Claude is told never to output it.
- Every answer and every returned text file is scanned for the token, the registration token and the
  passthrough values. They're replaced by `[redacted]`, and a binary file that contains one is left out.
- Attachment names are reduced to plain file names; `workspace.zip` entries with absolute paths or `..`
  are refused, symlinks are skipped, and unpacked size is capped (`MAX_UNZIPPED_BYTES`, 500 MB).

## Tests

```bash
cd nodes/coder_node && pytest -q test_node.py            # 22 tests, scripted worker
# whole stack (router + wrapped coders, scripted worker):
CODER_FAKE_WORKER=1 docker compose -f docker-compose.v2.yml -f docker-compose.coder.yml up -d
docker compose -f docker-compose.v2.yml -f docker-compose.coder.yml --profile test run --rm tests pytest -q test_coder_node.py
```

CI runs both (job "Coder node"). A real Claude run needs your token, so CI doesn't do it.
