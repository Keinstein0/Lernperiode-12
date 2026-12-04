using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc;

namespace AuthNode;

/// <summary>
/// The HTTP API, shaped to what the router (newrouter/services/AuthService.cs) sends:
///
///   Authorization: Bearer &lt;AUTH_ROUTER_KEY&gt;   on every /auth request (the router's ServiceToken)
///   callerToken in the JSON body                  check / filter: whose permissions are asked about
///   X-Caller-Token: &lt;token&gt;                    admin routes: who is asking
///
/// JSON is camelCase with the router's field names.
/// </summary>
internal static class Endpoints
{
    public const string CallerHeader = "X-Caller-Token";

    public static void Map(WebApplication app)
    {
        app.MapGet("/healthz", () => TypedResults.Text("ok"));

        // Everything under /auth is only for the router.
        var auth = app.MapGroup("/auth").AddEndpointFilter(RequireRouterKey);

        auth.MapPost("/node/login", Login);
        auth.MapPost("/permissions/check", Check);
        auth.MapPost("/permissions/filter", Filter);
        auth.MapPost("/nodes", Register);
        auth.MapGet("/nodes", ListNodes);
        auth.MapGet("/nodes/{nodeId}", GetNode);
        auth.MapPatch("/nodes/{nodeId}", UpdatePermissions);
        auth.MapPost("/nodes/{nodeId}/promote", Promote);
        auth.MapDelete("/nodes/{nodeId}", DeleteNode);
    }

    // ── Node Auth ───────────────────────────────────────────────────────────

    /// <summary>
    /// Exchanges a node's id + secret for a short-lived token. Two forms:
    ///   JSON  {"nodeId", "secret"}                                  -> LoginResponse (camelCase)
    ///   form  grant_type=client_credentials&amp;client_id&amp;client_secret -> OAuth 2.1 token response
    /// </summary>
    private static async Task<IResult> Login(HttpRequest req, Store store, AuthOptions opt)
    {
        if (req.HasFormContentType)
        {
            var form = await req.ReadFormAsync();
            var grantType = form["grant_type"].ToString();
            if (grantType.Length == 0)
                return OAuthFail(400, "invalid_request", "grant_type is required (use \"client_credentials\")");
            if (grantType != "client_credentials")
                return OAuthFail(400, "unsupported_grant_type", "Only client_credentials is supported");
            var id = form["client_id"].ToString();
            var secret = form["client_secret"].ToString();
            if (id.Length == 0 || secret.Length == 0)
                return OAuthFail(400, "invalid_request", "client_id and client_secret are required");
            if (!Authenticate(store, id, secret))
                return OAuthFail(401, "invalid_client", "Unknown client or wrong secret");

            var (token, _) = IssueToken(store, opt, id, req);
            return TypedResults.Json(new OAuthTokenResponse(token, "Bearer", (int)opt.TokenLifetime.TotalSeconds),
                AuthJsonContext.Default.OAuthTokenResponse);
        }

        var (body, error) = await ReadJson(req, AuthJsonContext.Default.LoginRequest);
        if (error is not null) return error;
        if (string.IsNullOrEmpty(body!.NodeId) || string.IsNullOrEmpty(body.Secret))
            return Error(400, "invalid_request", "nodeId and secret are required");
        if (!Authenticate(store, body.NodeId, body.Secret))
            return Error(401, "invalid_client", "Unknown node or wrong secret");

        var (jsonToken, expiresAt) = IssueToken(store, opt, body.NodeId, req);
        return TypedResults.Json(
            new LoginResponse(jsonToken, "Bearer", expiresAt, (int)opt.TokenLifetime.TotalSeconds, body.NodeId),
            AuthJsonContext.Default.LoginResponse);
    }

    private static bool Authenticate(Store store, string nodeId, string secret) =>
        store.GetSecretHash(nodeId) is { } stored && Security.Matches(secret, stored);

    private static (string Token, DateTimeOffset ExpiresAt) IssueToken(Store store, AuthOptions opt, string nodeId, HttpRequest req)
    {
        var token = Security.NewAccessToken();
        var expiresAt = DateTimeOffset.UtcNow + opt.TokenLifetime;
        store.SaveToken(Security.Hash(token), nodeId, expiresAt);
        req.HttpContext.Response.Headers.CacheControl = "no-store";   // RFC 6749 §5.1
        return (token, expiresAt);
    }

    // ── Permissions ─────────────────────────────────────────────────────────

