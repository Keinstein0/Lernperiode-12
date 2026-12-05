# UniSKv2 Architecture

UniSKv2 is a **standardized multi-agent control plane built on MCP and A2A**. Instead of inventing a custom agent protocol, UniSKv2 separates concerns into cleanly packaged services so any off-the-shelf A2A server container can be plugged into a permission-gated, semantically discoverable agent mesh.

- **Clients & A4 orchestrator agents** interact with the Router over **MCP** (Streamable HTTP at `/mcp`).
- **Worker (B2) nodes** speak standard **A2A** (JSON-RPC 2.0 + SSE), wrapped by `node_wrapper` so native third-party A2A images require zero code changes.
- **Auth Node** isolates identities, OAuth 2.1 tokens, and one-way node-to-node ACL grants behind the Router.

For the endpoint-by-endpoint wire contract, see [uniskv2-interactions.md](uniskv2-interactions.md).

---

## 1. Repository & Release Layout (1 Folder → 1 Artifact)

| Folder | Release Artifact | Tech Stack | Role |
|---|---|---|---|
| `auth_node/` | Docker image (`unisk-auth`) | .NET 10 Native AOT + SQLite | Isolated identity, OAuth 2.1 `client_credentials`, and one-way ACL store. Only reachable by `newrouter`. |
| `newrouter/` | Docker image (`unisk-router`) | .NET 8 ASP.NET Core + SQLite | Central MCP server (`/mcp`), semantic node registry, task routing map, `ES256` JWKS issuer, and A2A reverse proxy. |
| `node_wrapper/` | Docker base image (`unisk-wrapper`) | .NET 8 Native AOT | Tiny single-binary adapter (`/unisk-wrapper`) that supervises a native A2A server, handles registration/heartbeats/token renewal, validates Router `ES256` JWTs, and proxies JSON-RPC + unbuffered SSE. |
| `node_builder/` | CLI script (`unisk-wrap.sh`) | Bash + Docker CLI + Python 3 | Packages any upstream A2A Docker image + `unisk-wrapper` into a single UniSK-ready container image. |
| `frontend/` | Web client (`SvelteKit`) | TypeScript / SvelteKit | Operator UI for browsing nodes, conversations, and tasks via MCP (`src/lib/api/mcp.ts`). |
| `mock-mcp-server/` | Dev tool (not released) | TypeScript / Node.js | In-memory fake of the Router's MCP interface for developing `frontend/` without running `newrouter`. |
| `newrouter.Tests/` | Automated test suite | xUnit + Moq + Kestrel | Unit tests + full Router-POV E2E tests spinning up real `newrouter`, `NodeWrapper`, and mock A2A servers. |
| `proofs/` | School evidence archive | Markdown / PPTX | Project logs and presentation deliverables. |

---

## 2. System Topology & Trust Boundaries

