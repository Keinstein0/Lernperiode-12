using System.Net;
using Microsoft.AspNetCore.Mvc;
using newrouter.models;
using newrouter.services;

namespace newrouter.routes.httpNodeLifecycle;

public static class NodeLifecycleRoutes
{
    /// <summary>
    /// Caps the size of a registration (agent card and all) at Registry:MaxRegistrationBytes
    /// (default 256 KiB): every get_nodes call reads every stored card. Must run before the endpoint.
    /// </summary>
    public static IApplicationBuilder UseRegistrationSizeLimit(this IApplicationBuilder app)
    {
        var max = app.ApplicationServices.GetRequiredService<IConfiguration>()
            .GetValue("Registry:MaxRegistrationBytes", 256L * 1024);
        return app.Use(async (ctx, next) =>
        {
            if (HttpMethods.IsPost(ctx.Request.Method) &&
                ctx.Request.Path.Equals("/nodes/register", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.Request.ContentLength > max)
                {
                    ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    await ctx.Response.WriteAsJsonAsync(new { error = $"Registration is larger than {max} bytes." });
                    return;
                }

                // chunked bodies: Kestrel stops reading past the limit
                var feature = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
                if (feature is { IsReadOnly: false })
                {
                    feature.MaxRequestBodySize = max;
                }
            }

            await next();
        });
    }

