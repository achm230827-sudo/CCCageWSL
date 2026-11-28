using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CCCageWSL.Host;

[SupportedOSPlatform("windows")]
internal static class WindowsBootstrapRoutes
{
    internal static IReadOnlyList<IPNetwork> ReadProtected()
    {
        const ushort allFamilies = 0;
        if (GetIpForwardTable2(allFamilies, out var table) != 0 || table == IntPtr.Zero)
        {
            throw UnknownRoutes();
        }

        try
        {
            int count = Marshal.ReadInt32(table);
            int stride = Marshal.SizeOf<RouteRow>();
            int rowOffset = Marshal.OffsetOf<RouteTable>(nameof(RouteTable.FirstRow)).ToInt32();
            if (count <= 0 || count > (int.MaxValue - rowOffset) / stride)
            {
                throw UnknownRoutes();
            }

            var protectedNetworks = new List<IPNetwork>();
            for (int index = 0; index < count; index++)
            {
                var row = Marshal.PtrToStructure<RouteRow>(IntPtr.Add(table, rowOffset + index * stride));
                var destination = ReadAddress(ref row.Destination.Address);
                var hop = ReadAddress(ref row.NextHop);
                if (destination.AddressFamily != hop.AddressFamily)
                {
                    throw UnknownRoutes();
                }
                bool onLink = hop.Equals(IPAddress.Any) || hop.Equals(IPAddress.IPv6Any);
                // Keep the default routed Internet path. Explicit routes may lead to a private
                // network even when their prefixes use globally assigned addresses.
                if (onLink || row.Destination.Length != 0)
                {
                    protectedNetworks.Add(new IPNetwork(destination, row.Destination.Length));
                }
                if (!onLink)
                {
                    protectedNetworks.Add(new IPNetwork(hop, hop.AddressFamily == AddressFamily.InterNetwork ? 32 : 128));
                }
            }
            return protectedNetworks;
        }
        catch (ArgumentException)
        {
            throw UnknownRoutes();
        }
        finally
        {
            FreeMibTable(table);
        }
    }

    private static IPAddress ReadAddress(ref SockaddrInet value)
    {
        var bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref value, 1));
        return (AddressFamily)value.Family switch
        {
            AddressFamily.InterNetwork => new IPAddress(bytes.Slice(4, 4)),
            AddressFamily.InterNetworkV6 => new IPAddress(bytes.Slice(8, 16)),
            _ => throw UnknownRoutes()
        };
    }

    private static BootstrapNetworkException UnknownRoutes() =>
        new("routes_unverified", "Could not verify the current Windows routing table.");

    [StructLayout(LayoutKind.Sequential, Size = 28)]
    private struct SockaddrInet
    {
        internal ushort Family;
        private readonly ushort port;
        private readonly uint addressOrFlowInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AddressPrefix
    {
        internal SockaddrInet Address;
        internal byte Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RouteRow
    {
        private readonly ulong interfaceLuid;
        private readonly uint interfaceIndex;
        internal AddressPrefix Destination;
        internal SockaddrInet NextHop;
        private readonly byte sitePrefixLength;
        private readonly uint validLifetime;
        private readonly uint preferredLifetime;
        private readonly uint metric;
        private readonly uint protocol;
        private readonly byte loopback;
        private readonly byte autoconfigureAddress;
        private readonly byte publish;
        private readonly byte immortal;
        private readonly uint age;
        private readonly uint origin;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RouteTable
    {
        private readonly uint count;
        internal RouteRow FirstRow;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIpForwardTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll")]
    private static extern void FreeMibTable(IntPtr memory);
}