```mermaid
flowchart LR
    subgraph Clients["Clients & A4 Callers"]
        UI["Frontend / MCP Client<br/>(frontend/ or A4 Agent)"]
    end

    subgraph ControlPlane["UniSKv2 Control Plane"]
        Router["newrouter<br/>(ASP.NET Core + SQLite)<br/>• /mcp (Streamable HTTP)<br/>• /nodes/register & /heartbeat<br/>• /.well-known/jwks.json"]
        Auth["auth_node<br/>(.NET Native AOT + SQLite)<br/>• /auth/node/login<br/>• /auth/permissions/check & filter<br/>• /auth/nodes/*"]
    end

    subgraph Workers["B2 Worker Containers (Wrapped Native A2A)"]
        subgraph NodeA["Wrapped Node A (Single Container)"]
            WrapA["/unisk-wrapper (:9000)<br/>PID 1 · ES256 JWKS gate"]
            A2AA["Native A2A Server (127.0.0.1:8000)<br/>e.g. a2acode / OpenCode"]
            WrapA <-->|"plain A2A JSON-RPC + SSE<br/>(Router auth stripped)"| A2AA
        end

        subgraph NodeB["Wrapped Node B (Single Container)"]
            WrapB["/unisk-wrapper (:9000)<br/>PID 1 · ES256 JWKS gate"]
            A2AB["Native A2A Server (127.0.0.1:8080)<br/>e.g. mock-agent / docs-agent"]
            WrapB <-->|"plain A2A JSON-RPC + SSE<br/>(Router auth stripped)"| A2AB
        end
    end

    UI -->|"MCP over HTTP<br/>Bearer caller token"| Router
    Router <-->|"Internal REST<br/>X-Router-Key + caller token"| Auth
    WrapA -->|"Register & Heartbeat<br/>ES256 node:heartbeat JWT"| Router
    WrapB -->|"Register & Heartbeat<br/>ES256 node:heartbeat JWT"| Router
    Router -->|"A2A JSON-RPC + SSE<br/>ES256 a2a:invoke JWT (aud=node-a)"| WrapA
    Router -->|"A2A JSON-RPC + SSE<br/>ES256 a2a:invoke JWT (aud=node-b)"| WrapB
```