    /// <summary>
    /// "May the holder of callerToken do action on targetNodeId?" An unknown,
    /// expired or revoked callerToken is a "no" (200, allowed=false), not an
    /// error: the router's own request is fine, like OAuth token introspection.
    /// </summary>
    private static async Task<IResult> Check(HttpRequest req, Store store)
    {
        var (body, error) = await ReadJson(req, AuthJsonContext.Default.CheckRequest);
        if (error is not null) return error;
        if (string.IsNullOrEmpty(body!.TargetNodeId)) return Error(400, "invalid_request", "targetNodeId is required");
        if (!IsAction(body.Action)) return Error(400, "invalid_request", "action must be \"read\" or \"invoke\"");

        var caller = ResolveToken(body.CallerToken, store);
        if (caller is null)
            return TypedResults.Json(new CheckResponse(false, "invalid caller token", null),
                AuthJsonContext.Default.CheckResponse);

        var (allowed, reason) = Decide(caller.Value, store.GetGrants(caller.Value.NodeId),
            store.ExistingNodeIds([body.TargetNodeId]).Count == 1, body.TargetNodeId, body.Action!);
        return TypedResults.Json(new CheckResponse(allowed, reason, caller.Value.NodeId),
            AuthJsonContext.Default.CheckResponse);
    }

    private static async Task<IResult> Filter(HttpRequest req, Store store)
    {
        var (body, error) = await ReadJson(req, AuthJsonContext.Default.FilterRequest);
        if (error is not null) return error;
        if (body!.NodeIds is null) return Error(400, "invalid_request", "nodeIds is required");
        if (ContainsNull(body.NodeIds)) return Error(400, "invalid_request", "nodeIds must not contain null");
        if (body.NodeIds.Count > 1000) return Error(400, "invalid_request", "At most 1000 nodeIds per call");
        if (!IsAction(body.Action)) return Error(400, "invalid_request", "action must be \"read\" or \"invoke\"");

        var caller = ResolveToken(body.CallerToken, store);
        if (caller is null)
            return TypedResults.Json(new FilterResponse([], null), AuthJsonContext.Default.FilterResponse);

        var grants = store.GetGrants(caller.Value.NodeId);
        var existing = store.ExistingNodeIds(body.NodeIds);
        var allowed = body.NodeIds.Distinct()
            .Where(id => Decide(caller.Value, grants, existing.Contains(id), id, body.Action!).Allowed)
            .ToList();
        return TypedResults.Json(new FilterResponse(allowed, caller.Value.NodeId),
            AuthJsonContext.Default.FilterResponse);
    }

    /// <summary>
    /// The access rule. Grants cover both actions; admins may do anything;
    /// a node may read (not invoke) itself; unknown targets are always denied.
    /// </summary>
    internal static (bool Allowed, string Reason) Decide(
        (string NodeId, bool IsAdmin) caller, HashSet<string> grants, bool targetExists, string target, string action)
    {
        if (!targetExists) return (false, "unknown target node");
        if (caller.IsAdmin) return (true, "admin");
        if (target == caller.NodeId) return action == "read" ? (true, "self") : (false, "a node cannot invoke itself");
        return grants.Contains(target) ? (true, "granted") : (false, "no permission for this target");
    }

    // ── Registration ────────────────────────────────────────────────────────

    /// <summary>
    /// Called by the router when a node registers. Creates the identity with
    /// no permissions and returns its one-time secret.
    /// </summary>
    private static async Task<IResult> Register(HttpRequest req, Store store)
    {
        var body = new RegisterRequest(null);
        if (req.ContentLength is > 0 || req.HasJsonContentType())
        {
            var (parsed, error) = await ReadJson(req, AuthJsonContext.Default.RegisterRequest);
            if (error is not null) return error;
            body = parsed!;
        }
        if (body.NodeId is not null && !Security.IsValidNodeId(body.NodeId))
            return Error(400, "invalid_request", "nodeId may contain letters, digits, '.', '_' and '-' (max 64)");
        if (body.Name is { Length: > 256 } || body.Host is { Length: > 512 })
            return Error(400, "invalid_request", "name (max 256) or host (max 512) too long");

        var secret = Security.NewClientSecret();
        var nodeId = body.NodeId;
        if (nodeId is null)
        {
            // generated id; retry on the (astronomically unlikely) collision
            do nodeId = Security.NewNodeId();
            while (!store.CreateNode(nodeId, body.Name, body.Host, Security.Hash(secret), isAdmin: false));
        }
        else if (!store.CreateNode(nodeId, body.Name, body.Host, Security.Hash(secret), isAdmin: false))
        {
            return Error(409, "node_exists", $"Node '{nodeId}' is already registered");
        }

        req.HttpContext.Response.Headers.CacheControl = "no-store";
        return TypedResults.Json(new RegisterResponse(nodeId, secret),
            AuthJsonContext.Default.RegisterResponse, statusCode: 201);
    }

    // ── Admin (caller in X-Caller-Token) ────────────────────────────────────

    private static IResult ListNodes(HttpRequest req, Store store)
    {
        if (RequireAdmin(req, store) is { } denied) return denied;
        return TypedResults.Json(store.ListNodes().Select(n => n.ToView()).ToList(),
            AuthJsonContext.Default.ListNodeView);
    }

    private static IResult GetNode(HttpRequest req, Store store, [FromRoute] string nodeId)
    {
        if (RequireAdmin(req, store) is { } denied) return denied;
        return store.GetNode(nodeId) is { } node ? NodeResult(node) : NotFound(nodeId);
    }

