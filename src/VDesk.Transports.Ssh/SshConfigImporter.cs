using VDesk.Domain;

namespace VDesk.Transports.Ssh;

public sealed record ImportedSshHost
{
    public required string Alias { get; init; }
    public required string HostName { get; init; }
    public int Port { get; init; } = 22;
    public string? User { get; init; }
    public string? IdentityFile { get; init; }
}

/// <summary>
/// Hardened OpenSSH config parser that imports strictly declarative Host/HostName/Port/User/IdentityFile directives
/// and explicitly ignores ProxyCommand, LocalCommand, and Match exec to eliminate RCE vectors (CVE-2023-51385 class).
/// </summary>
public static class SshConfigImporter
{
    public static IReadOnlyList<ImportedSshHost> ParseConfigText(string configContent)
    {
        if (string.IsNullOrWhiteSpace(configContent)) return [];

        var results = new List<ImportedSshHost>();
        string? currentAlias = null;
        string? hostName = null;
        string? user = null;
        string? identityFile = null;
        var port = 22;

        void FlushCurrent()
        {
            if (string.IsNullOrWhiteSpace(currentAlias) ||
                currentAlias.Contains('*') ||
                currentAlias.Contains('?'))
            {
                return;
            }

            try
            {
                var safeAlias = SecurityValidator.ValidateSafeResourceName(currentAlias, "Host");
                var targetHost = string.IsNullOrWhiteSpace(hostName) ? safeAlias : hostName.Trim();
                if (targetHost.IndexOfAny(['\'', '"', ';', '|', '&', '`', '$', ' ', '\r', '\n', '\0']) >= 0)
                {
                    return; // Skip unsafe hostnames
                }

                results.Add(new ImportedSshHost
                {
                    Alias = safeAlias,
                    HostName = targetHost,
                    Port = Math.Clamp(port, 1, 65535),
                    User = string.IsNullOrWhiteSpace(user) ? null : user.Trim(),
                    IdentityFile = ExpandTildePath(identityFile)
                });
            }
            catch
            {
                // Skip invalid entries cleanly
            }
        }

        using var reader = new StringReader(configContent);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

            // Strip inline comments outside quotes
            var hashIdx = trimmed.IndexOf('#');
            if (hashIdx > 0) trimmed = trimmed[..hashIdx].Trim();

            var sepIdx = trimmed.IndexOfAny([' ', '\t', '=']);
            if (sepIdx <= 0) continue;

            var key = trimmed[..sepIdx].Trim();
            var val = trimmed[(sepIdx + 1)..].Trim().TrimStart('=').Trim().Trim('"');
            if (val.Length == 0) continue;

            if (key.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                FlushCurrent();
                currentAlias = val.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                hostName = null;
                user = null;
                identityFile = null;
                port = 22;
            }
            else if (key.Equals("Match", StringComparison.OrdinalIgnoreCase))
            {
                FlushCurrent();
                currentAlias = null; // Ignore Match blocks (including Match exec)
            }
            else if (currentAlias is not null)
            {
                if (key.Equals("HostName", StringComparison.OrdinalIgnoreCase))
                {
                    hostName = val;
                }
                else if (key.Equals("User", StringComparison.OrdinalIgnoreCase))
                {
                    user = val;
                }
                else if (key.Equals("Port", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, out var p))
                {
                    port = p;
                }
                else if (key.Equals("IdentityFile", StringComparison.OrdinalIgnoreCase))
                {
                    identityFile = val;
                }
                // ProxyCommand / LocalCommand / PermitLocalCommand are intentionally ignored for security!
            }
        }

        FlushCurrent();
        return results;
    }

    private static string? ExpandTildePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.StartsWith("~/", StringComparison.Ordinal) || raw.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.GetFullPath(Path.Combine(home, raw[2..]));
        }
        return raw;
    }
}
