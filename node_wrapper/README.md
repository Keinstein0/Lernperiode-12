# UniSKv2 Node Wrapper (`unisk-wrapper`)

A tiny, zero-reflection **.NET Native AOT** adapter that turns any standard A2A server container into a UniSKv2 B2 node:

1. Optionally launches and supervises the native A2A server (`--exec -- <cmd...>`) inside the same container — no Docker-in-Docker, no shell required.
2. Polls the upstream server's `/.well-known/agent-card.json` (with fallback to `/.well-known/agent.json`) and auto-detects its JSON-RPC path (`/` or `/a2a`).
3. Fetches `newrouter`'s public signing key (`GET /.well-known/jwks.json`) and registers via `POST /nodes/register`.
4. Sends periodic heartbeats (`POST /nodes/heartbeat`) with automatic `Free`/`Busy` status tracking and sliding token renewal.
   `Busy` means a request is in flight or a task the upstream reported as `submitted`/`working` hasn't ended; before each
   heartbeat the wrapper asks the upstream (`tasks/get`) about those tasks, and forgets ones that ended or that it no longer knows.
   Node id, router token and the node's secret (handed out at the first registration) are kept in `STATE_FILE`, so a
   restarted wrapper resumes with its saved token, and re-registers with its secret if the router no longer accepts
   the token (e.g. after a router key change). If the secret is rejected (the node was deleted), it registers anew.
5. Verifies inbound Router `ES256` invoke JWTs (`iss`, `sub == "router"`, `aud == <this-node>`, `scope == "a2a:invoke"`, `exp`; each `jti` is accepted once, so a captured token can't be replayed), strips Router auth headers, injects optional upstream auth, and proxies A2A JSON-RPC + unbuffered SSE streams.

## Quick wrap any A2A Docker image

```bash
# Build the wrapper image once
docker build -t unisk-wrapper:latest ./node_wrapper

# Wrap a third-party A2A image using the standalone node_builder tool
./node_builder/unisk-wrap.sh ghcr.io/inference-gateway/mock-agent:latest unisk-mock-agent:latest --upstream-port 8080
```

## Binaries and versions

The image holds two builds of the same Native AOT binary: `/unisk-wrapper` (glibc: Debian, Ubuntu,
distroless, chiseled bases) and `/unisk-wrapper-musl` (musl: Alpine bases). A glibc binary can't
start on Alpine (`exec /unisk-wrapper: no such file or directory`), so
[`node_builder/unisk-wrap.sh`](../node_builder/README.md) picks the right one for the base image.
Both are built for `amd64` and `arm64`. `unisk-wrapper --version` prints the release version.

Releases: add a `## [X.Y.Z]` section to [`CHANGELOG.md`](CHANGELOG.md) and push a tag `wrapper-vX.Y.Z`.
After the full CI passes, [`release.yml`](../.github/workflows/release.yml) publishes
`ghcr.io/<owner>/unisk-wrapper:X.Y.Z` (amd64 + arm64) and a GitHub Release with the four binaries,
`unisk-wrap.sh` preset to that image, and `SHA256SUMS`:

```bash
git tag -a wrapper-v1.0.0 -m "unisk-wrapper 1.0.0" && git push origin wrapper-v1.0.0
```

## Environment Variables

| Variable | Required | Default | Meaning |
|---|---|---|---|
| `ROUTER_URL` | Yes | — | Base URL of `newrouter` (e.g. `http://newrouter:8080`) |
| `UPSTREAM_A2A_URL` | No | `http://127.0.0.1:8000` | Base URL of the native A2A server |
| `NODE_PUBLIC_URL` | No | `http://127.0.0.1:<LISTEN_PORT>` | URL advertised as `hostUrl` to `newrouter` |
| `LISTEN_PORT` | No | `9000` | Port `unisk-wrapper` listens on |
| `NODE_ID` | No | router-assigned | Requested node ID. Without it, the id the router assigns is kept in `STATE_FILE` and reused after a restart |
| `REGISTRATION_TOKEN` | No | — | Sent as `X-Registration-Token` on `POST /nodes/register` |
| `ROUTER_ISSUER` | No | `uniskv2-router` | Expected `iss` claim in Router invoke JWTs |
| `HEARTBEAT_INTERVAL_SECONDS` | No | `30` | Heartbeat cadence |
| `UPSTREAM_READY_TIMEOUT_SECONDS` | No | `60` | Max wait for upstream AgentCard at startup |
| `NODE_WORKSPACE_MODES` | No | — | Comma-separated workspace modes (`git,files`) |
| `NODE_CAPABILITIES` | No | — | Comma-separated capabilities |
| `UPSTREAM_AUTH_HEADER` | No | — | Optional `Header: value` injected toward upstream |
| `UPSTREAM_RPC_PATH` | No | auto from AgentCard | Override upstream JSON-RPC path (e.g. `/a2a`) |
| `REWRITE_AGENT_CARD_URL` | No | `true` | Rewrite AgentCard `url` to `NODE_PUBLIC_URL` |
| `STATE_FILE` | No | `/tmp/unisk-wrapper/state.json` | Node id, router token and secret (mode 600). The default survives `docker restart`; mount a volume and point this at it to survive re-creating the container. `none` = keep nothing |

If the router or the upstream agent isn't up yet (no answer, `5xx`, `408`/`429`, upstream card
not ready), the wrapper retries with backoff (1 s doubling to 30 s) and `/healthz` answers `503` meanwhile.
An answer that means misconfiguration (wrong registration token `401`, refused `hostUrl` `400`,
node id taken without a secret `409`) stops it.

While running, a heartbeat answered with `401` (the router no longer accepts the token, e.g. a new
router key) or `404` (the router forgot the node) makes the wrapper stop serving (`503` on the proxy
and `/healthz`) and re-register with its secret, retrying with every heartbeat until it works. If an
admin deleted the node, its secret is rejected and it registers as a new node with no permissions.

Exit codes: the wrapped child's exit code if it failed, `1` if the router refused the registration, else `0`.
