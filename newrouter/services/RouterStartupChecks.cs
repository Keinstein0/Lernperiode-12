using System.Security.Cryptography;
using System.Text;

namespace newrouter.services;

/// <summary>Configuration the router refuses to run without (checked at startup).</summary>
public static class RouterStartupChecks
{
    public static void Validate(IConfiguration configuration, bool isDevelopment)
    {
        var problems = new List<string>();

        if (string.IsNullOrWhiteSpace(configuration["RouterAuth:RegistrationToken"]) &&
            !configuration.GetValue("RouterAuth:AllowOpenRegistration", false))
        {
            problems.Add("RouterAuth:RegistrationToken is not set, so anyone could register nodes. " +
                         "Set it (env RouterAuth__RegistrationToken), or set RouterAuth:AllowOpenRegistration=true on purpose.");
        }

        if (string.IsNullOrWhiteSpace(configuration["AuthNode:ServiceToken"]))
        {
            problems.Add("AuthNode:ServiceToken is not set (the key the auth node expects from the router, " +
                         "its AUTH_ROUTER_KEY). Set it (env AuthNode__ServiceToken).");
        }

        // The development defaults are public (appsettings.Development.json in the repo).
        if (!isDevelopment)
        {
            foreach (var key in new[] { "AuthNode:ServiceToken", "RouterAuth:RegistrationToken" })
            {
                if (configuration[key] is { } value && value.StartsWith("dev-", StringComparison.Ordinal))
                {
                    problems.Add($"{key} is a development default from the repository; set a real secret outside Development.");
                }
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException("Router configuration is unsafe:\n- " + string.Join("\n- ", problems));
        }
    }

    /// <summary>Constant-time comparison (hashing first also hides the expected length).</summary>
    public static bool SecretEquals(string? provided, string expected) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(provided ?? "")),
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
}
