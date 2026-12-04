using System.Net;
using Microsoft.Extensions.Configuration;
using newrouter.services;

namespace newrouter.Tests;

public class NodeHostPolicyTests
{
    private static IConfiguration Config(bool allowLoopback = false) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Registry:AllowLoopbackHosts"] = allowLoopback ? "true" : "false"
        }).Build();

    [Theory]
    [InlineData("http://mock-coder:9000")]
    [InlineData("https://node.example.com/a2a")]
    [InlineData("http://10.0.0.5:9000")]
    [InlineData("http://172.18.0.4:9000")]
    [InlineData("http://192.168.1.20:9000")]
    public void NormalNodeUrls_AreAllowed(string url) => Assert.Null(NodeHostPolicy.Check(url, Config()));

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/")]   // cloud metadata
    [InlineData("http://[fd00:ec2::254]/")]
    [InlineData("http://127.0.0.1:8080/")]                      // the router itself
    [InlineData("http://localhost:8080/")]
    [InlineData("http://[::1]:8080/")]
    [InlineData("http://0.0.0.0:80/")]
    [InlineData("http://[::ffff:169.254.169.254]/")]
    [InlineData("http://224.0.0.1/")]
    [InlineData("file:///etc/passwd")]
    [InlineData("gopher://x:70/")]
    [InlineData("http://user:pass@node:9000/")]
    [InlineData("not a url")]
    [InlineData("")]
    public void DangerousUrls_AreRefused(string url) => Assert.NotNull(NodeHostPolicy.Check(url, Config()));

    [Fact]
    public void Loopback_CanBeAllowedForLocalDevelopment()
    {
        Assert.Null(NodeHostPolicy.Check("http://127.0.0.1:9000", Config(allowLoopback: true)));
        Assert.Null(NodeHostPolicy.Check("http://localhost:9000", Config(allowLoopback: true)));
        Assert.NotNull(NodeHostPolicy.Check("http://169.254.169.254/", Config(allowLoopback: true)));
    }

    [Fact]
    public async Task Handler_RefusesToConnectToBlockedAddressesEvenViaHostnames()
    {
        using var http = new HttpClient(NodeHostPolicy.CreateHandler(Config()));
        // "localhost" resolves to loopback: refused at connect time, not by a string check
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("http://localhost:1/"));
        Assert.Contains("Refusing to connect", ex.Message + ex.InnerException?.Message);
    }

    [Fact]
    public void BlockedReason_MapsIpv4InIpv6()
    {
        Assert.NotNull(NodeHostPolicy.BlockedReason(IPAddress.Parse("::ffff:127.0.0.1"), allowLoopback: false));
        Assert.Null(NodeHostPolicy.BlockedReason(IPAddress.Parse("::ffff:10.1.2.3"), allowLoopback: false));
    }
}
