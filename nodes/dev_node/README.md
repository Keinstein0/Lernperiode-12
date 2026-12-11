# DevNode (live site on GitHub Pages)

A UniSK worker that **changes a website from a prompt and deploys it live**. Built for the class demo:
everyone scans a QR code, sees a "waiting for UniSK" page on their phone, we send one prompt, and a
minute or two later their phones reload into the new site.

```
prompt ─► router ─► unisk-wrapper ─► dev_node.py ─► Claude Code edits a copy of the site (as user "agent", no token)
                                         │
                                         ├─ copies the changes into its clone of branch unisk-live
                                         ├─ commit + push with GH_TOKEN
                                         └─ waits until GitHub Pages serves the new version.json, screenshot
phones: unisk-live.js polls version.json every 3 s and reloads when it changes
```

It reuses the coder node's server (`nodes/coder_node/node.py`: A2A, Claude account login, queue, secret
handling) and adds the site, git and deploy parts in `dev_node.py`. Capabilities: `deploy,web,site`.

**Static sites only.** GitHub Pages serves files, it can't run a backend. If a prompt asks for something
backend-like (a guestbook, a leaderboard, logins), Claude builds it in the browser with `localStorage` and
says so in its summary.

## Setup (once)

1. **GitHub token.** The repo owner (HerrDextro for `HerrDextro/UniSK-tests`: a fine-grained token can only
   reach repos of its own owner) creates it at <https://github.com/settings/personal-access-tokens/new>:
   - Repository access: *Only select repositories* → `UniSK-tests`
   - Permissions: **Contents: Read and write**, **Pages: Read and write** (Metadata: read is added automatically)
   - Expiration: past the presentation date (e.g. 30 days)

   Put it in `.env` as `GH_TOKEN=github_pat_...`. It stays there (persistent); only the node's own git and
   GitHub API calls use it, Claude never sees it.
2. **Claude token:** `claude setup-token`, then `CLAUDE_CODE_OAUTH_TOKEN=...` in `.env` (see the coder node README).
3. **Build and start:**
   ```bash
   nodes/dev_node/build.sh
   docker compose -f docker-compose.v2.yml -f docker-compose.devnode.yml up -d
   docker compose -f docker-compose.v2.yml --profile test run --rm tests python get_token.py --grant admin dev-node
   ```
4. **Bootstrap the site:**
   ```bash
   docker compose -f docker-compose.v2.yml -f docker-compose.devnode.yml exec dev-node \
       /opt/dev-node/bin/python /app/dev_node.py bootstrap
   ```
   This creates the branch `unisk-live` with the waiting page and points GitHub Pages at it
   (*Deploy from a branch*, `unisk-live`, `/ (root)`). **It replaces what Pages serves today** (currently
   the `demo-pages` branch) at the same URL. If the API call isn't allowed, it prints the settings link to
   set it by hand.
5. **QR code** for `https://herrdextro.github.io/UniSK-tests/` (the URL doesn't change between versions).

## The demo

```bash
# before the talk: waiting page back (after rehearsals)
docker compose -f docker-compose.v2.yml --profile test run --rm tests python send_prompt.py dev-node --reset

# live, on the projector
docker compose -f docker-compose.v2.yml --profile test run --rm tests \
    python send_prompt.py dev-node "Turn this page into a 5-question quiz about our class, with a scoreboard"
```

`send_prompt.py` prints each step as it happens (Claude's tool steps, "Pushing to GitHub", "waiting until
GitHub Pages serves it", "Live"). It ends with the report: the URL, the commit, seconds to live, and the
files changed. The task's artifact also carries a phone-sized screenshot of the live page. You can send the
same prompt from the UniSK frontend or any MCP client (`send_task` to `dev-node`), or let the router pick
it: `get_nodes(query=..., capability_filter="deploy")`.

Timing: Claude usually needs 1–4 min for a page, GitHub Pages about 30–90 s after the push. Phones
reload within 3 s of the new version being live. GitHub documents a soft limit of 10 Pages builds per hour
for branch deployments, so keep the number of rehearsal runs right before the talk low.

Other commands (in the container, `python /app/dev_node.py ...`): `reset` (same as `--reset` above),
`status` (repo, branch, Pages URL, live version).

## How it stays safe

- Claude works on a **copy** of the site without `.git` and without the token. The node copies back
  only regular files: nothing under `.git/` or `.github/` (no workflows), no symlinks, no file containing
  a secret (the GitHub or Claude token), nothing over 20 MB.
- git runs with hooks and fsmonitor switched off and the token only in that one process's environment
  (`http.extraHeader`), never in a URL or in `.git/config`.
- It only works on `DEPLOY_REPO` / `DEPLOY_BRANCH` and refuses tasks that name another repo. `main` is
  never touched.
- Nothing is deployed when Claude reports the change as unfinished: the live site stays as it was.
- One deploy at a time. If someone else pushes to the branch meanwhile, the change is applied on top
  and pushed again.

## Settings

| Variable | Default | Meaning |
|---|---|---|
| `GH_TOKEN` | — | Fine-grained token (see Setup) |
| `CLAUDE_CODE_OAUTH_TOKEN` | — | From `claude setup-token` |
| `DEPLOY_REPO` | `HerrDextro/UniSK-tests` | Repo that GitHub Pages serves |
| `DEPLOY_BRANCH` | `unisk-live` | Branch the node owns and Pages publishes |
| `PAGES_URL` | `https://<owner>.github.io/<repo>/` | Where the live site is |
| `DEPLOY_TIMEOUT_SECONDS` | `300` | How long to wait for Pages after a push |
| `SCREENSHOT` | `1` | Phone-sized screenshot of the live page in the answer |
| `TASK_TIMEOUT_SECONDS` | `900` (compose) | Limit for Claude's part |
| Coder node settings | | `CLAUDE_MODEL`, `MAX_TURNS`, `FAKE_WORKER`, ... work the same |

## Tests

```bash
cd nodes/dev_node && pytest -q test_dev_node.py    # 18 tests: local bare repo as GitHub, fake Pages server
```

The stack test (`integration_tests/test_dev_node.py`) checks registration, discovery by `deploy` and
the refusal of other repos; it never deploys. A real push and Pages build need your token.
