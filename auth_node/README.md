# UniSKv2 Auth node

Keeps track of **who every node is** and **which nodes it may use**, and hands
out short-lived tokens. Only the router ever talks to it.

- ASP.NET Core 10 minimal API, compiled with **Native AOT** to a single native
  binary. Zero trim/AOT warnings, and the build fails if one ever appears.
- **SQLite** through plain ADO.NET (`Microsoft.Data.Sqlite`), with hand-written
  SQL and manual mapping, so no reflection. JSON uses source generation.
- About 39 MB as a Docker image and about 10 MB of memory at idle.

```
auth_node/
├── src/AuthNode/
│   ├── Program.cs     startup, bootstrap admin, expired-token cleanup
│   ├── Endpoints.cs   all routes and the permission rule (Decide)
│   ├── Store.cs       SQLite schema + queries
│   ├── Security.cs    secret/token generation, hashing, settings
│   └── Models.cs      request/response records + source-generated JSON
├── tests/AuthNode.Tests/   60 integration tests (real app, real SQLite), incl. the router contract
├── tests/blackbox/         109 checks against the real binary over HTTP (stdlib Python)
└── Dockerfile
```

## Run it

In the full stack it's started by [`docker-compose.v2.yml`](../docker-compose.v2.yml) (see [`STACK.md`](../STACK.md)).
On its own:

```powershell
# locally
cd auth_node
$env:AUTH_ROUTER_KEY = "<random, 32+ chars>"
dotnet run --project src/AuthNode -- bootstrap-admin   # once: prints the first admin's secret
dotnet run --project src/AuthNode

# tests
dotnet test
dotnet build src/AuthNode -c Release -o out; python tests/blackbox/spec_test.py out/AuthNode.dll

# Docker (native AOT build inside)
docker build -t unisk-auth .
docker run --rm -v auth-data:/data unisk-auth bootstrap-admin   # once
docker run -p 8080:8080 -v auth-data:/data -e AUTH_ROUTER_KEY=... unisk-auth
```

Needs a .NET 10 SDK of 10.0.404 or newer. 10.0.402 ships an ILCompiler with a
known vulnerability, and with warnings treated as errors the restore fails.

| Variable | Default | Meaning |
|---|---|---|
| `AUTH_ROUTER_KEY` | **required** (32+ chars) | Shared secret; the router sends it as `Authorization: Bearer` (its `AuthNode:ServiceToken`) |
| `AUTH_TOKEN_LIFETIME_SECONDS` | `900` | How long an access token lives |
| `AUTH_DB_PATH` | `data/auth.db` (`/data/auth.db` in Docker) | SQLite file |
| `ASPNETCORE_HTTP_PORTS` | `8080` in Docker | Listen port |

Commands besides the server:

| Command | What it does |
|---|---|
| `AuthNode bootstrap-admin [nodeId] [--if-missing] [--secret-file <path>]` | Creates the first admin (only on a database without one). `--if-missing`: exit 0 if an admin exists, so it can run on every start. `--secret-file`: write the secret there (mode 600) instead of stdout |
| `AuthNode healthcheck` | Exit 0 if `/healthz` answers; for Docker `HEALTHCHECK` (the image has no shell or curl) |

## How the router talks to it

The contract is the router's: [`newrouter/services/AuthService.cs`](../newrouter/services/AuthService.cs)
and [`newrouter/models/NodePermissionModel.cs`](../newrouter/models/NodePermissionModel.cs).
`tests/AuthNode.Tests/RouterContractTests.cs` reads every answer into copies of
those router types, the way the router does, so drift shows up as a failing test.

| | Where | What |
|---|---|---|
| Router key | `Authorization: Bearer <AUTH_ROUTER_KEY>` on every `/auth` request | Proves the request comes from the router. Otherwise `401 invalid_router_key` |
| Caller token, check/filter | `callerToken` in the JSON body | Whose permissions are being asked about |
| Caller token, admin routes | `X-Caller-Token` header | Who is asking (must be an admin) |

JSON is **camelCase** with the router's field names, and incoming keys are
matched case-insensitively. Errors look like `{"error": "invalid_token", "errorDescription": "..."}`.
The one exception is the OAuth form login, which answers in RFC 6749 shape (`access_token`, `error_description`).

## Endpoints

### Registration: `POST /auth/nodes`
The router calls this when a node registers. The identity starts with **no permissions**.
```jsonc
// request (all optional; nodeId is generated when null, which is what the router sends if the node didn't pick one)
{ "nodeId": "b2-coder", "name": "Code node", "host": "10.0.0.5:9000" }
// 201
{ "nodeId": "b2-coder", "oneTimeSecret": "sk_..." }
```
The secret is shown **only here**; the auth node stores just its SHA-256 hash.
A duplicate `nodeId` gets `409 node_exists`.

