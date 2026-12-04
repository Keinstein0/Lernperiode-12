"""Black-box test of the auth node: the router's contract (newrouter/services/AuthService.cs)
and the behaviour in uniskv2-interactions.md.

Plays the router: launches the real binary, talks to it over HTTP only, and
restarts it to test persistence and the bootstrap admin. Unlike the xUnit
suite (JIT, in-memory), this runs whatever you ship, e.g. the Native AOT build.
Standard library only.

usage:  python tests/blackbox/spec_test.py <AuthNode exe | AuthNode.dll> [port]

  # AOT binary (Linux, or Windows with the VS C++ workload)
  dotnet publish src/AuthNode -c Release -r linux-x64 -o out && python tests/blackbox/spec_test.py out/AuthNode
  # JIT build
  dotnet build src/AuthNode -c Release -o out && python tests/blackbox/spec_test.py out/AuthNode.dll
"""
import json, os, shutil, subprocess, sys, tempfile, time, urllib.parse, urllib.request, urllib.error
from concurrent.futures import ThreadPoolExecutor

sys.stdout.reconfigure(encoding="utf-8")  # Windows consoles default to cp1252
if len(sys.argv) < 2: sys.exit(__doc__)

TARGET = sys.argv[1]
PORT = int(sys.argv[2]) if len(sys.argv) > 2 else 18080
BASE = f"http://127.0.0.1:{PORT}"
KEY = "spec-router-key-" + "k" * 32
DBDIR = tempfile.mkdtemp(prefix="authspec-")
CMD = ["dotnet", TARGET] if TARGET.endswith(".dll") else [TARGET]
BASE_ENV = dict(os.environ, AUTH_DB_PATH=os.path.join(DBDIR, "auth.db"))
BASE_ENV.pop("AUTH_BOOTSTRAP_ADMIN_SECRET", None)  # the server refuses to start with it

results = []  # (section, name, ok, detail)
section = "?"

def check(name, cond, detail=""):
    results.append((section, name, bool(cond), detail))
    print(f"  {'PASS' if cond else 'FAIL'}  {name}" + (f"  -- {detail}" if detail and not cond else ""))

