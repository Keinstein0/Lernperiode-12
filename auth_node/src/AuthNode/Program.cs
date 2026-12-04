using AuthNode;

// One-off admin command: `AuthNode bootstrap-admin [node_id]` (see Bootstrap.Run).
if (args is ["bootstrap-admin", .. var rest])
{
    var env = new ConfigurationBuilder().AddEnvironmentVariables().Build();
    return Bootstrap.Run(rest, AuthOptions.DbPathFrom(env), Console.Out, Console.Error);
}

// `AuthNode healthcheck`: for Docker HEALTHCHECK (the runtime image has no shell or curl).
if (args is ["healthcheck"])
{
    var port = (Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS") ?? "8080").Split(';', ',')[0];
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        return (await http.GetAsync($"http://127.0.0.1:{port}/healthz")).IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception) { return 1; }
}

// Auth node: identities, short-lived tokens and node-to-node permissions.
// Only the router talks to it (every /auth route needs Authorization: Bearer <AUTH_ROUTER_KEY>).
var builder = WebApplication.CreateSlimBuilder(args);

builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.TypeInfoResolverChain.Insert(0, AuthJsonContext.Default));
builder.Services.AddSingleton(sp => AuthOptions.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(sp => new Store(sp.GetRequiredService<AuthOptions>().DbPath));
builder.Services.AddHostedService<TokenCleanup>();

var app = builder.Build();

// Fail fast on bad settings.
app.Services.GetRequiredService<AuthOptions>();
Bootstrap.WarnIfNoAdmin(app.Services.GetRequiredService<Store>(), app.Logger);

Endpoints.Map(app);
app.Run();
return 0;

/// <summary>Visible to the integration tests.</summary>
public partial class Program;

/// <summary>
/// Nodes start with no permissions and only an admin can grant any, so the
/// first admin has to be created out of band. The server itself never creates
/// admins: there is no standing secret in the environment that could be used
/// over the network. Running this command needs access to the database
/// (host or volume), which already means full control over it.
/// </summary>
internal static class Bootstrap
{
    private const string Usage =
        "usage: AuthNode bootstrap-admin [node_id] [--if-missing] [--secret-file <path>]\n" +
        "  node_id        id of the admin to create (default: admin)\n" +
        "  --if-missing   exit 0 without doing anything if an admin already exists (for automation)\n" +
        "  --secret-file  write the secret to this file (mode 600) instead of stdout";

    /// <summary>
    /// Creates the first admin, but only if the database has no admin at all.
    /// The generated secret goes to stdout (alone, so it can be captured) or to
    /// --secret-file; everything else goes to stderr.
    /// </summary>
    /// <returns>0 created (or nothing to do with --if-missing), 1 refused, 2 bad usage.</returns>
    public static int Run(string[] args, string dbPath, TextWriter stdout, TextWriter stderr)
    {
        string? id = null, secretFile = null;
        var ifMissing = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-h" or "--help": stderr.WriteLine(Usage); return 0;
                case "--if-missing": ifMissing = true; break;
                case "--secret-file" when i + 1 < args.Length: secretFile = args[++i]; break;
                case var a when !a.StartsWith('-') && id is null: id = a; break;
                default: stderr.WriteLine(Usage); return 2;
            }
        }
        id ??= "admin";
        if (!Security.IsValidNodeId(id))
        {
            stderr.WriteLine("node_id may contain letters, digits, '.', '_' and '-' (max 64).");
            return 2;
        }

        var store = new Store(dbPath);
        if (ifMissing && store.CountAdmins() > 0)
        {
            stderr.WriteLine("An admin already exists; nothing to do.");
            return 0;
        }

        var secret = Security.NewClientSecret();
        if (!store.CreateFirstAdmin(id, Security.Hash(secret)))
        {
            stderr.WriteLine(store.CountAdmins() > 0
                ? "Refused: an admin already exists. bootstrap-admin only works on a database without admins; " +
                  "use POST /auth/nodes/{nodeId}/promote as an existing admin instead."
                : $"Refused: node id '{id}' is already taken. Choose another: AuthNode bootstrap-admin <node_id>");
            return 1;
        }

        if (secretFile is null)
        {
            stdout.WriteLine(secret);
            stderr.WriteLine($"Created admin '{id}'. The secret above is shown only once; " +
                             $"log in with POST /auth/node/login as nodeId '{id}'.");
        }
        else
        {
            WriteSecretFile(secretFile, secret);
            stderr.WriteLine($"Created admin '{id}'. Its secret is in {secretFile}.");
        }
        return 0;
    }

    private static void WriteSecretFile(string path, string secret)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, secret + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public static void WarnIfNoAdmin(Store store, ILogger log)
    {
        if (store.CountAdmins() == 0)
            log.LogWarning("No admin exists, so permissions can't be granted yet. " +
                           "Create the first one once with: AuthNode bootstrap-admin");
    }
}

/// <summary>Deletes expired tokens every 5 minutes (they're already rejected; this just keeps the table small).</summary>
internal sealed class TokenCleanup(Store store, ILogger<TokenCleanup> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        while (await timer.WaitForNextTickAsync(stop))
        {
            var n = store.DeleteExpiredTokens();
            if (n > 0) log.LogDebug("Removed {Count} expired tokens", n);
        }
    }
}
