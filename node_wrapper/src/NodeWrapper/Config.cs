namespace NodeWrapper;

public sealed record WrapperConfig
{
    public required string RouterUrl { get; init; }
    public required string UpstreamA2AUrl { get; init; }
    public required string NodePublicUrl { get; init; }
    public int ListenPort { get; init; } = 9000;
    public string? NodeId { get; init; }
    public string? RegistrationToken { get; init; }
    public string RouterIssuer { get; init; } = "uniskv2-router";
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan UpstreamReadyTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>First wait before retrying a failed start (doubles up to 30 s).</summary>
    public TimeSpan StartRetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    public string[] WorkspaceModes { get; init; } = [];
    public string[] Capabilities { get; init; } = [];
    public string? UpstreamAuthHeader { get; init; }
    public string? UpstreamRpcPathOverride { get; init; }
    public bool RewriteAgentCardUrl { get; init; } = true;
    public string[] ExecCommand { get; init; } = [];

    /// <summary>Where the node id, router token and secret are kept across restarts; null = nowhere.</summary>
    public string? StateFile { get; init; }

    public static WrapperConfig Parse(string[] args, Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;

        string? routerUrl = getEnv("ROUTER_URL");
        string? upstreamUrl = getEnv("UPSTREAM_A2A_URL") ?? "http://127.0.0.1:8000";
        string? publicUrl = getEnv("NODE_PUBLIC_URL");
        int listenPort = ParseInt(getEnv("LISTEN_PORT"), 9000);
        string? nodeId = NullIfBlank(getEnv("NODE_ID"));
        string? regToken = NullIfBlank(getEnv("REGISTRATION_TOKEN"));
        string routerIssuer = NullIfBlank(getEnv("ROUTER_ISSUER")) ?? "uniskv2-router";
        double hbSeconds = ParseDouble(getEnv("HEARTBEAT_INTERVAL_SECONDS"), 30.0);
        double readyTimeoutSec = ParseDouble(getEnv("UPSTREAM_READY_TIMEOUT_SECONDS"), 60.0);
        string[] workspaceModes = ParseCsv(getEnv("NODE_WORKSPACE_MODES"));
        string[] capabilities = ParseCsv(getEnv("NODE_CAPABILITIES"));
        string? upstreamAuthHeader = NullIfBlank(getEnv("UPSTREAM_AUTH_HEADER"));
        string? upstreamRpcPath = NullIfBlank(getEnv("UPSTREAM_RPC_PATH"));
        bool rewriteCardUrl = !string.Equals(getEnv("REWRITE_AGENT_CARD_URL"), "false", StringComparison.OrdinalIgnoreCase);
        string? stateFile = NullIfBlank(getEnv("STATE_FILE")) ?? DefaultStateFile;
        string[] execCommand = [];

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--exec")
            {
                var start = i + 1;
                if (start < args.Length && args[start] == "--")
                {
                    start++;
                }
                execCommand = args[start..];
                break;
            }

            if (arg == "--")
            {
                execCommand = args[(i + 1)..];
                break;
            }

            string NextValue(string flag)
            {
                if (i + 1 >= args.Length)
                    throw new ArgumentException($"Missing value for {flag}");
                return args[++i];
            }

            switch (arg)
            {
                case "--router-url": routerUrl = NextValue(arg); break;
                case "--upstream": upstreamUrl = NextValue(arg); break;
                case "--public-url": publicUrl = NextValue(arg); break;
                case "--port": listenPort = ParseInt(NextValue(arg), listenPort); break;
                case "--node-id": nodeId = NullIfBlank(NextValue(arg)); break;
                case "--registration-token": regToken = NullIfBlank(NextValue(arg)); break;
                case "--router-issuer": routerIssuer = NextValue(arg); break;
                case "--heartbeat-interval": hbSeconds = ParseDouble(NextValue(arg), hbSeconds); break;
                case "--upstream-timeout": readyTimeoutSec = ParseDouble(NextValue(arg), readyTimeoutSec); break;
                case "--workspace-modes": workspaceModes = ParseCsv(NextValue(arg)); break;
                case "--capabilities": capabilities = ParseCsv(NextValue(arg)); break;
                case "--upstream-auth-header": upstreamAuthHeader = NullIfBlank(NextValue(arg)); break;
                case "--upstream-rpc-path": upstreamRpcPath = NullIfBlank(NextValue(arg)); break;
                case "--no-rewrite-card-url": rewriteCardUrl = false; break;
                case "--state-file": stateFile = NullIfBlank(NextValue(arg)); break;
                default:
                    throw new ArgumentException($"Unknown argument: {arg}");
            }
        }

        if (string.IsNullOrWhiteSpace(routerUrl))
            throw new ArgumentException("ROUTER_URL (or --router-url) is required.");

        if (string.IsNullOrWhiteSpace(publicUrl))
            publicUrl = $"http://127.0.0.1:{listenPort}";

        return new WrapperConfig
        {
            RouterUrl = routerUrl.TrimEnd('/'),
            UpstreamA2AUrl = upstreamUrl.TrimEnd('/'),
            NodePublicUrl = publicUrl.TrimEnd('/'),
            ListenPort = listenPort,
            NodeId = nodeId,
            RegistrationToken = regToken,
            RouterIssuer = routerIssuer,
            HeartbeatInterval = TimeSpan.FromSeconds(Math.Max(0.05, hbSeconds)),
            UpstreamReadyTimeout = TimeSpan.FromSeconds(Math.Max(0.5, readyTimeoutSec)),
            WorkspaceModes = workspaceModes,
            Capabilities = capabilities,
            UpstreamAuthHeader = upstreamAuthHeader,
            UpstreamRpcPathOverride = upstreamRpcPath,
            RewriteAgentCardUrl = rewriteCardUrl,
            ExecCommand = execCommand,
            StateFile = string.Equals(stateFile, "none", StringComparison.OrdinalIgnoreCase) ? null : stateFile
        };
    }

    /// <summary>Survives container restarts; mount a volume and set STATE_FILE to survive re-creation too.</summary>
    public const string DefaultStateFile = "/tmp/unisk-wrapper/state.json";

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static int ParseInt(string? value, int fallback) =>
        int.TryParse(value, out var parsed) ? parsed : fallback;

    private static double ParseDouble(string? value, double fallback) =>
        double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;

    private static string[] ParseCsv(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
