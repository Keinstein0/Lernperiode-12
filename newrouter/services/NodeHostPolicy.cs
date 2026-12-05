using System.Net;
using System.Net.Sockets;

namespace newrouter.services;

/// <summary>
/// Which node URLs the router will talk to. A registered hostUrl decides where the router sends
/// requests (with a router-signed token), so it must not point at the router itself, at cloud
/// metadata services or at other link-local addresses.
///
/// Config (section "Registry"):
///   AllowLoopbackHosts  (bool, default false) - allow 127.0.0.0/8 and ::1, e.g. for local development
///   AllowedHostSchemes  (default "http,https")
/// Private ranges (10/8, 172.16/12, 192.168/16, fc00::/7) stay allowed: nodes normally live there.
/// </summary>
public static class NodeHostPolicy
{
    public static bool AllowLoopback(IConfiguration configuration) =>
        configuration.GetValue("Registry:AllowLoopbackHosts", false);

    /// <summary>Checks a hostUrl given at registration. Returns null when allowed, else the reason.</summary>
    public static string? Check(string? hostUrl, IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(hostUrl) || !Uri.TryCreate(hostUrl, UriKind.Absolute, out var uri))
        {
            return "hostUrl must be an absolute URL.";
        }

        var schemes = (configuration["Registry:AllowedHostSchemes"] ?? "http,https")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!schemes.Contains(uri.Scheme, StringComparer.OrdinalIgnoreCase))
        {
            return $"hostUrl scheme '{uri.Scheme}' is not allowed.";
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return "hostUrl must not contain credentials.";
        }

        if (!string.IsNullOrEmpty(uri.Fragment))
        {
            return "hostUrl must not contain a fragment.";
        }

        var host = uri.IdnHost;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return AllowLoopback(configuration) ? null : "hostUrl must not point at the router's own host (loopback).";
        }

        if (IPAddress.TryParse(host.Trim('[', ']'), out var ip))
        {
            return BlockedReason(ip, AllowLoopback(configuration));
        }

        return null;
    }

    /// <summary>Null when the router may connect to this address, else the reason.</summary>
    public static string? BlockedReason(IPAddress ip, bool allowLoopback)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip))
            return allowLoopback ? null : "loopback addresses are not allowed.";

        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.None))
            return "unspecified addresses are not allowed.";

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 169 && b[1] == 254) return "link-local addresses (incl. cloud metadata) are not allowed.";
            if (b[0] == 0) return "0.0.0.0/8 is not allowed.";
            if (b[0] >= 224) return "multicast and reserved addresses are not allowed.";
            if (b[0] == 100 && b[1] == 100 && b[2] == 100 && b[3] == 200) return "cloud metadata addresses are not allowed.";
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal) return "link-local addresses are not allowed.";
            if (ip.IsIPv6Multicast) return "multicast addresses are not allowed.";
            var b = ip.GetAddressBytes();
            if (b[0] == 0xfd && b[1] == 0x00 && b[2] == 0x0e && b[3] == 0xc2) return "cloud metadata addresses are not allowed.";  // fd00:ec2::254
        }

        return null;
    }

    /// <summary>
    /// Handler for the router's node-facing HttpClient: resolves the host itself and refuses to
    /// connect to blocked addresses, so a hostname that resolves to one (or is re-pointed later)
    /// is caught too.
    /// </summary>
    public static SocketsHttpHandler CreateHandler(IConfiguration configuration)
    {
        var allowLoopback = AllowLoopback(configuration);
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectCallback = async (context, ct) =>
            {
                var addresses = IPAddress.TryParse(context.DnsEndPoint.Host.Trim('[', ']'), out var literal)
                    ? [literal]
                    : await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);

                Exception? last = null;
                foreach (var address in addresses)
                {
                    if (BlockedReason(address, allowLoopback) is { } reason)
                    {
                        last = new HttpRequestException($"Refusing to connect to {context.DnsEndPoint.Host} ({address}): {reason}");
                        continue;
                    }

                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        socket.Dispose();
                        last = ex;
                    }
                }

                throw last ?? new HttpRequestException($"No address found for {context.DnsEndPoint.Host}.");
            }
        };
    }
}
