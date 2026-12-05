namespace newrouter.services;

/// <summary>
/// MCP Streamable HTTP asks servers to validate Origin (DNS rebinding: a web page whose host
/// name is re-pointed at the router would otherwise be "same origin"). Requests with an Origin
/// header must come from Mcp:AllowedOrigins (comma-separated, e.g. "https://unisk.example");
/// requests without one (CLI tools, Postman, other services) are not browsers and pass.
/// Host matching is deliberately not used: under DNS rebinding Origin and Host match.
/// </summary>
public static class McpOriginCheck
{
    public static IApplicationBuilder UseMcpOriginCheck(this IApplicationBuilder app, string path = "/mcp")
    {
        var allowed = (app.ApplicationServices.GetRequiredService<IConfiguration>()["Mcp:AllowedOrigins"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(o => o.TrimEnd('/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments(path) &&
                ctx.Request.Headers.Origin is { Count: > 0 } origin &&
                !allowed.Contains(origin.ToString().TrimEnd('/')))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsJsonAsync(new { error = "Origin not allowed. Add it to Mcp:AllowedOrigins." });
                return;
            }

            await next();
        });
    }
}
