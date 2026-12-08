namespace NodeWrapper.Tests;

public class ConfigTests
{
    [Fact]
    public void Parse_EnvVarsAndCliOverrides_AndExecArgs()
    {
        var env = new Dictionary<string, string?>
        {
            ["ROUTER_URL"] = "http://router-env:8080/",
            ["UPSTREAM_A2A_URL"] = "http://127.0.0.1:8000/",
            ["NODE_ID"] = "env-node",
            ["NODE_WORKSPACE_MODES"] = "git, files",
            ["NODE_CAPABILITIES"] = "code, review",
            ["REGISTRATION_TOKEN"] = "reg-secret",
            ["LISTEN_PORT"] = "9100"
        };

        var cfg = WrapperConfig.Parse(
            ["--node-id", "cli-node", "--public-url", "http://coder:9100/", "--exec", "--", "python3", "server.py", "--port", "8000"],
            k => env.GetValueOrDefault(k));

        Assert.Equal("http://router-env:8080", cfg.RouterUrl);
        Assert.Equal("http://127.0.0.1:8000", cfg.UpstreamA2AUrl);
        Assert.Equal("http://coder:9100", cfg.NodePublicUrl);
        Assert.Equal("cli-node", cfg.NodeId);
        Assert.Equal(9100, cfg.ListenPort);
        Assert.Equal("reg-secret", cfg.RegistrationToken);
        Assert.Equal(["git", "files"], cfg.WorkspaceModes);
        Assert.Equal(["code", "review"], cfg.Capabilities);
        Assert.Equal(["python3", "server.py", "--port", "8000"], cfg.ExecCommand);
    }

    [Fact]
    public void Parse_MissingRouterUrl_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => WrapperConfig.Parse([], _ => null));
    }

    [Fact]
    public void WrapperVersion_IsTheAssemblyVersion_WithoutTheCommitSuffix()
    {
        Assert.False(string.IsNullOrWhiteSpace(WrapperVersion.Current));
        Assert.DoesNotContain("+", WrapperVersion.Current);
    }
}