    private static async Task<IResult> UpdatePermissions(HttpRequest req, Store store, [FromRoute] string nodeId)
    {
        if (RequireAdmin(req, store) is { } denied) return denied;
        var (body, error) = await ReadJson(req, AuthJsonContext.Default.UpdatePermissionsRequest);
        if (error is not null) return error;
        if (store.GetNode(nodeId) is null) return NotFound(nodeId);

        var add = body!.AddAllowedNodes ?? [];
        var remove = body.RemoveAllowedNodes ?? [];
        if (ContainsNull(add) || ContainsNull(remove))
            return Error(400, "invalid_request", "addAllowedNodes / removeAllowedNodes must not contain null");
        if (add.Contains(nodeId)) return Error(400, "invalid_request", "A node can't be granted access to itself");
        var unknown = add.Except(store.ExistingNodeIds(add)).ToList();
        if (unknown.Count > 0) return Error(400, "unknown_nodes", "Unknown node ids: " + string.Join(", ", unknown));

        store.UpdateGrants(nodeId, add, remove);
        return NodeResult(store.GetNode(nodeId)!);
    }

    private static IResult Promote(HttpRequest req, Store store, [FromRoute] string nodeId)
    {
        if (RequireAdmin(req, store) is { } denied) return denied;
        return store.SetAdmin(nodeId) ? NodeResult(store.GetNode(nodeId)!) : NotFound(nodeId);
    }

    /// <summary>Revokes the identity: its tokens stop working on the very next call.</summary>
    private static IResult DeleteNode(HttpRequest req, Store store, [FromRoute] string nodeId)
    {
        if (RequireAdmin(req, store) is { } denied) return denied;
        var node = store.GetNode(nodeId);
        if (node is null) return NotFound(nodeId);
        if (node.IsAdmin && store.CountAdmins() == 1)
            return Error(409, "last_admin", "Refusing to delete the last admin; promote another node first");
        store.DeleteNode(nodeId);
        return TypedResults.NoContent();
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    /// <summary>Only the router may call /auth: it sends AUTH_ROUTER_KEY as a bearer token.</summary>
    private static ValueTask<object?> RequireRouterKey(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var opt = ctx.HttpContext.RequestServices.GetRequiredService<AuthOptions>();
        var ok = AuthenticationHeaderValue.TryParse(ctx.HttpContext.Request.Headers.Authorization, out var h)
                 && "Bearer".Equals(h.Scheme, StringComparison.OrdinalIgnoreCase)
                 && !string.IsNullOrEmpty(h.Parameter)
                 && Security.EqualsConstantTime(h.Parameter, opt.RouterKey);
        if (!ok)
        {
            ctx.HttpContext.Response.Headers.WWWAuthenticate = "Bearer realm=\"auth-node\"";
            return ValueTask.FromResult<object?>(
                Error(401, "invalid_router_key", "Missing or wrong router key (Authorization: Bearer <AUTH_ROUTER_KEY>)"));
        }
        return next(ctx);
    }

    /// <summary>The node a live token belongs to, or null if unknown/expired/revoked.</summary>
    private static (string NodeId, bool IsAdmin)? ResolveToken(string? token, Store store) =>
        string.IsNullOrEmpty(token) ? null : store.ResolveToken(Security.Hash(token));

    private static IResult? RequireAdmin(HttpRequest req, Store store)
    {
        var caller = ResolveToken(req.Headers[CallerHeader].ToString(), store);
        if (caller is null)
            return Error(401, "invalid_token", $"Missing, unknown, expired or revoked {CallerHeader}");
        return caller.Value.IsAdmin ? null : Error(403, "insufficient_scope", "Admin rights required");
    }

    private static async Task<(T? Body, IResult? Error)> ReadJson<T>(HttpRequest req, JsonTypeInfo<T> type)
        where T : class
    {
        if (!req.HasJsonContentType())
            return (null, Error(415, "invalid_request", "Content-Type must be application/json"));
        try
        {
            var body = await JsonSerializer.DeserializeAsync(req.Body, type, req.HttpContext.RequestAborted);
            return body is null ? (null, Error(400, "invalid_request", "Empty JSON body")) : (body, null);
        }
        catch (JsonException e)
        {
            return (null, Error(400, "invalid_request", "Malformed JSON: " + e.Message));
        }
    }

    private static bool IsAction(string? action) => action is "read" or "invoke";

    /// <summary>JSON can put null into a List&lt;string&gt; despite the type; SQLite would then throw (500).</summary>
    private static bool ContainsNull(List<string> ids) => ids.Exists(id => id is null);

    private static IResult NodeResult(NodeRecord node) =>
        TypedResults.Json(node.ToView(), AuthJsonContext.Default.NodeView);

    private static IResult NotFound(string nodeId) => Error(404, "node_not_found", $"No node '{nodeId}'");

    private static IResult Error(int status, string error, string description) =>
        TypedResults.Json(new ErrorResponse(error, description), AuthJsonContext.Default.ErrorResponse,
            statusCode: status);

    private static IResult OAuthFail(int status, string error, string description) =>
        TypedResults.Json(new OAuthError(error, description), AuthJsonContext.Default.OAuthError,
            statusCode: status);
}
