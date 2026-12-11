# UniSKv2 stack: router + auth node + mock A2A nodes

```
 client (MCP)                    ┌───────────── compose network ─────────────────┐
 Postman / frontend ──────────►  │  router :8080 ──► auth-node :8080             │
 127.0.0.1:8080/mcp              │    │  (Bearer router key, camelCase JSON)    │
                                 │    ├──► mock-coder  :9000   A2A JSON-RPC     │
                                 │    └──► mock-writer :9000   (ES256 JWT)      │
                                 │  tests (profile "test")                       │
                                 └───────────────────────────────────────────────┘
```

| Service | Code | What it is |
|---|---|---|
| `router` | [`newrouter/`](newrouter) | The MCP server for clients and the A2A proxy to nodes. Built from [`newrouter/Dockerfile`](newrouter/Dockerfile) |
| `auth-node` | [`auth_node/`](auth_node) | Identities, tokens and permissions. Speaks the router's contract |
| `auth-bootstrap` | same image | One-shot step that creates the first admin and puts its secret in the `admin-secret` volume |
| `mock-coder`, `mock-writer` | [`mock-a2a-node/`](mock-a2a-node) | Simulated worker nodes with different agent cards. A test double for the router; real agents go behind [`node_wrapper/`](node_wrapper) |
| `tests` | [`integration_tests/`](integration_tests) | Interaction tests; only runs when asked for |

Only the router is published, on `127.0.0.1:8080`.

## Run it

```powershell
python scripts/make_env.py                                   # once: writes .env with random secrets
docker compose -f docker-compose.v2.yml up --build -d
docker compose -f docker-compose.v2.yml --profile test run --rm tests
```

To stop everything: `docker compose -f docker-compose.v2.yml down`. Add `-v` to also wipe all data.

`.env` holds the stack's secrets and is gitignored:
- `AUTH_ROUTER_KEY`: router → auth node
- `ROUTER_REGISTRATION_TOKEN`: lets nodes register
- `MSSQL_SA_PASSWORD`, `CLAUDE_CODE_OAUTH_TOKEN`, `GH_TOKEN`: only for the coder nodes and the DevNode
  (below); older `.env` files can just get these lines added

The router makes its own ES256 signing key on first start and keeps it in the
`router-data` volume. Nodes check its tokens against `/.well-known/jwks.json`.

After changing `.env`, run `down -v`, because the existing tokens and identities no longer match.

**Upgrading a stack created before the router ran as non-root:** its `router-data` volume still
holds root-owned files. Hand them to the router's user once (or start fresh with `down -v`):

```powershell
docker compose -f docker-compose.v2.yml stop router
docker compose -f docker-compose.v2.yml run --rm --no-deps --user root --entrypoint chown router -R app:app /data
docker compose -f docker-compose.v2.yml start router
```

**Calling the router yourself:** it has no login route yet, so get a token with
`docker compose -f docker-compose.v2.yml --profile test run --rm tests python get_token.py`.
More options are in [`integration_tests/README.md`](integration_tests/README.md).

## Real coder nodes

`docker-compose.coder.yml` adds three coder nodes (`coder-1..3`, Claude Code signed in with a Claude
account, files in / changed files out) and, with `--profile mssql`, a SQL Server:

```powershell
nodes/coder_node/build.sh                                     # once (bash): builds and wraps the image
claude setup-token                                            # once: put the token in .env as CLAUDE_CODE_OAUTH_TOKEN
docker compose -f docker-compose.v2.yml -f docker-compose.coder.yml up -d
docker compose -f docker-compose.v2.yml --profile test run --rm tests python get_token.py --grant admin coder-1 coder-2 coder-3
```

Details, settings and the files-in/files-out contract: [`nodes/coder_node/README.md`](nodes/coder_node/README.md).

`docker-compose.devnode.yml` adds the **DevNode**: it changes the live demo website from a prompt and
deploys it to GitHub Pages (branch `unisk-live` of `HerrDextro/UniSK-tests`). It needs `GH_TOKEN`
(fine-grained, that repo only) in `.env`. Setup, the demo runbook and `send_prompt.py`:
[`nodes/dev_node/README.md`](nodes/dev_node/README.md).

## Router security settings

Settings under `Registry:` / `RouterAuth:` / `A2A:` / `Mcp:` in `newrouter/appsettings.json`, or as environment
variables (`Registry__AllowLoopbackHosts=true`).

| Setting | Default | What it does |
|---|---|---|
| `AuthNode:ServiceToken` | **required** | The router's key for the auth node (the auth node's `AUTH_ROUTER_KEY`). The router refuses to start without it |
| `RouterAuth:RegistrationToken` | **required** | Nodes send it as `X-Registration-Token` to register (compared in constant time). The router refuses to start without it |
| `RouterAuth:AllowOpenRegistration` | `false` | Run without a registration token, letting anyone register nodes. Only on purpose |