    public static IEndpointRouteBuilder MapNodeLifecycleEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/.well-known/jwks.json", (IRouterTokenService tokenService) =>
            TypedResults.Content(tokenService.GetJwksJson(), "application/json"));

        var group = app.MapGroup("/nodes");

        group.MapPost("/register", RegisterAsync);
        group.MapPost("/heartbeat", HeartbeatAsync);

        return app;
    }

    private static async Task<IResult> RegisterAsync(
        HttpContext httpContext,
        [FromBody] RegisterNodeRequest request,
        IAuthService authService,
        IRouterTokenService tokenService,
        INodeRegistryService registry,
        IEmbeddingService embeddingService,
        IConfiguration configuration,
        CancellationToken ct)
    {
        // An empty token means open registration, which the router only starts with when
        // RouterAuth:AllowOpenRegistration is set (RouterStartupChecks).
        var expectedRegToken = configuration["RouterAuth:RegistrationToken"];
        if (!string.IsNullOrWhiteSpace(expectedRegToken) &&
            !RouterStartupChecks.SecretEquals(httpContext.Request.Headers["X-Registration-Token"].ToString(), expectedRegToken))
        {
            return TypedResults.Unauthorized();
        }

        // Everything is checked before an identity is created at the auth node, so a bad request
        // can't leave an orphaned identity behind (which used to burn the node id).
        if (ValidateRegistration(request, configuration) is { } problem)
        {
            return TypedResults.BadRequest(new { error = problem });
        }

        float[] embedding;
        try
        {
            embedding = embeddingService.ComputeAgentCardEmbedding(request.AgentCard);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NullReferenceException)
        {
            return TypedResults.BadRequest(new { error = "agentCard could not be read." });
        }

        // Re-registration: a node that knows its secret may register again under its id, e.g. after
        // a restart, an expired token, or a new router signing key. It gets a fresh token.
        string nodeId;
        string? newSecret = null;
        if (!string.IsNullOrWhiteSpace(request.NodeId) && !string.IsNullOrWhiteSpace(request.Secret))
        {
            bool secretValid;
            try
            {
                secretValid = await SecretIsValidAsync(authService, request.NodeId, request.Secret, ct);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null or >= HttpStatusCode.InternalServerError)
            {
                return AuthNodeUnavailable();
            }

            if (!secretValid)
            {
                return TypedResults.Unauthorized();
            }

            nodeId = request.NodeId;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(request.NodeId) && registry.GetNode(request.NodeId) is not null)
            {
                return TypedResults.Conflict(new
                {
                    error = $"Node '{request.NodeId}' is already registered. Send its secret to register again."
                });
            }

            RegisterAuthNodeResponse authNode;
            try
            {
                authNode = await authService.RegisterNodeAsync(request.NodeId, ct);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
            {
                return TypedResults.Conflict(new
                {
                    error = $"Node id '{request.NodeId}' is taken. Send its secret to register again."
                });
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
            {
                return TypedResults.BadRequest(new { error = "The auth node refused this node id." });
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null or >= HttpStatusCode.InternalServerError)
            {
                return AuthNodeUnavailable();
            }

            nodeId = authNode.NodeId;
            newSecret = authNode.OneTimeSecret;
        }

        var (routerToken, expiresAt, tokenJti) = tokenService.IssueNodeHeartbeatTokenWithId(nodeId);

        var node = new NodeModel
        {
            NodeId = nodeId,
            HostUrl = request.HostUrl,
            Capabilities = request.Capabilities ?? [],
            WorkspaceModes = request.WorkspaceModes ?? [],
            AgentCard = request.AgentCard,
            Status = NodeStatus.Free,
            LastSeen = DateTimeOffset.UtcNow,
            Embedding = embedding
        };

        registry.UpsertNode(node);
        registry.SetTokenJti(nodeId, tokenJti);   // every earlier token of this node stops working

        return TypedResults.Ok(new RegisterNodeResponse(nodeId, routerToken, expiresAt, newSecret));
    }

    // Same rule as the auth node (auth_node/src/AuthNode/Security.cs), checked here first.
    private static readonly System.Text.RegularExpressions.Regex NodeIdPattern =
        new("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static string? ValidateRegistration(RegisterNodeRequest? request, IConfiguration configuration)
    {
        if (request is null) return "A JSON body is required.";
        if (request.NodeId is not null && !NodeIdPattern.IsMatch(request.NodeId))
            return "nodeId must be 1-64 characters: letters, digits, '.', '_' or '-', starting with a letter or digit.";
        if (NodeHostPolicy.Check(request.HostUrl, configuration) is { } hostProblem) return hostProblem;
        if (request.AgentCard is null) return "agentCard is required.";
        if (string.IsNullOrWhiteSpace(request.AgentCard.Name)) return "agentCard.name is required.";
        return null;
    }

    private static IResult AuthNodeUnavailable() =>
        TypedResults.Json(new { error = "The auth node is not reachable; try again later." }, statusCode: StatusCodes.Status503ServiceUnavailable);

    private static async Task<bool> SecretIsValidAsync(IAuthService authService, string nodeId, string secret, CancellationToken ct)
    {
        try
        {
            await authService.LoginNodeAsync(nodeId, secret, ct);
            return true;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
        {
            return false;
        }
    }

    private static IResult HeartbeatAsync(
        HttpContext httpContext,
        [FromBody] HeartbeatRequest request,
        IRouterTokenService tokenService,
        INodeRegistryService registry)
    {
        var authHeader = httpContext.Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(authHeader) ||
            !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return TypedResults.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.NodeId))
        {
            return TypedResults.BadRequest(new { error = "nodeId is required." });
        }

        if (request.Status is { } status && !Enum.IsDefined(status))
        {
            return TypedResults.BadRequest(new { error = $"Unknown status {(int)status}; use 0 (Free), 1 (Busy) or 2 (Offline)." });
        }

        var token = authHeader["Bearer ".Length..].Trim();
        if (!tokenService.ValidateNodeHeartbeatToken(token, request.NodeId, out var presentedJti))
        {
            return TypedResults.Unauthorized();
        }

        // Rotation: the renewed token replaces the presented one, which stops working at once.
        // A leaked token is good only until the real node's next heartbeat; whichever side then
        // holds a stale token gets 401 (the real node re-registers with its secret).
        var (renewedToken, renewedExpiresAt, renewedJti) = tokenService.IssueNodeHeartbeatTokenWithId(request.NodeId);
        return registry.RotateHeartbeat(request.NodeId, request.Status, presentedJti!, renewedJti, out var updated) switch
        {
            HeartbeatResult.Ok => TypedResults.Ok(new HeartbeatResponse(true, updated!.LastSeen, renewedToken, renewedExpiresAt)),
            HeartbeatResult.NotFound => TypedResults.NotFound(),
            _ => TypedResults.Unauthorized()
        };
    }
}