### Security & Isolation Invariants
1. **Isolated Auth Node:** `auth_node` never exposes ports to clients or workers; only `newrouter` talks to it, with `Authorization: Bearer <AUTH_ROUTER_KEY>` (the router's `AuthNode:ServiceToken`).
2. **Asymmetric Router Signing (`ES256`):** `newrouter` holds an ECDSA P-256 private key (persisted to `RouterAuth:PrivateKeyPath` or `<Database:Path>.signing.pem`) and publishes only the public key at `GET /.well-known/jwks.json`. Workers verify Router signatures locally without any shared master secret.
3. **Strict Token Scoping (No Cross-Node Replay):**
   - **Heartbeat JWT (`Node → Router`):** `sub = <node_id>`, `aud = uniskv2-router`, `scope = node:heartbeat` (60m default, rotated on every `200` heartbeat: the router stores the current token's `jti` per node, so the renewed token replaces the one sent and older ones get `401`). Rejected by every node's A2A endpoint.
   - **Invoke JWT (`Router → Node`):** `sub = router`, `aud = <target_node_id>`, `scope = a2a:invoke` (60s TTL). A token minted for `node-a` is rejected with `401` if replayed against `node-b`, and nodes accept each token once (by `jti`).
4. **Header Hygiene:** `node_wrapper` strips the Router's `Authorization` header before forwarding to the native A2A server (and optionally injects `UPSTREAM_AUTH_HEADER` if the upstream agent needs its own key).
5. **Immediate Eviction & Recovery:** If an admin deletes/evicts a node in `newrouter`, its next `POST /nodes/heartbeat` returns `404` and token renewal stops immediately. `node_wrapper` then stops serving (`503`) and re-registers with the node's secret (handed out once, at the first registration); a deleted node's secret is rejected, so it can only come back as a new node with no permissions. The same secret lets a node recover after a router key change or a lost router database.
6. **Tasks Belong to Their Caller:** task routes record the calling node and are never overwritten; `get_task` / `subscribe_task` / `cancel_task` only resolve the caller's own tasks, and neither a caller (`message.taskId`) nor a node (answering with someone else's id) can take over a task.
7. **Node URLs & Answers:** `hostUrl` must be http(s) and not loopback / link-local / cloud metadata (checked at registration and again at connect time); the router only relays a JSON-RPC answer to its own request, at most 4 MiB within 60 s, and refuses offline nodes up front.
8. **Fail-Closed Configuration:** the router refuses to start without `RouterAuth:RegistrationToken` and `AuthNode:ServiceToken`, or with the repository's `dev-…` values outside Development; it runs as a non-root user; `/mcp` refuses browser `Origin`s not listed in `Mcp:AllowedOrigins`. Settings: [STACK.md](STACK.md#router-security-settings).

---

## 3. End-to-End Runtime Lifecycle

```mermaid
sequenceDiagram
    participant C as MCP Client / A4
    participant R as newrouter
    participant A as auth_node
    participant W as /unisk-wrapper (PID 1)
    participant N as Native A2A Server (Child)

    Note over W,N: 1. Boot & Registration
    W->>N: Spawn child process (--exec)
    loop Backoff until 200 OK
        W->>N: GET /.well-known/agent-card.json (or /agent.json)
    end
    W->>W: Normalize v0.3/v1.0 AgentCard & detect RPC path (/ or /a2a)
    W->>R: GET /.well-known/jwks.json
    W->>R: POST /nodes/register (X-Registration-Token, AgentCard)
    R->>A: POST /auth/nodes (create identity, 0 grants)
    R->>R: Embed AgentCard & store in SQLite
    R-->>W: { nodeId, token (node:heartbeat), expiresAt, secret (first registration only) }
    W->>W: Save nodeId, token & secret to STATE_FILE (mode 600)

    Note over W,R: 2. Liveness & Sliding Token Renewal
    loop Every HEARTBEAT_INTERVAL_SECONDS
        W->>R: POST /nodes/heartbeat (Bearer heartbeat-jwt, Free/Busy incl. open async tasks)
        R-->>W: { ok: true, lastSeen, token (renewed), expiresAt }
        W->>W: Atomically swap stored heartbeat token (the old one is now revoked)
    end

    Note over C,N: 3. Discovery & Task Execution
    C->>R: MCP get_nodes(query)
    R->>A: POST /auth/permissions/filter (action: read)
    R-->>C: Permitted active nodes ranked by cosine similarity

    C->>R: MCP send_task / send_task_stream(node_id, message)
    R->>A: POST /auth/permissions/check (target: node_id, action: invoke)
    R->>W: POST / (Bearer invoke-jwt: aud=node_id, scope=a2a:invoke, 60s)
    W->>W: Verify ES256 sig via cached JWKS (refresh once on unknown kid)
    W->>N: Strip Router auth, forward to detected RPC path (/ or /a2a)
    N-->>W: JSON-RPC Task/Message or live SSE stream
    W-->>R: Forward response (unbuffered SSE flush)
    R->>R: Record taskId → node_id + calling node in SQLite (never overwritten)
    R-->>C: Return Task / stream SSE chunks
```

---

## 4. Packaging Native A2A Containers (`node_wrapper` + `node_builder`)

UniSKv2 uses a **3-stage container build pipeline** so you never need Docker-in-Docker or UniSK code inside third-party A2A agents:

```mermaid
flowchart LR
    S1["Stage 1 · Build Wrapper Once<br/>docker build ./node_wrapper<br/>→ unisk-wrapper:latest<br/>(contains /unisk-wrapper)"]
    UP["Upstream A2A Image<br/>(third-party or first-party)<br/>e.g. ghcr.io/kanywst/a2acode"]
    S2["Stage 2 · Wrap Image<br/>./node_builder/unisk-wrap.sh<br/>(inspects ENTRYPOINT/CMD,<br/>generates 6-line Dockerfile)<br/>→ unisk-coder:latest"]
    S3["Stage 3 · Deploy<br/>docker-compose.yml<br/>(1 clean service per node)"]

    S1 -->|"COPY /unisk-wrapper"| S2
    UP -->|"FROM base"| S2
    S2 -->|"image: unisk-coder:latest"| S3
```

### Two Packaging Workflows
1. **Wrapping third-party images locally or in scripts:**
   ```bash
   # Build wrapper base image once (or pull a released ghcr.io/.../unisk-wrapper:latest)
   docker build -t unisk-wrapper:latest ./node_wrapper

   # Wrap any A2A image into a single UniSK-ready container
   ./node_builder/unisk-wrap.sh \
     ghcr.io/inference-gateway/mock-agent:latest \
     unisk-mock-agent:latest \
     --upstream-port 8080 \
     --workspace-modes files
   ```
2. **First-party CI/CD dual-release:** keep your agent repo pure A2A (`my-agent:1.0`) and add a final CI job calling `unisk-wrap.sh --wrapper-image ghcr.io/<org>/unisk-wrapper:latest` to also publish `my-agent:1.0-unisk`.

> **Compatibility notes:**
> - `node_wrapper/Dockerfile` defaults to `RID=linux-x64` (glibc — Debian/Ubuntu/distroless). For **Alpine (musl)** base images, build once with `--build-arg RID=linux-musl-x64 -t unisk-wrapper:musl` and pass `--wrapper-image unisk-wrapper:musl`.
> - `node_wrapper` automatically normalizes A2A v0.3 AgentCards (synthesizing missing v1.0 fields such as `skills[].tags`, `supportedInterfaces[].protocolVersion`, and `defaultInputModes`/`defaultOutputModes`) and forwards Router calls on `/` to the upstream's advertised RPC path (`/` or `/a2a`).

### Example Deployment (`docker-compose.yml`)
```yaml
services:
  newrouter:
    image: unisk-router:latest
    ports:
      - "8080:8080"
    environment:
      AuthNode__BaseUrl: http://auth-node:8080
      RouterAuth__PrivateKeyPath: /data/router-signing.pem
      RouterAuth__RegistrationToken: ${ROUTER_REG_TOKEN}
      Database__Path: /data/router.db
    volumes:
      - router-data:/data

  coder-node:
    image: unisk-coder:latest
    depends_on:
      - newrouter
    environment:
      ROUTER_URL: http://newrouter:8080
      NODE_ID: coder-node
      NODE_PUBLIC_URL: http://coder-node:9000
      REGISTRATION_TOKEN: ${ROUTER_REG_TOKEN}
      # Native agent env vars are inherited automatically by the supervised A2A child:
      OPENROUTER_API_KEY: ${OPENROUTER_API_KEY}
```

---

## 5. Testing & Verification

| Suite | Command | What It Verifies |
|---|---|---|
| **Full .NET Solution** (`newrouter.Tests` + `NodeWrapper.Tests`) | `dotnet test Lernperiode-12.sln` | Router token crypto & JWKS, SQLite registry/routing persistence, MCP tools, wrapper JWKS/lifecycle/SSE/supervisor unit tests, and **live Kestrel Router-POV E2E tests** (root `/` & `/a2a` mock servers, cross-node token rejection, 2s TTL token renewal, eviction). |
| **Docker Blackbox E2E** (real third-party image) | `./node_wrapper/tests/blackbox/run_e2e.py` | Builds `unisk-wrapper`, wraps `ghcr.io/inference-gateway/mock-agent:latest` via `node_builder/unisk-wrap.sh`, boots Compose (`newrouter` + wrapped `mock-agent`), confirms `401` on direct unauthenticated calls, and runs real MCP `get_nodes` + `send_task` end-to-end. |
| **Auth Node** | `cd auth_node && dotnet test` | 60 integration tests (incl. the router contract) + 109-check stdlib Python blackbox spec test (see [auth_node/README.md](auth_node/README.md)). |
| **Interaction** (router + auth node + mock nodes) | `docker compose -f docker-compose.v2.yml --profile test run --rm tests` | Task ownership, re-registration, token rotation, SSRF and size limits, Origin checks, and the still-open known router issues as strict `xfail`s (see [STACK.md](STACK.md)). |
| **Mock A2A node** | `cd mock-a2a-node && python -m unittest test_node.py` | The test double: JWT checks incl. replay, re-registration with its secret, task lifecycle. |
| **Node builder** | `bash node_builder/tests/wrap_script_test.sh` | `unisk-wrap.sh` option validation and quoting (fake `docker`). |
