using System.Management;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace VDesk.Engines.HyperV;

/// <summary>
/// Resolves running Hyper-V guest IPv4 addresses without entering the guest:
/// 1) Msvm_GuestNetworkAdapterConfiguration (KVP data exchange — Windows guests, Linux with hv_kvp_daemon / hyperv-daemons)
/// 2) Fallback: VM synthetic NIC MAC → host IPv4 neighbor (ARP) table (works for Default Switch / NAT guests that have talked to the host).
/// </summary>
internal static partial class GuestIpResolver
{
    [GeneratedRegex(@"([0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12})", RegexOptions.CultureInvariant)]
    private static partial Regex GuidRegex();

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern int GetIpNetTable(IntPtr pIpNetTable, ref int pdwSize, bool bOrder);

    private const int ErrorInsufficientBuffer = 122;
    private const int MibIpNetRowSize = 24; // dwIndex(4) + dwPhysAddrLen(4) + bPhysAddr[8] + dwAddr(4) + dwType(4)

    public static Dictionary<string, string> ResolveRunningVmIpv4(ManagementScope scope, IEnumerable<string> runningVmIds)
    {
        var wanted = new HashSet<string>(runningVmIds, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return result;

        // 1) KVP-reported guest adapter configuration
        try
        {
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT InstanceID, IPAddresses FROM Msvm_GuestNetworkAdapterConfiguration"));
            using var col = searcher.Get();
            foreach (var mo in col.Cast<ManagementObject>())
            {
                using (mo)
                {
                    var vmId = ExtractFirstGuid(mo["InstanceID"]?.ToString());
                    if (vmId is null || !wanted.Contains(vmId) || result.ContainsKey(vmId)) continue;
                    if (mo["IPAddresses"] is string[] ips && PickUsableIpv4(ips) is { } ip)
                    {
                        result[vmId] = ip;
                    }
                }
            }
        }
        catch
        {
            // KVP enrichment is best-effort
        }

        var missing = wanted.Where(id => !result.ContainsKey(id)).ToList();
        if (missing.Count == 0) return result;

        // 2) MAC → host ARP neighbor fallback
        try
        {
            var arp = ReadHostIpv4NeighborTable();
            if (arp.Count == 0) return result;

            var missingSet = new HashSet<string>(missing, StringComparer.OrdinalIgnoreCase);
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT InstanceID, Address FROM Msvm_SyntheticEthernetPortSettingData"));
            using var col = searcher.Get();
            foreach (var mo in col.Cast<ManagementObject>())
            {
                using (mo)
                {
                    var vmId = ExtractFirstGuid(mo["InstanceID"]?.ToString());
                    if (vmId is null || !missingSet.Contains(vmId) || result.ContainsKey(vmId)) continue;
                    var mac = NormalizeMac(mo["Address"]?.ToString());
                    if (mac is not null && arp.TryGetValue(mac, out var ip))
                    {
                        result[vmId] = ip;
                    }
                }
            }
        }
        catch
        {
            // ARP fallback is best-effort
        }

        return result;
    }

    internal static string? PickUsableIpv4(IEnumerable<string> candidates)
    {
        foreach (var raw in candidates)
        {
            if (!IPAddress.TryParse(raw, out var addr) || addr.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
            var b = addr.GetAddressBytes();
            if (b[0] == 127 || (b[0] == 169 && b[1] == 254) || b[0] == 0) continue;
            return addr.ToString();
        }
        return null;
    }

    private static string? ExtractFirstGuid(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var m = GuidRegex().Match(text);
        return m.Success && Guid.TryParse(m.Value, out var g) ? g.ToString("D").ToUpperInvariant() : null;
    }

    private static string? NormalizeMac(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var hex = new string(raw.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        return hex.Length == 12 && hex != "000000000000" ? hex : null;
    }

    private static Dictionary<string, string> ReadHostIpv4NeighborTable()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var size = 0;
        var rc = GetIpNetTable(IntPtr.Zero, ref size, false);
        if (rc != ErrorInsufficientBuffer || size <= 0) return map;

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetIpNetTable(buffer, ref size, false) != 0) return map;
            var count = Marshal.ReadInt32(buffer);
            var rowBase = buffer + 4;
            var mac = new byte[6];
            for (var i = 0; i < count; i++)
            {
                var row = rowBase + (i * MibIpNetRowSize);
                var macLen = Marshal.ReadInt32(row, 4);
                var type = Marshal.ReadInt32(row, 20);
                if (macLen != 6 || type == 2) continue; // 2 = invalid entry

                for (var k = 0; k < 6; k++) mac[k] = Marshal.ReadByte(row, 8 + k);
                var macHex = Convert.ToHexString(mac);
                if (macHex is "000000000000" or "FFFFFFFFFFFF") continue;

                var addr = new IPAddress(BitConverter.GetBytes(Marshal.ReadInt32(row, 16)));
                if (PickUsableIpv4([addr.ToString()]) is { } ip)
                {
                    map[macHex] = ip;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return map;
    }
}
