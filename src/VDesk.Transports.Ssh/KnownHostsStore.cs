using System.Security.Cryptography;
using System.Text.Json;
using VDesk.Domain;

namespace VDesk.Transports.Ssh;

public enum HostKeyCheckStatus
{
    TrustedMatch,
    UnknownFirstSeen,
    MismatchDanger
}

public sealed record PinnedHostKey
{
    public required string EndpointKey { get; init; }
    public required string Algorithm { get; init; }
    public required string Sha256Fingerprint { get; init; }
    public DateTimeOffset PinnedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record HostKeyEvaluation(
    HostKeyCheckStatus Status,
    string EndpointKey,
    string Algorithm,
    string PresentedFingerprint,
    string? ExpectedFingerprint);

public sealed class KnownHostsStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, MaxDepth = 8 };
    private readonly string _filePath;
    private readonly Action<string>? _directoryHardener;
    private readonly Action<string>? _fileHardener;
    private readonly object _sync = new();
    private Dictionary<string, PinnedHostKey>? _cache;

    public KnownHostsStore(
        string? filePath = null,
        Action<string>? directoryHardener = null,
        Action<string>? fileHardener = null)
    {
        _filePath = filePath ?? Path.Combine(AppBranding.DataDirectory, "known_hosts.json");
        _directoryHardener = directoryHardener;
        _fileHardener = fileHardener;
    }

    public static string ComputeSha256Fingerprint(ReadOnlySpan<byte> hostKeyBytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(hostKeyBytes, hash);
        return "SHA256:" + Convert.ToBase64String(hash).TrimEnd('=');
    }

    public static string FormatEndpointKey(string host, int port) =>
        $"[{host.Trim().ToLowerInvariant()}]:{port}";

    public HostKeyEvaluation Evaluate(string host, int port, string algorithm, ReadOnlySpan<byte> hostKeyBytes)
    {
        var endpointKey = FormatEndpointKey(host, port);
        var presented = ComputeSha256Fingerprint(hostKeyBytes);

        lock (_sync)
        {
            var map = EnsureLoaded();
            if (!map.TryGetValue(endpointKey, out var existing))
            {
                return new HostKeyEvaluation(HostKeyCheckStatus.UnknownFirstSeen, endpointKey, algorithm, presented, null);
            }

            if (string.Equals(existing.Sha256Fingerprint, presented, StringComparison.Ordinal) &&
                string.Equals(existing.Algorithm, algorithm, StringComparison.OrdinalIgnoreCase))
            {
                return new HostKeyEvaluation(HostKeyCheckStatus.TrustedMatch, endpointKey, algorithm, presented, existing.Sha256Fingerprint);
            }

            return new HostKeyEvaluation(HostKeyCheckStatus.MismatchDanger, endpointKey, algorithm, presented, existing.Sha256Fingerprint);
        }
    }

    public void PinHostKey(string host, int port, string algorithm, string sha256Fingerprint)
    {
        var endpointKey = FormatEndpointKey(host, port);
        lock (_sync)
        {
            var map = EnsureLoaded();
            map[endpointKey] = new PinnedHostKey
            {
                EndpointKey = endpointKey,
                Algorithm = algorithm,
                Sha256Fingerprint = sha256Fingerprint,
                PinnedAtUtc = DateTimeOffset.UtcNow
            };
            SaveInternal(map);
        }
    }

    public IReadOnlyList<PinnedHostKey> ListAll()
    {
        lock (_sync)
        {
            var map = EnsureLoaded();
            return map.Values.OrderBy(k => k.EndpointKey, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public bool Remove(string endpointKey)
    {
        if (string.IsNullOrWhiteSpace(endpointKey)) return false;
        lock (_sync)
        {
            var map = EnsureLoaded();
            if (!map.Remove(endpointKey)) return false;
            SaveInternal(map);
            return true;
        }
    }

    private Dictionary<string, PinnedHostKey> EnsureLoaded()
    {
        if (_cache is not null) return _cache;
        _cache = new Dictionary<string, PinnedHostKey>(StringComparer.OrdinalIgnoreCase);

        if (!File.Exists(_filePath)) return _cache;
        var info = new FileInfo(_filePath);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > 5 * 1024 * 1024)
        {
            throw new InvalidOperationException("known_hosts.json failed security validation.");
        }

        var list = JsonSerializer.Deserialize<List<PinnedHostKey>>(File.ReadAllText(_filePath), JsonOpts);
        if (list is not null)
        {
            foreach (var item in list)
            {
                _cache[item.EndpointKey] = item;
            }
        }

        return _cache;
    }

    private void SaveInternal(Dictionary<string, PinnedHostKey> map)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            _directoryHardener?.Invoke(dir);
        }

        var tmp = _filePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(map.Values.OrderBy(x => x.EndpointKey), JsonOpts));
        _fileHardener?.Invoke(tmp);
        File.Move(tmp, _filePath, overwrite: true);
        _fileHardener?.Invoke(_filePath);
    }
}
