# Mock A2A node

A stand-in for a real worker node (B2), for testing the router without an LLM.
It's one file (`node.py`, Python standard library only) and runs twice in
[`docker-compose.v2.yml`](../docker-compose.v2.yml), as `mock-coder` and
`mock-writer`, with different agent cards so `get_nodes` has something to rank.

What it does:

- **Registers** with the router (`POST /nodes/register` with `X-Registration-Token`)
  and sends a **heartbeat** every 20 s (`POST /nodes/heartbeat`, status `0` free / `1` busy).
- **Keeps its router token current.** Every heartbeat answer carries a renewed token, which the
  node saves in `/data/registration.json` (mode 600), together with the secret the router hands out
  at the first registration. A restarted node carries on with the saved token. If the router
  stops accepting it (`401`, e.g. a new router signing key) or forgot the node (`404`), the node
  re-registers with its secret. If the secret is no longer valid (the node was deleted), it
  registers as a new node.
- **Serves A2A over JSON-RPC** at `POST /`, under both the router's current
  method names and the A2A v1.0 names:

  | v0.3 (what the router sends today) | v1.0 |
  |---|---|
  | `message/send` | `SendMessage` |
  | `message/stream` (SSE) | `SendStreamingMessage` |
  | `tasks/get` | `GetTask` |
  | `tasks/cancel` | `CancelTask` |
  | `tasks/resubscribe` (SSE) | `SubscribeToTask` |
  | `agent/authenticatedExtendedCard` | `GetExtendedAgentCard` |

  The agent card is at `GET /.well-known/agent-card.json`.
- **Simulates work.** A task goes `submitted` → `working` → `completed` (one step per
  `TASK_STEP_SECONDS`) and ends with an artifact that echoes the request. A request
  containing **"fail"** ends `failed`, and one containing **"slow"** takes 20× longer, so
  there's time to cancel it.
- **Checks the router's token** on every JSON-RPC call: an ES256 JWT, verified against the
  router's `/.well-known/jwks.json`, with `aud` = this node's id, `scope` = `a2a:invoke`, the
  issuer and the expiry. Each token is accepted once (by `jti`), so a captured one can't be replayed. The ECDSA check is plain Python, so the node still needs no packages.
- **Test hooks:** `GET /health`; with `MOCK_TEST_HOOKS=1` also `GET /_mock/calls` (every call the
  router made, with the token verdict and the full task contents) and `POST /_mock/reset`. They
  have no auth, so they're off by default; only the test stack turns them on.
- **Follows A2A for `message.taskId`:** it continues a running task (`-32001` for an unknown id,
  `-32002` for a finished task); a caller can't create a task under an id of its choosing.
- **A test double only.** Don't run it outside a test stack.

| Variable | Default | Meaning |
|---|---|---|
| `ROUTER_URL` | `http://127.0.0.1:8080` | Router base URL |
| `REGISTRATION_TOKEN` | — | Router's `RouterAuth:RegistrationToken` |
| `VERIFY_TOKENS` | `1` | `0` only checks that a token is present |
| `ROUTER_ISSUER` | `uniskv2-router` | Router's `RouterAuth:Issuer` |
| `JWKS_URL` | `<ROUTER_URL>/.well-known/jwks.json` | Where the router's public key is |
| `NODE_ID`, `NODE_NAME`, `NODE_DESCRIPTION` | `mock-a2a-1`, … | Identity and agent card text |
| `NODE_SKILLS` | `echo` | Skills, `;`-separated |
| `CAPABILITIES`, `WORKSPACE_MODES` | `echo`, `files` | `,`-separated, sent at registration |
| `PUBLIC_URL` | `http://127.0.0.1:<PORT>` | URL the router uses to reach this node |
| `PORT` | `9000` | Listen port |
| `TASK_STEP_SECONDS` | `1` | Length of each simulated task step |
| `HEARTBEAT_SECONDS` | `20` | Heartbeat interval |
| `MOCK_TEST_HOOKS` | `0` | `1` turns on `/_mock/calls` and `/_mock/reset` |
| `STATE_FILE` | `/data/registration.json` in Docker | Where the router token and the node's secret are kept |

Unit tests (standard library, no router needed):

```powershell
cd mock-a2a-node
python -m unittest -v test_node.py
```
