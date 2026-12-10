# UniSK frontend

SvelteKit operator UI for UniSKv2. It talks to the router's MCP endpoint (`/mcp`) only,
with the official MCP TypeScript SDK. The same code works against the real router
(`newrouter/`) and the in-memory mock (`mock-mcp-server/`).

## Pages

| Route | What it does | Router tools |
|---|---|---|
| `/login` | Connect to the router (MCP URL + caller token) or the local mock | `tools/list`, `get_nodes` |
| `/` | Projects (browser-local groups of conversations and tasks) | – |
| `/projects/[project]/conversation` | Chat with agents; every message is an A2A task, follow-ups stay in the project's context, questions (`input-required`) are answered in place | `get_nodes`, `send_task`, `get_task` |
| `/projects/[project]/tasks` | The project's tasks with details, answer, cancel, report | `get_task`, `send_task`, `cancel_task` |
| `/agents`, `/agents/[agent]` | Nodes you may use, ranked by a task description; AgentCard, skills, extended card | `get_nodes`, `get_node`, `get_extended_agent_card` |
| `/tasks` | All tasks started from this browser; new task with agent suggestion | `send_task`, `get_task`, `cancel_task` |
| `/admin` | Identities and one-way permissions (admin callers only) | `admin_*` |
| `/settings` | Polling interval, compact mode, connection test | `tools/list` |

## Run

### Against the mock (no backend needed)

```sh
cd mock-mcp-server && npm install && npm run dev   # http://localhost:3333/mcp
cd frontend && npm ci && npm run dev               # http://localhost:5173
```

Sign in with **Local mock**. Send a message containing `?` to get a question back, or `fail`
to see a failed task (see `mock-mcp-server/README.md`).

### Against the router

```sh
python scripts/make_env.py
docker compose -f docker-compose.v2.yml --profile ui up --build -d   # stack + frontend
docker compose -f docker-compose.v2.yml --profile test run --rm tests python get_token.py
```

Open http://localhost:5173, choose **Router**, keep the endpoint `/mcp` and paste the token
(valid 15 minutes). That token belongs to the bootstrap admin: it can manage permissions
on `/admin`. A token for a normal caller (`get_token.py --new my-client`) starts with no
permissions; grant it nodes on `/admin` first.

Running `npm run dev` outside Docker proxies `/mcp` to `ROUTER_URL`
(default `http://localhost:8080`). The router checks the browser's `Origin` header, so
`http://localhost:5173` must be in `Mcp__AllowedOrigins` (already set in `docker-compose.v2.yml`).

| Env var | Default | Used for |
|---|---|---|
| `ROUTER_URL` | `http://localhost:8080` | Target of the `/mcp` dev proxy (`vite.config.ts`) |
| `VITE_ROUTER_MCP_URL` | `/mcp` | Router endpoint prefilled on the login page |
| `VITE_MOCK_MCP_URL` | `http://localhost:3333/mcp` | Mock endpoint prefilled on the login page |

## Code

- `src/lib/router/client.ts`: one shared MCP client; parses results from both servers
  (the mock's `structuredContent`, the router's JSON text and `{ result }` wrappers) and
  turns errors into readable messages.
- `src/lib/router/nodes.ts`, `tasks.ts`, `admin.ts`: tool wrappers that normalize the
  router's and the mock's shapes (A2A v0.3 states like `input-required` and v1 states like
  `TASK_STATE_INPUT_REQUIRED`).
- `src/lib/router/projects.ts`, task index in `tasks.ts`: browser-local data.

## Limits (need backend work first)

- **Login:** the router has no login route, so tokens come from `get_token.py`. The token is
  kept in `sessionStorage` and lost when the tab closes.
- **Task list:** the router has no `get_tasks` yet, so `/tasks` lists the tasks started from
  this browser (the mock's `get_tasks` is merged in when it exists).
- **Projects** are not stored on the router; they live in `localStorage`.
- **Streaming:** `send_task_stream` / `subscribe_task` are not used; open tasks are polled
  with `get_task` (interval in Settings).
- **Error details:** the router currently reports most tool errors as
  "An error occurred invoking '…'" (tracked in `integration_tests/test_known_router_issues.py`),
  so the UI can only list the likely causes.

## Checks

```sh
npm run check   # svelte-check + TypeScript
npm run build
```