`newrouter/appsettings.json` holds no secrets. The public development values
(`dev-router-service-token`, `dev-registration-token`) live in `appsettings.Development.json`,
which only loads with `ASPNETCORE_ENVIRONMENT=Development`; outside Development the router
refuses to start with them. `newrouter/docker-compose.yml` reads both from `newrouter/.env`
(gitignored): `AUTH_ROUTER_KEY` and `ROUTER_REGISTRATION_TOKEN`.
| `Registry:AllowLoopbackHosts` | `false` | Node `hostUrl`s may not point at loopback (`127.0.0.0/8`, `::1`, `localhost`). Turn on for local development without Docker |
| `Registry:AllowedHostSchemes` | `http,https` | Allowed `hostUrl` schemes |
| `Registry:MaxRegistrationBytes` | `262144` (256 KiB) | Largest registration (agent card and all); bigger ones get `413` |
| `Mcp:AllowedOrigins` | *(none)* | Comma-separated origins allowed to call `/mcp` from a browser (e.g. the frontend, `https://unisk.example`). A request with any other `Origin` header gets `403`; requests without one (CLI tools, Postman, services) are unaffected |
| `A2A:TimeoutSeconds` | `60` | How long the router waits for a node's answer |
| `A2A:MaxResponseBytes` | `4194304` (4 MiB) | Largest node answer the router accepts; bigger ones fail the call |

Task calls (`send_task`, `get_task`, `cancel_task`, …) to a node that is `Offline` or hasn't
heartbeated within `Registry:HeartbeatTimeoutSeconds` fail at once, without calling it.

A node's `hostUrl` is checked at registration (`400` if refused) and again when the router
connects, on the resolved address. Link-local (incl. cloud metadata `169.254.169.254`),
unspecified and multicast addresses are always refused. Private ranges stay allowed, because
nodes normally live there. So keep services that nodes must not reach (the auth node, databases)
on a network the router can reach but nodes can't name. The router also only passes on a
JSON-RPC answer to its own request (matching `id`), so another internal service's responses
can't be read through it.

**Use TLS between hosts.** The compose stack talks plain HTTP inside one Docker network, which is
fine there. Across a LAN or the internet, put the router behind TLS (a reverse proxy, or Kestrel
with a certificate) and give nodes `https://` host URLs; `Registry:AllowedHostSchemes=https` then
refuses plain-HTTP nodes. Heartbeat tokens, invoke tokens and the node secret otherwise cross the
network readable. Nodes (the wrapper and the mock node) accept each invoke token once (by `jti`),
so a token captured on the wire can't be replayed, but the request it carried can still be read.

The registration token is shared by all nodes: whoever has it can register any number of nodes
under any free id. New nodes start with no permissions, so they can't be reached until an admin
grants access, but treat the token like a password and rotate it if a node operator leaves.

**Node tokens rotate.** Each heartbeat answer carries a new token, which replaces the one just
used: the router stores the current token's `jti` per node, so any older token (and any token
from before a re-registration) gets `401`. A leaked token works only until the real node's next
heartbeat; whichever side then holds the stale token gets `401`, and the real node re-registers
with its secret, which ends the thief's chain. A node must therefore always use the token from
the latest heartbeat answer (the mock node and the wrapper do).

## Tests

| What | Where | Command | Result today |
|---|---|---|---|
| Router (unit + mocked auth) | `newrouter.Tests/` | `dotnet test newrouter.Tests` | 111 passed |
| Auth node (in-process, real SQLite) | `auth_node/tests/AuthNode.Tests/` | `dotnet test auth_node/tests/AuthNode.Tests` | 60 passed |
| Auth node, black-box over HTTP (native AOT binary) | `auth_node/tests/blackbox/` | see [`auth_node/README.md`](auth_node/README.md) | 109/109 |
| Mock A2A node | `mock-a2a-node/test_node.py` | `cd mock-a2a-node; python -m unittest test_node.py` | 21 passed |
| **Interaction** (everything together) | `integration_tests/` | `docker compose -f docker-compose.v2.yml --profile test run --rm tests` | 40 passed, 6 xfailed |

The router's own tests replace the Auth node with mocks, so they can't catch
contract problems between the two. The interaction tests can, and
`RouterContractTests` in the Auth node's suite checks the same contract from
the Auth node's side.

## CI/CD

[`.github/workflows/ci.yml`](.github/workflows/ci.yml) runs on every pull request and push to
`main` (and by hand). The jobs run in parallel.

**Pull requests only run what they touch.** The first job (`What changed`,
[`.github/scripts/ci_changes.py`](.github/scripts/ci_changes.py)) maps the changed paths to jobs, so a
docs-only PR finishes in about a minute and a frontend PR doesn't compile .NET. Skipped jobs count as
passed for required checks. Pushes to `main`, manual runs and releases always run everything, as does
any change under `.github/`. Try it: `python3 .github/scripts/ci_changes.py --files frontend/src/app.css`.

