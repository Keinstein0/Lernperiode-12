using newrouter.data;
using newrouter.routes.httpNodeLifecycle;
using newrouter.services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<IRouterTokenService, RouterTokenService>();
builder.Services.AddHttpClient<IAuthService, AuthService>();
builder.Services.AddHttpClient<IA2AProxyService, A2AProxyService>()
    .ConfigureHttpClient((sp, http) =>
    {
        // A node can't hold a caller (and a router thread) forever, or answer with gigabytes.
        var config = sp.GetRequiredService<IConfiguration>();
        http.Timeout = TimeSpan.FromSeconds(config.GetValue("A2A:TimeoutSeconds", 60));
        http.MaxResponseContentBufferSize = config.GetValue("A2A:MaxResponseBytes", 4L * 1024 * 1024);
    })
    .ConfigurePrimaryHttpMessageHandler(sp => NodeHostPolicy.CreateHandler(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<RouterDb>();
builder.Services.AddSingleton<INodeRegistryService, NodeRegistryService>();
builder.Services.AddSingleton<IEmbeddingService, EmbeddingService>();
builder.Services.AddSingleton<ITaskRoutingService, TaskRoutingService>();
builder.Services.AddAuthorization();

builder.Services
    .AddMcpServer()
    .AddAuthorizationFilters()
    .WithHttpTransport()
    .WithToolsFromAssembly();

RouterStartupChecks.Validate(builder.Configuration, builder.Environment.IsDevelopment());

var app = builder.Build();

app.UseRegistrationSizeLimit();
app.UseMcpOriginCheck();
app.UseAuthorization();

app.MapNodeLifecycleEndpoints();
app.MapMcp("/mcp");

app.Run();

public partial class Program { }