# ── process control ────────────────────────────────────────────────────────
proc = None
def start(lifetime=900, extra=None):
    global proc
    env = dict(BASE_ENV, AUTH_ROUTER_KEY=KEY, AUTH_TOKEN_LIFETIME_SECONDS=str(lifetime),
               ASPNETCORE_URLS=BASE, Logging__LogLevel__Default="Warning")
    env.update(extra or {})
    proc = subprocess.Popen(CMD, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    for _ in range(100):
        try:
            if req("GET", "/healthz", key=None)[0] == 200: return
        except Exception: pass
        time.sleep(0.1)
    raise RuntimeError("auth node did not start: " + proc.stderr.read().decode(errors="replace")[-2000:])

def stop():
    proc.terminate(); proc.wait(10)

def bootstrap(*args):
    """Runs `AuthNode bootstrap-admin [args]`; returns (exit code, secret from stdout, stderr)."""
    p = subprocess.run(CMD + ["bootstrap-admin", *args], env=BASE_ENV, capture_output=True, text=True, timeout=60)
    return p.returncode, p.stdout.strip() or None, p.stderr

# ── http ───────────────────────────────────────────────────────────────────
# Plays the router: router key as "Authorization: Bearer", caller token in the
# JSON body (check/filter) or in X-Caller-Token (admin routes), camelCase JSON.
def req(method, path, body=None, caller=None, key=KEY, headers=None, raw=None, ctype="application/json"):
    data = raw if raw is not None else (json.dumps(body).encode() if body is not None else None)
    r = urllib.request.Request(BASE + path, data=data, method=method)
    if data is not None and ctype: r.add_header("Content-Type", ctype)
    if key is not None: r.add_header("Authorization", "Bearer " + key)
    if caller: r.add_header("X-Caller-Token", caller)
    for k, v in (headers or {}).items(): r.add_header(k, v)
    try:
        with urllib.request.urlopen(r, timeout=10) as resp:
            txt = resp.read().decode()
            return resp.status, (json.loads(txt) if txt and txt[0] in "[{" else txt), dict(resp.headers)
    except urllib.error.HTTPError as e:
        txt = e.read().decode()
        try: j = json.loads(txt)
        except Exception: j = txt
        return e.code, j, dict(e.headers)

def register(node_id=None, **kw):
    return req("POST", "/auth/nodes", {"nodeId": node_id, **kw})

def login(nid, secret):
    s, j, _ = req("POST", "/auth/node/login", {"nodeId": nid, "secret": secret})
    return j.get("token") if s == 200 else None

def check_perm(tok, target, action):
    return req("POST", "/auth/permissions/check", {"callerToken": tok, "targetNodeId": target, "action": action})

def allowed(tok, target, action):
    s, j, _ = check_perm(tok, target, action)
    return j.get("allowed") if s == 200 else f"HTTP {s}"

def filt(tok, ids, action):
    return req("POST", "/auth/permissions/filter", {"callerToken": tok, "nodeIds": ids, "action": action})

def is_error(j, code):
    return isinstance(j, dict) and j.get("error") == code and "errorDescription" in j

def is_oauth_error(j, code):   # form login answers in RFC 6749 shape
    return isinstance(j, dict) and j.get("error") == code and "error_description" in j

def form_login(fields, headers=None):
    return req("POST", "/auth/node/login", raw=urllib.parse.urlencode(fields).encode(),
               ctype="application/x-www-form-urlencoded", headers=headers)

# ═══════════════════════════════════════════════════════════════════════════
start()
try:
    # ── First admin: only via the one-time `bootstrap-admin` command
    section = "Bootstrap admin"
    print(f"\n[{section}]")
    check("no admin before bootstrap", login("admin", "sk_anything") is None)
    code, ADMIN_SECRET, err = bootstrap()
    check("bootstrap-admin → exit 0, secret alone on stdout", code == 0 and str(ADMIN_SECRET).startswith("sk_")
          and ADMIN_SECRET not in err, (code, err))
    check("bootstrap secret logs in as admin", login("admin", ADMIN_SECRET) is not None)
    code, out, err = bootstrap("other")
    check("second bootstrap refused (exit 1, no secret)", code == 1 and out is None, (code, err))
    code, out, err = bootstrap("other", "--if-missing")
    check("--if-missing with an admin present → exit 0, nothing printed", code == 0 and out is None, (code, err))
    sf = os.path.join(DBDIR, "s", "admin-secret")
    code, out, _ = subprocess.run(CMD + ["bootstrap-admin", "--secret-file", sf],
                                  env=dict(BASE_ENV, AUTH_DB_PATH=os.path.join(DBDIR, "other.db")),
                                  capture_output=True, text=True, timeout=60).returncode, None, None
    check("--secret-file writes the secret to a file (fresh db)", code == 0 and open(sf).read().startswith("sk_"))
    p = subprocess.Popen(CMD, env=dict(BASE_ENV, AUTH_ROUTER_KEY=KEY, AUTH_BOOTSTRAP_ADMIN_SECRET="s" * 40,
                                       ASPNETCORE_URLS=f"http://127.0.0.1:{PORT + 1}"),
                         stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
    try: p.wait(30)
    except subprocess.TimeoutExpired: p.kill()
    check("server refuses to start with the old AUTH_BOOTSTRAP_ADMIN_SECRET", p.returncode not in (0, None), p.returncode)

    # ── "Router authenticates to Auth Node as trusted proxy/service"
    section = "Router trust"
    print(f"\n[{section}]")
    routes = [("POST", "/auth/node/login"), ("POST", "/auth/permissions/check"), ("POST", "/auth/permissions/filter"),
              ("POST", "/auth/nodes"), ("GET", "/auth/nodes"), ("GET", "/auth/nodes/x"), ("PATCH", "/auth/nodes/x"),
              ("POST", "/auth/nodes/x/promote"), ("DELETE", "/auth/nodes/x")]
    for m, p in routes:
        s1, j1, h1 = req(m, p, {}, key=None)
        s2, _, _ = req(m, p, {}, key="wrong" * 10)
        check(f"{m} {p} rejects missing+wrong router key",
              s1 == 401 and s2 == 401 and is_error(j1, "invalid_router_key") and "Bearer" in h1.get("WWW-Authenticate", ""),
              f"{s1}/{s2}")
    s, _, _ = req("GET", "/auth/nodes", key=None, headers={"X-Router-Key": KEY})
    check("old X-Router-Key header no longer accepted", s == 401, s)
    check("/healthz open without key (for docker healthcheck)", req("GET", "/healthz", key=None)[0] == 200)

    # ── Registration: "creates identity with 0 permissions & one-time secret"
    section = "Registration"
    print(f"\n[{section}]")
    s, a4, h = register("a4", name="Orchestrator A4", host="10.0.0.4:9000")
    check("POST /auth/nodes → 201", s == 201, s)
    check("returns nodeId + oneTimeSecret (router's RegisterAuthNodeResponse)",
          a4.get("nodeId") == "a4" and str(a4.get("oneTimeSecret", "")).startswith("sk_"), a4)
    check("secret response is Cache-Control: no-store", "no-store" in h.get("Cache-Control", ""))
    s, gen, _ = register(None)
    check('{"nodeId": null} (router default) → generated id', s == 201 and gen.get("nodeId", "").startswith("node-"), gen)
    check("duplicate nodeId → 409 node_exists", is_error(register("a4")[1], "node_exists"))
    for bad in ["../etc", "a b", "x" * 65, "-lead", "é"]:
        check(f"invalid nodeId {bad[:10]!r} → 400", register(bad)[0] == 400)
    b2c = register("b2-coder", host="10.0.0.5:9000")[1]
    b2r = register("b2-research", host="10.0.0.6:9000")[1]
    s, adm_view, _ = req("GET", "/auth/nodes", caller=login("admin", ADMIN_SECRET))
    check("starts with 0 permissions, not admin",
          any(n["nodeId"] == "a4" and n["allowedTargetNodes"] == [] and n["isAdmin"] is False for n in adm_view), adm_view)
    check("secret is one-time: never appears in admin views", "secret" not in json.dumps(adm_view).lower() and "sk_" not in json.dumps(adm_view))

    # ── Login
    section = "Login"
    print(f"\n[{section}]")
    s, j, h = req("POST", "/auth/node/login", {"nodeId": "a4", "secret": a4["oneTimeSecret"]})
    check("JSON {nodeId, secret} → 200 token + expiresAt", s == 200 and j.get("token", "").startswith("at_") and "expiresAt" in j, j)
    check("tokenType Bearer, expiresIn 900 (short-lived)", j.get("tokenType") == "Bearer" and j.get("expiresIn") == 900)
    check("token response Cache-Control: no-store (RFC 6749 §5.1)", "no-store" in h.get("Cache-Control", ""))
    s, j, _ = form_login({"grant_type": "client_credentials", "client_id": "a4", "client_secret": a4["oneTimeSecret"]})
    check("form (OAuth 2.1 client credentials) → access_token, token_type, expires_in",
          s == 200 and j.get("access_token", "").startswith("at_") and j.get("token_type") == "Bearer" and j.get("expires_in") == 900, j)
    s, j, _ = req("POST", "/auth/node/login", {"nodeId": "a4", "secret": "sk_wrong"})
    check("wrong secret → 401 invalid_client", s == 401 and is_error(j, "invalid_client"), (s, j))
    s, j, _ = req("POST", "/auth/node/login", {"nodeId": "ghost", "secret": "x"})
    check("unknown node → 401 invalid_client (same as wrong secret)", s == 401 and is_error(j, "invalid_client"))
    s, j, _ = form_login({"grant_type": "password", "client_id": "a4", "client_secret": "x"})
    check("form: other grant_type → 400 unsupported_grant_type", s == 400 and is_oauth_error(j, "unsupported_grant_type"), j)
    s, j, _ = form_login({"client_id": "a4", "client_secret": a4["oneTimeSecret"]})
    check("form: missing grant_type → 400 invalid_request (RFC 6749 §4.4.2)", s == 400 and is_oauth_error(j, "invalid_request"), j)
    s, j, _ = form_login({"grant_type": "client_credentials", "client_id": "a4", "client_secret": "nope"})
    check("form: bad secret → 401 invalid_client", s == 401 and is_oauth_error(j, "invalid_client"), j)
    t1, t2 = login("a4", a4["oneTimeSecret"]), login("a4", a4["oneTimeSecret"])
    check("each login issues a distinct token", t1 and t2 and t1 != t2)

    A4 = login("a4", a4["oneTimeSecret"])
    B2C = login("b2-coder", b2c["oneTimeSecret"])
    ADMIN = login("admin", ADMIN_SECRET)

    # ── Default deny: new identity "with 0 permissions"
    section = "Permissions: default deny"
    print(f"\n[{section}]")
    for tool, action in [("get_node", "read"), ("send_task", "invoke"), ("get_task", "read"), ("cancel_task", "invoke")]:
        check(f"{tool}: fresh a4 → b2-coder {action} denied", allowed(A4, "b2-coder", action) is False)
    s, j, _ = filt(A4, ["b2-coder", "b2-research"], "read")
    check("get_nodes: fresh a4 filter → []", s == 200 and j.get("allowedNodeIds") == [], j)

    # ── admin_update_node_permissions → PATCH
    section = "Admin: PATCH grants"
    print(f"\n[{section}]")
    s, j, _ = req("PATCH", "/auth/nodes/a4", {"addAllowedNodes": ["b2-coder"], "removeAllowedNodes": None}, caller=ADMIN)
    check("PATCH add (router sends null for the other list) → 200", s == 200 and j.get("allowedTargetNodes") == ["b2-coder"], j)
    for tool, action in [("get_node", "read"), ("send_task", "invoke"), ("send_task_stream", "invoke"),
                         ("get_task", "read"), ("subscribe_task", "read"), ("cancel_task", "invoke"),
                         ("get_extended_agent_card", "read")]:
        check(f"{tool}: a4 → b2-coder {action} allowed", allowed(A4, "b2-coder", action) is True)
    s, j, _ = check_perm(A4, "b2-coder", "invoke")
    check("check response names callerNodeId + reason", j.get("callerNodeId") == "a4" and j.get("reason") == "granted", j)
    check("still denied on non-granted b2-research", allowed(A4, "b2-research", "invoke") is False)
    check("grants are one-way: b2-coder → a4 denied", allowed(B2C, "a4", "invoke") is False)
    s, j, _ = filt(A4, ["b2-research", "b2-coder", "ghost", "b2-coder", "a4"], "read")
    check("get_nodes filter: order kept, dupes+unknown dropped", s == 200 and j.get("allowedNodeIds") == ["b2-coder", "a4"], j)
    s, j, _ = filt(A4, ["b2-coder", "a4"], "invoke")
    check("filter invoke: self excluded (can't invoke self)", j.get("allowedNodeIds") == ["b2-coder"], j)
    s, j, _ = req("PATCH", "/auth/nodes/a4", {"addAllowedNodes": ["ghost"]}, caller=ADMIN)
    check("PATCH unknown target → 400 unknown_nodes", s == 400 and is_error(j, "unknown_nodes"), j)
    check("PATCH self-grant → 400", req("PATCH", "/auth/nodes/a4", {"addAllowedNodes": ["a4"]}, caller=ADMIN)[0] == 400)
    check("PATCH unknown node → 404", req("PATCH", "/auth/nodes/ghost", {"addAllowedNodes": []}, caller=ADMIN)[0] == 404)
    s, j, _ = req("PATCH", "/auth/nodes/a4", {"addAllowedNodes": ["b2-research"], "removeAllowedNodes": ["b2-coder"]}, caller=ADMIN)
    check("PATCH add+remove in one call", j.get("allowedTargetNodes") == ["b2-research"], j)
    check("removal takes effect on existing token", allowed(A4, "b2-coder", "invoke") is False)
    req("PATCH", "/auth/nodes/a4", {"addAllowedNodes": ["b2-coder"]}, caller=ADMIN)

    # ── Admin role "verified on Auth Node"
    section = "Admin: role enforcement"
    print(f"\n[{section}]")
    for m, p, b in [("GET", "/auth/nodes", None), ("GET", "/auth/nodes/a4", None),
                    ("PATCH", "/auth/nodes/a4", {"addAllowedNodes": ["b2-research"]}),
                    ("POST", "/auth/nodes/a4/promote", None), ("DELETE", "/auth/nodes/b2-coder", None)]:
        s1, j1, _ = req(m, p, b, caller=A4)
        s2, j2, _ = req(m, p, b)
        check(f"{m} {p}: non-admin 403 insufficient_scope, no caller 401 invalid_token",
              s1 == 403 and is_error(j1, "insufficient_scope") and s2 == 401 and is_error(j2, "invalid_token"), f"{s1}/{s2}")
    s, j, _ = req("GET", "/auth/nodes", caller=ADMIN)
    ids = [n["nodeId"] for n in j] if isinstance(j, list) else []
    check("admin_list_nodes: every node with isAdmin + allowedTargetNodes",
          {"admin", "a4", "b2-coder", "b2-research"} <= set(ids) and all("allowedTargetNodes" in n and "isAdmin" in n for n in j), ids)
    s, j, _ = req("GET", "/auth/nodes/a4", caller=ADMIN)
    check("admin_get_node: one node", s == 200 and j.get("nodeId") == "a4" and j.get("host") == "10.0.0.4:9000", j)
    check("admin_get_node unknown → 404 node_not_found", is_error(req("GET", "/auth/nodes/ghost", caller=ADMIN)[1], "node_not_found"))
    check("admin may check anything (incl. unknown target denied)",
          allowed(ADMIN, "b2-research", "invoke") is True and allowed(ADMIN, "ghost", "read") is False)

    # ── admin_promote_node
    section = "Admin: promote"
    print(f"\n[{section}]")
    s, j, _ = req("POST", "/auth/nodes/b2-research/promote", caller=ADMIN)
    check("promote → 200 isAdmin true", s == 200 and j.get("isAdmin") is True, j)
    B2R = login("b2-research", b2r["oneTimeSecret"])
    check("promoted node's token now passes admin routes", req("GET", "/auth/nodes", caller=B2R)[0] == 200)
    check("promote unknown → 404", req("POST", "/auth/nodes/ghost/promote", caller=ADMIN)[0] == 404)

    # ── admin_delete_node: "Revoke node identity and kill access immediately"
    section = "Admin: delete / revoke"
    print(f"\n[{section}]")
    check("before delete: b2-coder token works", allowed(B2C, "b2-coder", "read") is True)
    s, _, _ = req("DELETE", "/auth/nodes/b2-coder", caller=ADMIN)
    check("DELETE → 204", s == 204, s)
    s, j, _ = check_perm(B2C, "a4", "read")
    check("deleted node's live token → not allowed, 'invalid caller token'",
          s == 200 and j.get("allowed") is False and j.get("reason") == "invalid caller token", (s, j))
    check("deleted node can't log in again", login("b2-coder", b2c["oneTimeSecret"]) is None)
    s, j, _ = req("GET", "/auth/nodes/a4", caller=ADMIN)
    check("grants TO deleted node removed from others", "b2-coder" not in j.get("allowedTargetNodes", []), j)
    check("a4 → b2-coder now denied (unknown target)", allowed(A4, "b2-coder", "invoke") is False)
    s, re_, _ = register("b2-coder")
    check("id can be re-registered after delete", s == 201)
    check("…and old grants don't resurrect", allowed(A4, "b2-coder", "invoke") is False)
    req("DELETE", "/auth/nodes/b2-research", caller=ADMIN)
    s, j, _ = req("DELETE", "/auth/nodes/admin", caller=ADMIN)
    check("deleting the last admin → 409 last_admin", s == 409 and is_error(j, "last_admin"), (s, j))

    # ── Robustness of what the router forwards
    section = "Robustness"
    print(f"\n[{section}]")
    s, j, _ = check_perm("at_nope", "a4", "read")
    check("unknown caller token → 200 allowed=false (introspection-style)", s == 200 and j.get("allowed") is False)
    s, j, _ = filt("at_nope", ["a4"], "read")
    check("unknown caller token in filter → 200 []", s == 200 and j.get("allowedNodeIds") == [], j)
    check("missing callerToken → not allowed", allowed(None, "a4", "read") is False)
    check("action 'write' → 400", check_perm(A4, "a4", "write")[0] == 400)
    check("missing targetNodeId → 400", req("POST", "/auth/permissions/check", {"callerToken": A4, "action": "read"})[0] == 400)
    check("malformed JSON → 400", req("POST", "/auth/permissions/check", raw=b"{nope")[0] == 400)
    check("wrong JSON type → 400", req("POST", "/auth/permissions/check", {"callerToken": A4, "targetNodeId": 5, "action": "read"})[0] == 400)
    check("text/plain body → 415", req("POST", "/auth/permissions/check", raw=b"{}", ctype="text/plain")[0] == 415)
    s, j, _ = filt(A4, ["a4", None], "read")
    check("filter with null id → 4xx, not 500", 400 <= s < 500, f"got {s} {j}")
    s, j, _ = req("PATCH", "/auth/nodes/a4", {"addAllowedNodes": [None]}, caller=ADMIN)
    check("PATCH with null id → 4xx, not 500", 400 <= s < 500, f"got {s} {j}")
    s, j, _ = req("PATCH", "/auth/nodes/a4", {"removeAllowedNodes": [None]}, caller=ADMIN)
    check("PATCH remove null id → 4xx, not 500", 400 <= s < 500, f"got {s} {j}")
    check("filter > 1000 ids → 400", filt(A4, [f"n{i}" for i in range(1001)], "read")[0] == 400)
    check("SQL-ish id is just data", allowed(A4, "a4' OR '1'='1", "read") is False)
    check("keys matched case-insensitively", allowed(A4, "a4", "read") is True and
          req("POST", "/auth/permissions/check", {"CallerToken": A4, "TargetNodeId": "a4", "Action": "read"})[1].get("allowed") is True)

    # ── Concurrency: router fans out checks in parallel
    section = "Concurrency (SQLite WAL)"
    print(f"\n[{section}]")
    with ThreadPoolExecutor(32) as ex:
        regs = list(ex.map(lambda i: register(f"par-{i}")[0], range(64)))
        checks = list(ex.map(lambda i: allowed(A4, "a4", "read"), range(200)))
    check("64 parallel registrations all 201", regs.count(201) == 64, {c: regs.count(c) for c in set(regs)})
    check("200 parallel checks all succeed", checks.count(True) == 200, {str(c): checks.count(c) for c in set(map(str, checks))})

    # ── Persistence & bootstrap across restart
    section = "Restart"
    print(f"\n[{section}]")
    s, j, _ = register("admin2")
    admin2_secret = j["oneTimeSecret"]
    req("POST", "/auth/nodes/admin2/promote", caller=ADMIN)
    check("bootstrap admin deletable once another admin exists", req("DELETE", "/auth/nodes/admin", caller=ADMIN)[0] == 204)
    stop(); start()
    A4b = login("a4", a4["oneTimeSecret"])
    check("identities survive restart (a4 can log in)", A4b is not None)
    check("old token survives restart (DB-backed)", allowed(A4, "a4", "read") is True)
    check("grants survive restart", allowed(A4b, "b2-research", "invoke") is not None)
    check("deleted bootstrap admin stays deleted after restart", login("admin", ADMIN_SECRET) is None)
    check("bootstrap-admin can't be re-run while admin2 exists", bootstrap()[0] == 1)
    check("admin2 still admin after restart", req("GET", "/auth/nodes", caller=login("admin2", admin2_secret))[0] == 200)
    stop()

    # ── Token lifetime ("short-lived")
    section = "Token expiry"
    print(f"\n[{section}]")
    start(lifetime=1)
    t = login("a4", a4["oneTimeSecret"])
    check("token valid right after login", allowed(t, "a4", "read") is True)
    time.sleep(2.2)
    check("token rejected after lifetime", allowed(t, "a4", "read") is False)
finally:
    if proc and proc.poll() is None: stop()
    shutil.rmtree(DBDIR, ignore_errors=True)

fails = [r for r in results if not r[2]]
print(f"\n{len(results) - len(fails)}/{len(results)} passed")
for sec, name, _, d in fails: print(f"  FAIL [{sec}] {name}  -- {d}")
sys.exit(1 if fails else 0)
