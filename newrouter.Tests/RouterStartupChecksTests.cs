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
        var ex = Assert.Throws<InvalidOperationException>(() => RouterStartupChecks.Validate(Config(("RouterAuth:RegistrationToken", ""))));
        Assert.Contains("RegistrationToken", ex.Message);
    }

    [Fact]
    public void OpenRegistration_OnlyWhenAskedFor()
    {
        RouterStartupChecks.Validate(Config(("RouterAuth:AllowOpenRegistration", "true")));
        RouterStartupChecks.Validate(Config(("RouterAuth:RegistrationToken", "a-token")));
    }

    [Theory]
    [InlineData("a-token", true)]
    [InlineData("a-tokeN", false)]
    [InlineData("a-token ", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SecretEquals_IsExact(string? provided, bool equal) =>
        Assert.Equal(equal, RouterStartupChecks.SecretEquals(provided, "a-token"));
}
