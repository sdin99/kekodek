using System.Text.Json;
using VDesk.Domain;

namespace VDesk.Engines.Containers;

/// <summary>
/// Parses Docker / Podman Engine REST API (/containers/json?all=1) responses cleanly without heavy third-party SDKs.
/// </summary>
public static class ContainerApiParser
{
    public static IReadOnlyList<ComputeResource> ParseContainersJson(string json, string engineId = "containers")
    {
        if (string.IsNullOrWhiteSpace(json)) return [];

        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];

        var list = new List<ComputeResource>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var rawId = item.TryGetProperty("Id", out var idEl) ? idEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(rawId) || rawId.Length < 12) continue;

            string safeId;
            try
            {
                safeId = SecurityValidator.ValidateContainerId(rawId[..Math.Min(12, rawId.Length)]);
            }
            catch
            {
                continue;
            }

            var displayName = safeId;
            if (item.TryGetProperty("Names", out var namesEl) &&
                namesEl.ValueKind == JsonValueKind.Array &&
                namesEl.GetArrayLength() > 0)
            {
                var first = namesEl[0].GetString()?.TrimStart('/');
                if (!string.IsNullOrWhiteSpace(first)) displayName = first;
            }

            var image = item.TryGetProperty("Image", out var imgEl) ? imgEl.GetString() ?? "container" : "container";
            if (image.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && image.Length > 19)
            {
                image = image[7..19];
            }

            var stateStr = item.TryGetProperty("State", out var stEl) ? stEl.GetString() ?? string.Empty : string.Empty;
            var mappedState = stateStr.ToLowerInvariant() switch
            {
                "running" => ResourceState.Running,
                "paused" => ResourceState.Paused,
                "restarting" or "created" => ResourceState.Starting,
                "removing" => ResourceState.Stopping,
                _ => ResourceState.Off
            };

            var portsSummary = FormatPublishedPorts(item);
            var summaryLabel = string.IsNullOrEmpty(portsSummary) ? image : $"{image} · {portsSummary}";

            list.Add(new ComputeResource
            {
                EngineId = engineId,
                ResourceId = safeId,
                Name = displayName,
                Kind = ComputeKind.Container,
                State = mappedState,
                SwitchOrNetwork = summaryLabel
            });
        }

        return list.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string FormatPublishedPorts(JsonElement containerEl)
    {
        if (!containerEl.TryGetProperty("Ports", out var portsEl) || portsEl.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var mappings = new List<string>();
        foreach (var p in portsEl.EnumerateArray())
        {
            if (p.TryGetProperty("PublicPort", out var pubEl) &&
                p.TryGetProperty("PrivatePort", out var privEl) &&
                pubEl.TryGetInt32(out var pubPort) &&
                privEl.TryGetInt32(out var privPort))
            {
                var proto = p.TryGetProperty("Type", out var tEl) ? tEl.GetString() ?? "tcp" : "tcp";
                var entry = $"{pubPort}→{privPort}/{proto}";
                if (!mappings.Contains(entry)) mappings.Add(entry);
            }
        }

        return mappings.Count == 0 ? string.Empty : string.Join(", ", mappings.Take(3));
    }
}
