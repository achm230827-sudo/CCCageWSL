using System.Net;
using System.Net.Sockets;

namespace CCCageWSL.Host;

internal sealed class BootstrapAddressPolicy(Func<IReadOnlyList<IPNetwork>> readProtectedRoutes)
{
    private static readonly IPNetwork[] SpecialV4 = ParseNetworks(
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
        "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16",
        "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/3");
    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] SpecialV6 = ParseNetworks(
        "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20");

    internal IPAddress Select(IPAddress[] answers)
    {
        if (answers.Length == 0)
        {
            throw new BootstrapNetworkException("dns_empty", "The approved name has no IP addresses.");
        }

        var normalized = Array.ConvertAll(answers, RequirePublic);
        var routes = readProtectedRoutes();
        foreach (var answer in normalized)
        {
            RequireUnprotectedRoute(answer, routes);
        }

        return normalized[0];
    }

    internal IPAddress RequireExternal(IPAddress address)
    {
        address = RequirePublic(address);
        RequireUnprotectedRoute(address, readProtectedRoutes());
        return address;
    }

    private static IPAddress RequirePublic(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
        {
            throw ProtectedAddress();
        }

        address = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        bool external = address.AddressFamily switch
        {
            AddressFamily.InterNetwork => !SpecialV4.Any(network => network.Contains(address)),
            AddressFamily.InterNetworkV6 => GlobalV6.Contains(address)
                && !SpecialV6.Any(network => network.Contains(address)),
            _ => false
        };
        if (!external)
        {
            throw ProtectedAddress();
        }

        return address;
    }

    private static void RequireUnprotectedRoute(IPAddress address, IReadOnlyList<IPNetwork> routes)
    {
        if (routes.Any(network => network.Contains(address)))
        {
            throw ProtectedAddress();
        }
    }

    private static BootstrapNetworkException ProtectedAddress() =>
        new("protected_address", "The bootstrap target includes a protected IP address.");

    private static IPNetwork[] ParseNetworks(params string[] values) => Array.ConvertAll(values, IPNetwork.Parse);
}
