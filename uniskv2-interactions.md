# UniSKv2 — Protocol & Interaction Specification

## What is UniSKv2?
UniSK originally replicated the A2A protocol with a custom kebab-case HTTP API, which made it redundant. UniSKv2 pivots to a clean **implementation and control plane around standard A2A**:
- **Clients / A4 Nodes** talk to the **Router** over **MCP** (Streamable HTTP at `/mcp`).
- **Worker / B2 Nodes** speak standard **A2A** (JSON-RPC + SSE), optionally wrapped with [`node_wrapper`](node_wrapper/README.md) via [`node_builder`](node_builder/README.md) so any off-the-shelf third-party A2A container works out of the box.
- **Auth Node** isolates node identity, OAuth 2.1 tokens, and one-way node-to-node ACL grants behind the Router.

For the full component topology, deployment model, and diagrams, see [ARCHITECTURE.md](ARCHITECTURE.md).

---

## Interactions

### Auth Node (`auth_node/`)

Only ever in contact with the Router. Traditional REST API in C# ASP.NET Core Native AOT + SQLite. Every `/auth/*` request requires `X-Router-Key: <AUTH_ROUTER_KEY>` (and `Authorization: Bearer <caller_token>` on check, filter, and admin routes).

| Group | Endpoint | Purpose |
|---|---|---|
| Node Auth | `POST /auth/node/login` | Exchange node credentials (`client_credentials`) for a short-lived Bearer token |
| Permissions | `POST /auth/permissions/check` | Check if caller token can perform `read` or `invoke` on `target_node_id` |
| Permissions | `POST /auth/permissions/filter` | Filter a list of `node_ids` down to those allowed for the caller |
| Registration | `POST /auth/nodes` | Router-triggered registration; creates identity with 0 permissions & one-time secret |
| Admin | `GET /auth/nodes` | List all nodes and their permissions |
| Admin | `GET /auth/nodes/{node_id}` | Inspect one node's identity and permissions |
| Admin | `PATCH /auth/nodes/{node_id}` | Add/remove permitted target nodes |
| Admin | `POST /auth/nodes/{node_id}/promote` | Explicitly grant admin privileges |
| Admin | `DELETE /auth/nodes/{node_id}` | Revoke node identity and kill access immediately |
| Health | `GET /healthz` | Unauthenticated health check (`ok`) |

---

### A4 Node / Client (MCP Caller → Router `/mcp`)

| Category | A4 Action / MCP Tool | Underlying A2A Op | Key Parameters | What It Does |
|---|---|---|---|---|
| Discovery & Matching | `get_nodes` | *(Router / Registry)* | `query` (string), `capability_filter` (optional) | Filters nodes caller is allowed to use and ranks them by embedding cosine similarity against `query` (AgentCard skills/description). |
| Discovery & Matching | `get_node` | `GET /.well-known/agent-card.json` | `node_id` | Fetches a single node's AgentCard, status, skills, and supported workspace modes (e.g., `git`, `conngit`, `files`). |
| Discovery & Matching | `get_extended_agent_card` | `agent/authenticatedExtendedCard` | `node_id` | Retrieves extra authenticated card metadata/capabilities if the target node advertises `extendedAgentCard`. |
| Task Execution | `send_task` | `message/send` | `node_id`, `message` (parts, optional `taskId` / `contextId`), `configuration` | Starts a new task (or continues one in `INPUT_REQUIRED` / same `contextId`) and returns a Task or direct Message. |
| Task Execution | `send_task_stream` | `message/stream` | Same as `send_task` | Sends a message and opens an SSE stream yielding live `TaskStatusUpdateEvent` and `TaskArtifactUpdateEvent` chunks. |
| Monitoring & Recovery | `get_task` | `tasks/get` | `task_id`, optional `historyLength` | Fetches current task status (`SUBMITTED`, `WORKING`, `INPUT_REQUIRED`, `COMPLETED`, `FAILED`, `CANCELED`), artifacts, and recent history. |
| Monitoring & Recovery | `subscribe_task` | `tasks/resubscribe` | `task_id` | Re-attaches to an in-progress task's SSE event stream after a disconnect without starting a duplicate run. |
| Monitoring & Recovery | `get_tasks` *(Planned)* | `tasks/list` | Optional `contextId`, `status`, `pageSize`, `pageToken` | Lists known tasks for history auditing or recovery after reconnect. |
| Monitoring & Recovery | `get_contexts` *(Planned)* | *(Router Session Store)* | Optional `node_id`, `active_only` | Returns active/known `contextId` threads so follow-up work stays grouped. |
| Lifecycle & Auth | `cancel_task` | `tasks/cancel` | `task_id` | Requests cancellation of a running task (`CANCELED`). |
| Lifecycle & Auth | `login` *(Harness / Auth)* | *(OAuth 2.1 Client Credentials)* | `client_id`, `client_secret` | Authenticates caller with the Auth layer to obtain a short-lived Bearer token. |
| Lifecycle & Auth | `set_push_notification` *(Deferred)* | `tasks/pushNotificationConfig/set` | `task_id`, webhook URL, optional auth config | Registers a callback webhook for long-running background tasks. |

