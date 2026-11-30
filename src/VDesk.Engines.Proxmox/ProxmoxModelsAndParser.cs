using System.Text.Json;
using System.Text.RegularExpressions;
using VDesk.Domain;

namespace VDesk.Engines.Proxmox;

public readonly record struct ProxmoxVmRef(string Node, string VmType, int VmId)
{
    public override string ToString() => $"{Node}/{VmType}/{VmId}";
}

public static partial class ProxmoxApiParser
{
    [GeneratedRegex(@"^[a-zA-Z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex NodeOrSnapIdentifierRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9._-]+@[a-zA-Z0-9._-]+![a-zA-Z0-9._-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ApiTokenIdRegex();

    public static string ValidateBaseHttpsUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) ||
            !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Proxmox API URL must be a valid HTTPS URL (e.g. https://192.168.0.42:8006).", nameof(rawUrl));
        }

        return $"{uri.Scheme}://{uri.Authority}";
    }

    public static string ValidateApiTokenId(string? tokenId)
    {
        if (string.IsNullOrWhiteSpace(tokenId) || !ApiTokenIdRegex().IsMatch(tokenId.Trim()))
        {
            throw new ArgumentException("Invalid Proxmox Token ID. Expected format: user@realm!tokenName (e.g. root@pam!kekodek).", nameof(tokenId));
        }

        return tokenId.Trim();
    }

    /// <summary>
    /// Strictly validates composite Proxmox resource IDs ('node/qemu/100' or 'node/lxc/105') to block URL path injection.
    /// </summary>
    public static ProxmoxVmRef ParseResourceId(string? resourceId)
    {
        if (string.IsNullOrWhiteSpace(resourceId))
        {
            throw new ArgumentException("Proxmox resource identifier cannot be empty.", nameof(resourceId));
        }

        var parts = resourceId.Trim().Split('/');
        if (parts.Length != 3)
        {
            throw new ArgumentException("Invalid Proxmox resource identifier format. Expected 'node/qemu/vmid' or 'node/lxc/vmid'.", nameof(resourceId));
        }

        var node = parts[0];
        var type = parts[1].ToLowerInvariant();
        if (!NodeOrSnapIdentifierRegex().IsMatch(node) ||
            type is not ("qemu" or "lxc") ||
            !int.TryParse(parts[2], out var vmid) ||
            vmid is < 100 or > 999_999_999)
        {
            throw new ArgumentException($"Unsafe or out-of-range Proxmox resource identifier '{resourceId}'.", nameof(resourceId));
        }

        return new ProxmoxVmRef(node, type, vmid);
    }

    public static string ValidateSnapshotIdentifier(string? snapName)
    {
        if (string.IsNullOrWhiteSpace(snapName) || !NodeOrSnapIdentifierRegex().IsMatch(snapName.Trim()))
        {
            throw new ArgumentException("Proxmox snapshot names allow letters, digits, hyphens, and underscores (1-64 chars).", nameof(snapName));
        }

        return snapName.Trim();
    }

