using Microsoft.Extensions.Configuration;
using newrouter.services;

namespace newrouter.Tests;

public class RouterStartupChecksTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void NoRegistrationToken_RefusesToStart()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => RouterStartupChecks.Validate(Config(("RouterAuth:RegistrationToken", ""), ("AuthNode:ServiceToken", "k")), isDevelopment: false));
        Assert.Contains("RegistrationToken", ex.Message);
    }

    [Fact]
    public void OpenRegistration_OnlyWhenAskedFor()
    {
        RouterStartupChecks.Validate(Config(("RouterAuth:AllowOpenRegistration", "true"), ("AuthNode:ServiceToken", "k")), isDevelopment: false);
        RouterStartupChecks.Validate(Config(("RouterAuth:RegistrationToken", "a-token"), ("AuthNode:ServiceToken", "k")), isDevelopment: false);
    }

    [Theory]
    [InlineData("a-token", true)]
    [InlineData("a-tokeN", false)]
    [InlineData("a-token ", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SecretEquals_IsExact(string? provided, bool equal) =>
        Assert.Equal(equal, RouterStartupChecks.SecretEquals(provided, "a-token"));

    [Fact]
    public void NoServiceToken_RefusesToStart()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            RouterStartupChecks.Validate(Config(("RouterAuth:RegistrationToken", "t")), isDevelopment: false));
        Assert.Contains("ServiceToken", ex.Message);
    }

    [Fact]
    public void TheRepositorysDevSecrets_OnlyWorkInDevelopment()
    {
        var devDefaults = Config(("RouterAuth:RegistrationToken", "dev-registration-token"), ("AuthNode:ServiceToken", "dev-router-service-token"));
        RouterStartupChecks.Validate(devDefaults, isDevelopment: true);
        var ex = Assert.Throws<InvalidOperationException>(() => RouterStartupChecks.Validate(devDefaults, isDevelopment: false));
        Assert.Contains("development default", ex.Message);
    }

    [Fact]
    public void ProductionAppsettings_HoldNoSecrets()
    {
        var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(FindRepoFile("newrouter/appsettings.json"))).RootElement;
        Assert.Equal("", json.GetProperty("AuthNode").GetProperty("ServiceToken").GetString());
        Assert.Equal("", json.GetProperty("RouterAuth").GetProperty("RegistrationToken").GetString());
    }

    private static string FindRepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException(relative);
    }
}
