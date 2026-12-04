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
        var expectedRegToken = configuration["RouterAuth:RegistrationToken"];
        if (!string.IsNullOrWhiteSpace(expectedRegToken))
        {
            var providedRegToken = httpContext.Request.Headers["X-Registration-Token"].ToString();
            if (!string.Equals(providedRegToken, expectedRegToken, StringComparison.Ordinal))
            {
                return TypedResults.Unauthorized();
            }
        }

        if (NodeHostPolicy.Check(request.HostUrl, configuration) is { } hostProblem)
        {
            return TypedResults.BadRequest(new { error = hostProblem });
        }

        // Re-registration: a node that knows its secret may register again under its id, e.g. after
        // a restart, an expired token, or a new router signing key. It gets a fresh token.
        string nodeId;
        string? newSecret = null;
        if (!string.IsNullOrWhiteSpace(request.NodeId) && !string.IsNullOrWhiteSpace(request.Secret))
        {
            if (!await SecretIsValidAsync(authService, request.NodeId, request.Secret, ct))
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

            nodeId = authNode.NodeId;
            newSecret = authNode.OneTimeSecret;
        }

        var (routerToken, expiresAt, tokenJti) = tokenService.IssueNodeHeartbeatTokenWithId(nodeId);
        var embedding = embeddingService.ComputeAgentCardEmbedding(request.AgentCard);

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
