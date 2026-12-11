# UniSKv2 interaction tests

These tests check that the router, the Auth node and the mock A2A nodes work
together. They run against the live stack from
[`docker-compose.v2.yml`](../docker-compose.v2.yml), from inside its network.
Each component's own tests live next to its code (see [`STACK.md`](../STACK.md)).

```powershell
docker compose -f docker-compose.v2.yml up --build -d
docker compose -f docker-compose.v2.yml --profile test run --rm tests
```

| File | Covers |
|---|---|
| `test_router_auth.py` | Router ↔ Auth node: registration creates identities, permission filtering in `get_nodes` / `get_node`, grants and revocation taking effect on live tokens, deleted identities losing access at once, and every admin tool (including `confirm` and non-admin refusal) |
| `test_router_nodes.py` | Router ↔ A2A nodes: task ownership (a caller sees only their own tasks; neither a caller nor a node can take over someone else's task), ranking and capability filtering in `get_nodes`, registration (the one-time secret, re-registration with it, status codes for bad registrations, refused `hostUrl`s, oversized registrations, only JSON-RPC answers relayed), heartbeats (token renewal, spoofing), the router's JWKS, and `send_task` → `get_task` to completion. Also checks on the node's side that every call carried a valid ES256 token for that node, plus cancel, failed tasks, invoke permission and task routing, oversized answers and offline nodes |
| `test_coder_node.py` | The real coder node (`nodes/coder_node`), wrapped and registered: found by `get_nodes` with each of its capabilities, a non-blocking `send_task` with attachments and a `workspace.zip` that ends with `result.zip`, and git-mode tasks refused. Skipped unless `CODER_NODES` is set (`docker-compose.coder.yml` sets it); run the coders with `CODER_FAKE_WORKER=1` to test without a Claude account |
| `test_dev_node.py` | The DevNode (`nodes/dev_node`), wrapped and registered: found by `get_nodes` with `capability_filter="deploy"`, its card names the live URL, and it refuses tasks for other repos. Never deploys. Skipped unless `DEV_NODE` is set (`docker-compose.devnode.yml` sets it) |
| `test_known_router_issues.py` | Router bugs, written as the behaviour the spec asks for and marked `xfail(strict=True)`. Today they show as `xfailed`. Once one is fixed it shows as `XPASS`, which fails the run, as a reminder to delete its marker |

A healthy run ends with **`40 passed, 6 xfailed`**.

The tests create their callers (A4-style identities) directly at the Auth node.
The router can't hand out tokens yet: it has no login route, and it drops a
node's secret at registration. Each test gets a fresh identity and deletes it
afterwards, so runs don't affect each other.

## Calling the router yourself (Postman, frontend)

`get_token.py` logs in from inside the network and prints a token. Send it to
the router (`http://127.0.0.1:8080/mcp`) as `Authorization: Bearer <token>`:

```powershell
# admin token (valid 15 min)
docker compose -f docker-compose.v2.yml --profile test run --rm tests python get_token.py
# a new client identity with no permissions; prints its secret once, plus a token
docker compose -f docker-compose.v2.yml --profile test run --rm tests python get_token.py --new my-client
# a new token for it later
docker compose -f docker-compose.v2.yml --profile test run --rm tests python get_token.py --login my-client <secret>
docker compose -f docker-compose.v2.yml --profile test run --rm tests python get_token.py --grant my-client coder-1 coder-2
# send one prompt to a node and watch its steps (the live demo command)
docker compose -f docker-compose.v2.yml --profile test run --rm tests python send_prompt.py dev-node "Make a quiz page"
```