    public static IReadOnlyList<ComputeResource> ParseClusterVmResources(string json, string engineId)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];

        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
        if (!doc.RootElement.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var results = new List<ComputeResource>();
        foreach (var item in dataEl.EnumerateArray())
        {
            // Skip VM templates (template == 1)
            if (item.TryGetProperty("template", out var tplEl) && tplEl.ValueKind == JsonValueKind.Number && tplEl.GetInt32() == 1)
            {
                continue;
            }

            var node = item.TryGetProperty("node", out var nEl) ? nEl.GetString() : null;
            var type = item.TryGetProperty("type", out var tEl) ? tEl.GetString()?.ToLowerInvariant() : null;
            var vmid = item.TryGetProperty("vmid", out var idEl) && idEl.TryGetInt32(out var v) ? v : 0;

            if (string.IsNullOrWhiteSpace(node) || type is not ("qemu" or "lxc") || vmid < 100)
            {
                continue;
            }

            var name = item.TryGetProperty("name", out var nameEl) && !string.IsNullOrWhiteSpace(nameEl.GetString())
                ? nameEl.GetString()!
                : $"{type}-{vmid}";

            var status = item.TryGetProperty("status", out var stEl) ? stEl.GetString()?.ToLowerInvariant() : "unknown";
            var mappedState = status switch
            {
                "running" => ResourceState.Running,
                "stopped" => ResourceState.Off,
                "paused" or "suspended" => ResourceState.Paused,
                _ => ResourceState.Unknown
            };

            var cores = item.TryGetProperty("maxcpu", out var cpuMaxEl) && cpuMaxEl.TryGetInt32(out var c) ? c : 1;
            var cpuRatio = item.TryGetProperty("cpu", out var cpuEl) && cpuEl.TryGetDouble(out var cr) ? cr : 0.0;
            var maxMemBytes = item.TryGetProperty("maxmem", out var memEl) && memEl.TryGetInt64(out var mb) ? mb : 0L;
            var uptimeSec = item.TryGetProperty("uptime", out var upEl) && upEl.TryGetInt64(out var u) ? u : 0L;

            results.Add(new ComputeResource
            {
                EngineId = engineId,
                ResourceId = $"{node}/{type}/{vmid}",
                Name = name,
                Kind = type == "lxc" ? ComputeKind.LxcContainer : ComputeKind.VirtualMachine,
                State = mappedState,
                CpuCores = cores,
                CpuUsagePercent = Math.Round(Math.Clamp(cpuRatio * 100.0, 0, 100), 1),
                MemoryAssignedMB = maxMemBytes / (1024L * 1024L),
                SwitchOrNetwork = $"PVE:{node} · #{vmid} ({type.ToUpperInvariant()})",
                DetectedOs = type == "lxc" ? GuestOsKind.Linux : OsClassifier.ClassifyFromText(name),
                Uptime = uptimeSec > 0 ? TimeSpan.FromSeconds(uptimeSec) : TimeSpan.Zero
            });
        }

        return results.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static IReadOnlyList<ResourceSnapshot> ParseSnapshots(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
        if (!doc.RootElement.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<ResourceSnapshot>();
        foreach (var item in dataEl.EnumerateArray())
        {
            var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || string.Equals(name, "current", StringComparison.OrdinalIgnoreCase))
            {
                continue; // Proxmox returns a synthetic "current" row representing live state
            }

            var snapTime = item.TryGetProperty("snaptime", out var tEl) && tEl.TryGetInt64(out var unix)
                ? DateTimeOffset.FromUnixTimeSeconds(unix)
                : DateTimeOffset.UtcNow;

            var parent = item.TryGetProperty("parent", out var pEl) ? pEl.GetString() : null;
            list.Add(new ResourceSnapshot
            {
                Id = name,
                Name = name,
                CreatedAt = snapTime,
                ParentId = parent
            });
        }

        return list.OrderByDescending(s => s.CreatedAt).ToList();
    }

    public static string? TryExtractPrimaryIpv4FromInterfacesJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            if (!doc.RootElement.TryGetProperty("data", out var dataEl)) return null;

            // LXC /interfaces returns data: [ { "name": "eth0", "inet": "192.168.0.55/24" } ]
            if (dataEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var iface in dataEl.EnumerateArray())
                {
                    var ifName = iface.TryGetProperty("name", out var n) ? n.GetString() : string.Empty;
                    if (string.Equals(ifName, "lo", StringComparison.OrdinalIgnoreCase)) continue;
                    if (iface.TryGetProperty("inet", out var inetEl) && inetEl.GetString() is { Length: > 0 } cidr)
                    {
                        var ip = cidr.Split('/')[0];
                        if (!ip.StartsWith("127.", StringComparison.Ordinal)) return ip;
                    }
                }
            }

            // QEMU Guest Agent /agent/network-get-interfaces returns data: { "result": [ { "name": "eth0", "ip-addresses": [...] } ] }
            if (dataEl.ValueKind == JsonValueKind.Object &&
                dataEl.TryGetProperty("result", out var resArr) &&
                resArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var iface in resArr.EnumerateArray())
                {
                    var ifName = iface.TryGetProperty("name", out var n) ? n.GetString() : string.Empty;
                    if (string.Equals(ifName, "lo", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!iface.TryGetProperty("ip-addresses", out var ipArr) || ipArr.ValueKind != JsonValueKind.Array) continue;

                    foreach (var ipEntry in ipArr.EnumerateArray())
                    {
                        var ipType = ipEntry.TryGetProperty("ip-address-type", out var t) ? t.GetString() : null;
                        var ipAddr = ipEntry.TryGetProperty("ip-address", out var a) ? a.GetString() : null;
                        if (string.Equals(ipType, "ipv4", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(ipAddr) &&
                            !ipAddr.StartsWith("127.", StringComparison.Ordinal) &&
                            !ipAddr.StartsWith("169.254.", StringComparison.Ordinal))
                        {
                            return ipAddr;
                        }
                    }
                }
            }
        }
        catch
        {
            // Best-effort guest IP enrichment
        }

        return null;
    }
}