---

### B2 Node (Worker — Native A2A Server + `node_wrapper`)

Native third-party A2A containers do not need to implement UniSK registration, heartbeats, or JWT validation themselves—[`node_wrapper`](node_wrapper/README.md) handles all outgoing lifecycle calls, normalizes v0.3/v1.0 AgentCards, validates inbound Router `ES256` invoke JWTs via JWKS, strips Router auth headers, and proxies JSON-RPC + unbuffered SSE to the upstream A2A server (whether mounted at `/` or `/a2a`).

| Direction | Type | Endpoint / Method | Key Parameters | What It Does |
|---|---|---|---|---|
| Outgoing (B2 → Router) | Key Discovery | `GET /.well-known/jwks.json` | *(None)* | Fetches the Router's public `ES256` (ECDSA P-256) signing key(s) so the node/wrapper can verify inbound Router invoke JWTs locally (auto-refreshes on unknown `kid`). |
| Outgoing (B2 → Router) | Registration | `POST /nodes/register` | `X-Registration-Token` header; `nodeId` (optional), `hostUrl`, `capabilities`, `workspaceModes`, `agentCard`, `secret` (re-registration only) | Registers B2 with the Router, submits its AgentCard for embedding/discovery, and receives its assigned `nodeId`, its one-time `secret` (first registration only) and signed `node:heartbeat` JWT + `expiresAt`. A known `nodeId` re-registers by sending its `secret` (after a restart, a lost token or a new Router key). |
| Outgoing (B2 → Router) | Liveness & Token Renewal | `POST /nodes/heartbeat` | `Authorization: Bearer <heartbeat-jwt>`; `nodeId`, optional `status` (`0` = Free, `1` = Busy, `2` = Offline) | Refreshes B2's liveness lease in the Router registry and returns a **renewed** `node:heartbeat` JWT (`ok`, `lastSeen`, `token`, `expiresAt`) that replaces the one sent (older tokens get `401`). Returns `404` (no renewal) if evicted. |
| Inbound (Router → B2) | Discovery | `GET /.well-known/agent-card.json` | *(None)* | Exposes B2's A2A AgentCard (with `url` / `supportedInterfaces` rewritten to the wrapper's public URL). |
| Inbound (Router → B2) | Health | `GET /healthz` | *(None)* | Wrapper readiness probe (`200` once registered and upstream reachable, `503` while initializing or re-registering). |
| Inbound (Router → B2) | Discovery (Optional) | `agent/authenticatedExtendedCard` | `Authorization: Bearer <invoke-jwt>` | Returns extended authenticated AgentCard details if advertised by B2. |
| Inbound (Router → B2) | Task Execution | `message/send` | `Authorization: Bearer <invoke-jwt>`; `message`, `configuration` | Validates Router `a2a:invoke` JWT (`aud == nodeId`), strips Router auth, forwards to upstream A2A server, and returns a Task or Message. |
| Inbound (Router → B2) | Task Streaming | `message/stream` | Same as `message/send` | Starts/continues a task and streams live unbuffered SSE `TaskStatusUpdateEvent` and `TaskArtifactUpdateEvent` updates. |
| Inbound (Router → B2) | Task Lookup | `tasks/get` | `Authorization: Bearer <invoke-jwt>`; `id` (`task_id`), optional `historyLength` | Fetches latest Task state, artifacts, and history. |
| Inbound (Router → B2) | Stream Re-Attach | `tasks/resubscribe` | `Authorization: Bearer <invoke-jwt>`; `id` (`task_id`) | Re-attaches to an active task's SSE stream after a disconnect. |
| Inbound (Router → B2) | Task Control | `tasks/cancel` | `Authorization: Bearer <invoke-jwt>`; `id` (`task_id`) | Requests cancellation of an in-flight task. |