| Job | Runs on a PR when it touches | What it runs |
|---|---|---|
| Router + wrapper (.NET 8) | `newrouter*/`, `node_wrapper/` | `dotnet test Lernperiode-12.sln` (incl. the in-process router + wrapper E2E), Native AOT publish of the wrapper |
| Auth node (.NET 10) | `auth_node/` | `dotnet test`, Native AOT publish, the 109-check black-box test against that binary |
| Python, shell, worker nodes | always (~1 min) | mock node unit tests, `unisk-wrap.sh` tests, ShellCheck, all Python scripts compile; coder node + DevNode unit tests when `nodes/` (or the wrapper) changed |
| Mock MCP server | `mock-mcp-server/` | `npm ci`, typecheck, build |
| Frontend | `frontend/` | `npm ci`, build, type check, the nginx image smoke test. `lint` runs but doesn't block yet |
| Interaction tests | any stack part, `integration_tests/`, `nodes/`, compose files | builds the images, starts this stack, runs `integration_tests/`. When nodes changed: in the same stack also the coder nodes and the DevNode (scripted workers) |
| Wrapper black-box E2E | `newrouter/`, `node_wrapper/`, `node_builder/` | wraps the real (Alpine-based) `ghcr.io/inference-gateway/mock-agent` image and drives it through the router |

**Docker builds are cached.** [`docker-bake.hcl`](docker-bake.hcl) describes the stack images once (with
the tags compose and the scripts expect). CI builds them with buildx and keeps the layers in the GitHub
Actions cache (`CACHE=gha`). An unchanged image, including the wrapper with its two Native AOT builds,
is restored instead of rebuilt, and publishing reuses the same cache. Locally it's the same file without
the cache: `docker buildx bake stack --load`. Every job has a time limit, so a hung container can't burn
hours of runner time.

When everything passes on `main`, it publishes `ghcr.io/<owner>/uniskv2-router`, `uniskv2-auth-node`,
`uniskv2-mock-a2a-node` and `unisk-wrapper` tagged `main` and `sha-<commit>`.

**Releasing the node wrapper tool:** add a `## [X.Y.Z]` section to
[`node_wrapper/CHANGELOG.md`](node_wrapper/CHANGELOG.md), then push a tag `wrapper-vX.Y.Z`.
[`release.yml`](.github/workflows/release.yml) runs the full CI, builds amd64 and arm64
natively, and publishes the multi-arch image `ghcr.io/<owner>/unisk-wrapper:X.Y.Z` (plus
`X.Y` and `latest`, unless it's a pre-release like `1.1.0-rc.1`). It then creates a GitHub
Release with the four binaries (glibc/musl × amd64/arm64), `unisk-wrap.sh` preset to that image,
`SHA256SUMS`, and the changelog section as release notes.

Dependabot (`.github/dependabot.yml`) opens weekly grouped update PRs for actions, NuGet, npm and base images.

## What changed in the auth node

It now accepts what the router sends:
- **The router's key** comes as `Authorization: Bearer`.
- **The caller's token** comes as `callerToken` in the body (check/filter), or as `X-Caller-Token` (admin routes).
- **JSON** is camelCase, with the router's field names.

An invalid caller token on check/filter now answers "not allowed" (`200`) instead of `401`.

`bootstrap-admin` gained `--if-missing` and `--secret-file`, and there's an `AuthNode healthcheck`
command for Docker. Details are in [`auth_node/README.md`](auth_node/README.md).

## Known router issues

These are still open. The ones marked *(xfail)* have a strict `xfail` test in
[`integration_tests/test_known_router_issues.py`](integration_tests/test_known_router_issues.py),
which starts failing once the issue is fixed. Fixed issues are listed in the changelog of the
bug and security review.

1. *(xfail)* **Streaming tools crash.** `send_task_stream` and `subscribe_task` return
   `IAsyncEnumerable<string>`, which the MCP SDK can't serialize (`NotSupportedException`).
2. *(xfail)* **Old A2A method names.** `A2AProxyService` sends A2A v0.3 names (`message/send`, `tasks/get`, …).
   A2A v1.0 renamed them (`SendMessage`, `GetTask`, …).
3. *(xfail)* **Extended agent cards never parse.** `GetExtendedAgentCardAsync` uses `Deserialize<AgentCard>()`
   with default (case-sensitive) JSON options, so any camelCase card fails.
4. *(xfail)* **Text heartbeat statuses are rejected.** `"free"` / `"busy"` get `400`; only `0` / `1`
   work (there's no `JsonStringEnumConverter`).
5. *(xfail)* **All tool errors look the same.** Every error reaches the client as "An error occurred
   invoking '…'", because plain exceptions are hidden by the MCP SDK.
6. **Clients can't log in through the router.** There's no login route, so clients can only
   get tokens from the Auth node directly (see `get_token.py`).
