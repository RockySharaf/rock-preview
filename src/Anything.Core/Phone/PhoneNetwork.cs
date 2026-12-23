using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Anything.Core.Phone;

/// <summary>An address of this PC a phone could reach, and the network adapter it belongs to.</summary>
public sealed record PhoneAddress(IPAddress Address, string Adapter, string AdapterId)
{
    /// <summary>As the window's list of networks shows it: "Wi-Fi (192.168.1.20)".</summary>
    public override string ToString() => $"{Adapter} ({Address})";
}

/// <summary>
/// This PC's own networks, for the phone to find it on. Only private addresses count, those of a home or an office: an
/// address the internet can reach is never listened on, and nobody with one is answered.
/// </summary>
public static class PhoneNetwork
{
    /// <summary>What <see cref="Choose"/> goes by.</summary>
    internal sealed record Candidate(string Id, string Name, string Description, NetworkInterfaceType Type, bool Up, bool HasGateway, IReadOnlyList<IPAddress> Addresses);

    /// <summary>The addresses a phone could use, the likeliest first; none when the PC is on no network.</summary>
    public static IReadOnlyList<PhoneAddress> Find()
    {
        var candidates = new List<Candidate>();
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    var ip = adapter.GetIPProperties();
                    candidates.Add(new Candidate(adapter.Id, adapter.Name, adapter.Description, adapter.NetworkInterfaceType,
                        adapter.OperationalStatus == OperationalStatus.Up,
                        ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)),
                        [.. ip.UnicastAddresses.Select(a => a.Address)]));
                }
                catch (NetworkInformationException) { } // it has just gone
            }
        }
        catch (NetworkInformationException) { }
        return Choose(candidates);
    }

    /// <summary>
    /// Leaves out what no phone is on: adapters without a network, VPNs, and the networks virtual machines have with this
    /// PC alone. A router's networks come first, Wi-Fi before cable; then those without one (this PC's own hotspot, a
    /// cable between two devices). An address the PC gave itself for want of a router counts only when there is no other.
    /// </summary>
    internal static List<PhoneAddress> Choose(IEnumerable<Candidate> candidates)
    {
        var found = candidates
            .Where(c => c.Up && c.Type is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp or PropVirtual)
                && (c.HasGateway || !IsVirtualMachines(c.Description)))
            .SelectMany(c => c.Addresses.Where(IsPrivate).Select(a => (c.HasGateway, Wifi: c.Type == NetworkInterfaceType.Wireless80211,
                SelfGiven: IsSelfGiven(a), Address: new PhoneAddress(a, c.Name, c.Id))))
            .ToList();
        if (found.Any(f => !f.SelfGiven)) found.RemoveAll(f => f.SelfGiven);
        return [.. found.OrderByDescending(f => f.HasGateway).ThenByDescending(f => f.Wifi).Select(f => f.Address)]; // otherwise in Windows' order
    }

    const NetworkInterfaceType PropVirtual = (NetworkInterfaceType)53; // how WireGuard and other VPNs come

    static bool IsVirtualMachines(string description)
        => description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) || description.Contains("VMware", StringComparison.OrdinalIgnoreCase)
            || description.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether an address is one of a private network: 10.x, 172.16-31.x, 192.168.x, or 169.254.x, which devices give themselves.</summary>
    public static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] b = address.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 || IsSelfGiven(address);
    }

    static bool IsSelfGiven(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes() is [169, 254, ..];

    /// <summary>
    /// Whether Windows has an adapter's network marked Public, where its firewall may keep a phone out. False when it
    /// can't be told. Can take a moment: not for the window's thread.
    /// </summary>
    public static bool IsPublic(string adapterId)
    {
        if (!Guid.TryParse(adapterId, out var id)) return false;
        try
        {
            var manager = (INetworkListManager)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"), throwOnError: true)!)!;
            foreach (INetworkConnection connection in manager.GetNetworkConnections())
                if (connection.GetAdapterId() == id) return connection.GetNetwork().GetCategory() == 0; // NLM_NETWORK_CATEGORY_PUBLIC
        }
        catch (Exception) { } // each of Windows' errors comes as another exception, and none matters: there is just nothing to warn of
        return false;
    }

    // Windows' list of networks (netlistmgr.h); the members before the ones used only keep their places.

    [ComImport, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface INetworkListManager
    {
        [return: MarshalAs(UnmanagedType.Interface)] object GetNetworks(int flags);
        [return: MarshalAs(UnmanagedType.Interface)] object GetNetwork(Guid id);
        System.Collections.IEnumerable GetNetworkConnections();
    }

    [ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface INetworkConnection
    {
        INetwork GetNetwork();
        bool IsConnectedToInternet { get; }
        bool IsConnected { get; }
        int GetConnectivity();
        Guid GetConnectionId();
        Guid GetAdapterId();
    }

    [ComImport, Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface INetwork
    {
        [return: MarshalAs(UnmanagedType.BStr)] string GetName();
        void SetName([MarshalAs(UnmanagedType.BStr)] string name);
        [return: MarshalAs(UnmanagedType.BStr)] string GetDescription();
        void SetDescription([MarshalAs(UnmanagedType.BStr)] string description);
        Guid GetNetworkId();
        int GetDomainType();
        [return: MarshalAs(UnmanagedType.Interface)] object GetNetworkConnections();
        void GetTimeCreatedAndConnected(out uint lowCreated, out uint highCreated, out uint lowConnected, out uint highConnected);
        bool IsConnectedToInternet { get; }
        bool IsConnected { get; }
        int GetConnectivity();
        int GetCategory();
    }
}