---

### Router (`newrouter/`)

#### Asymmetric Router ↔ Node Token Contract (`ES256`)

The Router holds a single ECDSA P-256 signing keypair (persisted to `RouterAuth:PrivateKeyPath` or `<Database:Path>.signing.pem`) and publishes the public key at `GET /.well-known/jwks.json`. Both token types use strict `aud` and `scope` claims so tokens can never be replayed across directions or across neighbor nodes:

| Direction | `iss` | `sub` | `aud` | `scope` | Default TTL |
|---|---|---|---|---|---|
| **Node → Router** (Heartbeat) | `uniskv2-router` | `<node_id>` | `uniskv2-router` | `node:heartbeat` | 60m (renewed on every `200` heartbeat) |
| **Router → Node** (A2A Invoke) | `uniskv2-router` | `router` | `<target_node_id>` | `a2a:invoke` | 60s |

#### Endpoints & MCP Tools

| Direction | Type | Router Tool / Endpoint | Key Parameters | What It Does | Auth / Authz | Triggered Actions |
|---|---|---|---|---|---|---|
| Inbound (MCP) | Discovery | `get_nodes` | `query` (string), `capability_filter` (optional) | Filters active nodes allowed for caller via Auth Node, then ranks by AgentCard embedding cosine similarity. | Valid caller token + `POST /auth/permissions/filter` (`read`) | Calls Auth Node filter; computes query embedding & cosine similarity against active nodes. |
| Inbound (MCP) | Discovery | `get_node` | `node_id` | Checks `read` permission and returns stored AgentCard, status, skills, and workspace modes. | Valid caller token + `POST /auth/permissions/check` (`read`) | Calls Auth Node check; reads node from SQLite registry. |
| Inbound (MCP) | Discovery (Opt.) | `get_extended_agent_card` | `node_id` | Checks `read` permission and proxies `agent/authenticatedExtendedCard` to `node_id`. | Valid caller token + `POST /auth/permissions/check` (`read`) | Calls Auth Node check; sends A2A JSON-RPC with Router-signed `a2a:invoke` JWT (`aud: node_id`). |
| Inbound (MCP) | Task Execution | `send_task` | `node_id`, `message`, `configuration` | Checks `invoke` permission, proxies `message/send`, and records `taskId → node_id` + calling node in SQLite. A `message.taskId` must be the caller's own task on that node; a node answering with an id that belongs to another task is refused. | Valid caller token + `POST /auth/permissions/check` (`invoke`) | Calls Auth Node check; signs `a2a:invoke` JWT; proxies to B2; saves task route. |
| Inbound (MCP) | Task Streaming | `send_task_stream` | `node_id`, `message`, `configuration` | Checks `invoke` permission, proxies `message/stream`, records `taskId → node_id` + calling node (same rules as `send_task`), and yields SSE lines. | Valid caller token + `POST /auth/permissions/check` (`invoke`) | Calls Auth Node check; signs `a2a:invoke` JWT; streams SSE from B2; saves task route. |
| Inbound (MCP) | Task Lookup | `get_task` | `task_id`, optional `historyLength` | Resolves `task_id → node_id` (only the caller's own tasks; anyone else's looks unknown), checks `read` permission, and proxies `tasks/get`. | Valid caller token + `POST /auth/permissions/check` (`read`) | Looks up task route; checks Auth Node; proxies `tasks/get` with `a2a:invoke` JWT. |
| Inbound (MCP) | Stream Re-Attach | `subscribe_task` | `task_id` | Resolves `task_id → node_id` (only the caller's own tasks; anyone else's looks unknown), checks `read` permission, and proxies `tasks/resubscribe` SSE stream. | Valid caller token + `POST /auth/permissions/check` (`read`) | Looks up task route; checks Auth Node; opens SSE stream to B2. |
| Inbound (MCP) | Task Control | `cancel_task` | `task_id` | Resolves `task_id → node_id` (only the caller's own tasks; anyone else's looks unknown), checks `invoke` permission, and proxies `tasks/cancel`. | Valid caller token + `POST /auth/permissions/check` (`invoke`) | Looks up task route; checks Auth Node; proxies `tasks/cancel` to B2. |
| Inbound (MCP) | Admin Auth | `admin_list_nodes` | *(None)* | Lists all node identities and permission grants. | Caller token + Admin role on Auth Node | Calls `GET /auth/nodes`. |
| Inbound (MCP) | Admin Auth | `admin_get_node` | `target_node_id` | Inspects one node identity and grants. | Caller token + Admin role on Auth Node | Calls `GET /auth/nodes/{target_node_id}`. |
| Inbound (MCP) | Admin Auth | `admin_update_node_permissions` | `target_node_id`, `add_allowed_nodes`, `remove_allowed_nodes` | Adds/removes one-way target grants for a node. | Caller token + Admin role on Auth Node | Calls `PATCH /auth/nodes/{target_node_id}`. |
| Inbound (MCP) | Admin Auth | `admin_promote_node` | `target_node_id`, `confirm` (bool) | Grants admin privileges behind explicit confirmation. | Caller token + Admin role + `confirm=true` | Calls `POST /auth/nodes/{target_node_id}/promote`. |
| Inbound (MCP) | Admin Auth | `admin_delete_node` | `target_node_id`, `confirm` (bool) | Revokes credentials and evicts node + task routes from Router. | Caller token + Admin role + `confirm=true` | Calls `DELETE /auth/nodes/{target_node_id}`; evicts node & task routes from Router SQLite DB. |
| Inbound (HTTP) | Public Key Discovery | `GET /.well-known/jwks.json` | *(None)* | Publishes Router's `ES256` public key (RFC 7517 JWKS) for B2 node/wrapper verification. | Open (public key only) | Serves cached JWKS JSON from singleton `RouterTokenService`. |
| Inbound (HTTP) | Node Lifecycle | `POST /nodes/register` | `hostUrl`, `capabilities`, `workspaceModes`, `agentCard`, optional `nodeId`, optional `secret` | Registers B2 with Auth Node, embeds AgentCard, stores in SQLite, returns `nodeId` + `node:heartbeat` JWT (+ the one-time `secret` on first registration). With `nodeId` + `secret`: re-registers that node (`409` without a secret, `401` with a wrong one). `hostUrl` must be http(s), without credentials, and not loopback / link-local / metadata (`400`). At most 256 KiB (`413`). Invalid `nodeId` / missing `agentCard` → `400` (checked before any identity is created); auth node unreachable → `503`. | `X-Registration-Token` header; for re-registration also the node's `secret` | Calls `POST /auth/nodes` (or `POST /auth/node/login` to check the secret); computes embedding; persists node; signs `node:heartbeat` JWT. |
| Inbound (HTTP) | Node Lifecycle | `POST /nodes/heartbeat` | `nodeId`, optional `status` | Validates `node:heartbeat` JWT (only the node's current one: each heartbeat rotates it), updates `last_seen` & status (`status` must be `0`, `1` or `2`, else `400`), and returns a renewed `node:heartbeat` JWT. | Valid `ES256` `node:heartbeat` JWT (`sub == nodeId`) | Validates JWT locally; updates SQLite registry; issues fresh `node:heartbeat` JWT (`404` if evicted). |
| Outbound (A2A) | Worker Proxy | `message/send`, `message/stream`, `tasks/get`, `tasks/resubscribe`, `tasks/cancel`, `agent/authenticatedExtendedCard` | JSON-RPC payload + `Authorization: Bearer <invoke-jwt>` | Forwards authenticated A2A requests from Router to target B2 node (or its `node_wrapper`). | Router signs short-lived `ES256` `a2a:invoke` JWT (`aud: target_node_id`) | Executes A2A op on B2 and returns JSON-RPC result or SSE stream. |
| Outbound (HTTP) | Auth / Policy | `/auth/node/login`, `/auth/permissions/check`, `/auth/permissions/filter`, `/auth/nodes/*` | Caller token, `target_node_id`, `action`, admin mutations | Enforces identity, ACLs, and admin mutations against isolated Auth Node. | Router authenticates to Auth Node as trusted service | Evaluates identity, roles, and grants in Auth Node SQLite DB. |