### Login: `POST /auth/node/login`
```jsonc
// JSON (the router's AuthLoginRequest)
{ "nodeId": "b2-coder", "secret": "sk_..." }
// 200
{ "token": "at_...", "tokenType": "Bearer", "expiresAt": "2026-12-04T09:15:00+00:00", "expiresIn": 900, "nodeId": "b2-coder" }
```
OAuth 2.1 clients can use a form instead: `grant_type=client_credentials&client_id=…&client_secret=…`
answers `{"access_token", "token_type", "expires_in"}`. HTTP Basic client
authentication isn't supported, because `Authorization` carries the router key.
Wrong or unknown credentials get `401 invalid_client`.

### `POST /auth/permissions/check`
```jsonc
{ "callerToken": "at_...", "targetNodeId": "b2-coder", "action": "invoke" }   // action: "read" | "invoke"
// 200
{ "allowed": true, "reason": "granted", "callerNodeId": "a4" }
```
An unknown, expired or revoked `callerToken` is a **no**, not an error:
`200 {"allowed": false, "reason": "invalid caller token", "callerNodeId": null}`.
The router's own request is valid, and only the caller isn't, like OAuth token introspection.

### `POST /auth/permissions/filter`
```jsonc
{ "callerToken": "at_...", "nodeIds": ["b2-coder", "b2-research", "ghost"], "action": "read" }
// 200: only the allowed ones, in the order given, without duplicates ([] for an invalid caller token)
{ "allowedNodeIds": ["b2-coder"], "callerNodeId": "a4" }
```

### Admin routes (`X-Caller-Token` must belong to an admin)
| Route | Body | Result |
|---|---|---|
| `GET /auth/nodes` | — | All nodes: `nodeId`, `name`, `host`, `isAdmin`, `allowedTargetNodes`, `createdAt` |
| `GET /auth/nodes/{nodeId}` | — | One node, or `404 node_not_found` |
| `PATCH /auth/nodes/{nodeId}` | `{"addAllowedNodes": ["b2-coder"], "removeAllowedNodes": null}` | The updated node. Unknown targets get `400 unknown_nodes` |
| `POST /auth/nodes/{nodeId}/promote` | — | The node, now `isAdmin: true` |
| `DELETE /auth/nodes/{nodeId}` | — | `204`. Its tokens die **immediately**, and every grant from or to it is removed |

A missing or dead caller token gets `401 invalid_token`, and a non-admin gets
`403 insufficient_scope`. Deleting the last remaining admin is refused with
`409 last_admin`, so you can't lock yourself out.

`GET /healthz` returns `ok` and needs no key.

## The permission rule

All of it lives in `Endpoints.Decide`:

1. An unknown target is **denied**.
2. An admin is **allowed** everything.
3. A node may **read** itself, but not invoke itself.
4. A grant from `PATCH` allows **both** `read` and `invoke` on that target.
   Grants are one-way: A → B doesn't let B reach A.
5. Anything else is **denied**.

## Design choices

- **Why not MongoDB:** the MongoDB C# driver doesn't support Native AOT. Its
  BSON serialization uses reflection, and MongoDB closed the AOT ticket as
  "Won't Fix". SQLite through plain SQL has no reflection at all, and it's
  a single file, which suits a service with three small tables.
- **Tokens:** they're random strings that are looked up in the database, not
  JWTs. That's what makes `DELETE` take effect on the very next call; a JWT
  would stay valid until it expired. Only the router validates tokens, by
  calling `check` and `filter`, so the extra lookup costs nothing.
- **Hashing:** secrets and tokens are 256-bit random values stored as SHA-256
  hashes and compared in constant time. A copied database holds no usable
  credential.
- **The bootstrap admin:** every node starts with zero permissions, and only
  an admin can grant any, so the first admin is created out of band with
  `AuthNode bootstrap-admin [nodeId]` (default `admin`). It only works on a
  database with **no admin at all**, generates the secret itself and prints it
  once (alone on stdout, so it can be captured), so it can't be re-run to take
  over a running system. The server itself never creates admins, and there is
  no admin secret in the environment that could be used over the network.
  Running the command needs access to the database volume, which already means
  full control. Log in with that secret, promote a real admin node, then delete
  the bootstrap admin. The old `AUTH_BOOTSTRAP_ADMIN_SECRET` variable makes the
  server refuse to start, so a leftover copy in `.env` gets noticed. In the
  compose stack, `bootstrap-admin --if-missing --secret-file` runs before every
  start and stores the secret in the `admin-secret` volume instead of the logs.

## Not built in (yet)

- **TLS:** the router↔auth link is plain HTTP, so keep the Auth node on the
  internal network (no published port in compose), or put a TLS proxy in front.
- **Per-action grants:** a grant currently covers both `read` and `invoke`.
  The API already takes `action`, so splitting them later only touches
  `Decide` and the `grants` table.
- **Rate limiting on login:** brute-forcing is pointless against 256-bit
  secrets, but a limit would cut down log noise from misbehaving clients.
