using System.Reflection;
using NodeWrapper;

if (args is ["--version"])
{
    Console.WriteLine($"unisk-wrapper {WrapperVersion.Current}");
    return 0;
}

var config = WrapperConfig.Parse(args);
var app = WrapperHostFactory.CreateApp(config);
// Resolve before RunAsync: the host disposes its services when it stops.
var supervisor = app.Services.GetRequiredService<ChildProcessSupervisor>();
await app.RunAsync();

if (supervisor.ChildExitCode is { } code && code != 0)
{
    return code;
}

return Environment.ExitCode;   // 1 when the router lifecycle failed (RouterLifecycleHostedService)

public static class WrapperHostFactory
{
    public static WebApplication CreateApp(
        WrapperConfig config,
        HttpClient? routerHttpClient = null,
        HttpClient? upstreamHttpClient = null,
        bool startLifecycleHostedService = true,
        string? listenUrlOverride = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(listenUrlOverride ?? $"http://0.0.0.0:{config.ListenPort}");

        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, WrapperJsonContext.Default);
        });

        var routerHttp = routerHttpClient ?? new HttpClient();
        var upstreamHttp = upstreamHttpClient ?? new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton(sp =>
            new JwksVerifier(routerHttp, config.RouterUrl, config.RouterIssuer));
        builder.Services.AddSingleton(sp =>
            new RouterLifecycleClient(
                routerHttp,
                upstreamHttp,
                sp.GetRequiredService<JwksVerifier>(),
                config,
                sp.GetRequiredService<ILogger<RouterLifecycleClient>>()));
        builder.Services.AddSingleton(sp =>
            new A2AProxyHandler(
                upstreamHttp,
                sp.GetRequiredService<JwksVerifier>(),
                sp.GetRequiredService<RouterLifecycleClient>(),
                config));
        builder.Services.AddSingleton<ChildProcessSupervisor>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ChildProcessSupervisor>());

        if (startLifecycleHostedService)
        {
            builder.Services.AddHostedService<RouterLifecycleHostedService>();
        }

        var app = builder.Build();
        var proxy = app.Services.GetRequiredService<A2AProxyHandler>();

        app.MapGet("/healthz", (RequestDelegate)proxy.HandleHealthAsync);
        app.MapGet("/.well-known/agent-card.json", (RequestDelegate)proxy.HandleAgentCardAsync);
        app.Map("/", (RequestDelegate)proxy.HandleProxyAsync);
        app.Map("/{**path}", (RequestDelegate)proxy.HandleProxyAsync);

        return app;
    }
}

public static class WrapperVersion
{
    /// <summary>The release version (-p:Version=... at publish), without the "+commit" suffix.</summary>
    public static string Current { get; } =
        (typeof(WrapperVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0")
            .Split('+')[0];
}
