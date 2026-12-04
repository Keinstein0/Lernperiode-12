using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using newrouter.services;

namespace newrouter.Tests;

public class AuthServiceTests
{
    private static AuthService CreateAuthService(string? authHeader = null)
    {
        var context = new DefaultHttpContext();
        if (authHeader is not null)
        {
            context.Request.Headers.Authorization = authHeader;
        }

        var accessor = new HttpContextAccessor { HttpContext = context };
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AuthNode:BaseUrl"] = "http://auth.local",
                ["AuthNode:ServiceToken"] = "svc-token"
            })
            .Build();

        return new AuthService(new HttpClient(), accessor, config);
    }

    [Fact]
    public void GetCallerTokenOrThrow_ValidBearer_ReturnsToken()
    {
        var svc = CreateAuthService(authHeader: "Bearer my-caller-jwt");
        Assert.Equal("my-caller-jwt", svc.GetCallerTokenOrThrow());
    }

    [Fact]
    public void GetCallerTokenOrThrow_LowercaseBearerWithSpaces_ReturnsTrimmedToken()
    {
        var svc = CreateAuthService(authHeader: "bearer   trimmed-token  ");
        Assert.Equal("trimmed-token", svc.GetCallerTokenOrThrow());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Basic abc123")]
    public void GetCallerTokenOrThrow_MissingOrInvalid_ThrowsUnauthorized(string? header)
    {
        var svc = CreateAuthService(authHeader: header);
        Assert.Throws<UnauthorizedAccessException>(() => svc.GetCallerTokenOrThrow());
    }
}
