using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using VDesk.Application.Abstractions;
using VDesk.Domain;

namespace VDesk.Engines.Proxmox;

public sealed class ProxmoxRuntimeEngine : IRuntimeEngine
{
    private readonly ProxmoxClusterConfig _config;
    private readonly IVaultService _vault;
    private readonly string _baseUrl;

    public ProxmoxRuntimeEngine(ProxmoxClusterConfig config, IVaultService vault)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        _baseUrl = ProxmoxApiParser.ValidateBaseHttpsUrl(config.BaseUrl);
        _ = ProxmoxApiParser.ValidateApiTokenId(config.TokenId);
    }

    public string ClusterConfigId => _config.Id;
    public string EngineId => $"proxmox:{_config.Id}";
    public string DisplayName => $"Proxmox ({_config.Name})";
    public bool IsSupported => true;

    /// <summary>
    /// Probes /api2/json/version during initial cluster onboarding, verifying API token credentials
    /// and returning the server's X.509 SHA-256 certificate fingerprint for TOFU pinning.
    /// </summary>
    public static async Task<string> ProbeAndCaptureTlsPinAsync(
        string baseUrl,
        string tokenId,
        string tokenSecret,
        CancellationToken ct = default)
    {
        var safeUrl = ProxmoxApiParser.ValidateBaseHttpsUrl(baseUrl);
        var safeTokenId = ProxmoxApiParser.ValidateApiTokenId(tokenId);
        if (string.IsNullOrWhiteSpace(tokenSecret))
        {
            throw new ArgumentException("API Token Secret cannot be empty.", nameof(tokenSecret));
        }

        string? capturedSha256 = null;
        using var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert is null) return false;
                    capturedSha256 = ComputeCertSha256(cert);
                    return true; // Initial TOFU probe captures fingerprint to pin
                }
            }
        };

        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("PVEAPIToken", $"{safeTokenId}={tokenSecret.Trim()}");

        using var resp = await http.GetAsync($"{safeUrl}/api2/json/version", ct);
        resp.EnsureSuccessStatusCode();

        return capturedSha256 ?? throw new CryptographicException("Failed to capture Proxmox TLS certificate.");
    }

    public async Task<IReadOnlyList<ComputeResource>> ListResourcesAsync(CancellationToken ct = default)
    {
        using var http = await CreateAuthenticatedClientAsync(ct);
        using var resp = await http.GetAsync($"{_baseUrl}/api2/json/cluster/resources?type=vm", ct);
        resp.EnsureSuccessStatusCode();

        var json = await resp.Content.ReadAsStringAsync(ct);
        var baseList = ProxmoxApiParser.ParseClusterVmResources(json, EngineId);

        // Enrich running VMs/LXCs with guest IPv4 addresses in parallel (best-effort)
        var enriched = new ComputeResource[baseList.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, baseList.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (idx, token) =>
            {
                var item = baseList[idx];
                if (item.State == ResourceState.Running)
                {
                    var ip = await TryQueryGuestIpv4Async(http, item.ResourceId, token);
                    if (!string.IsNullOrEmpty(ip))
                    {
                        item = item with { IpAddress = ip };
                    }
                }
                enriched[idx] = item;
            });

        return enriched;
    }

    public Task StartAsync(string resourceId, CancellationToken ct = default) =>
        PostVmStatusAsync(resourceId, "start", null, ct);

    public Task ShutdownAsync(string resourceId, CancellationToken ct = default) =>
        PostVmStatusAsync(resourceId, "shutdown", null, ct);

    public Task TurnOffAsync(string resourceId, CancellationToken ct = default) =>
        PostVmStatusAsync(resourceId, "stop", null, ct);

    public Task RestartAsync(string resourceId, CancellationToken ct = default) =>
        PostVmStatusAsync(resourceId, "reboot", null, ct);

    public Task SaveStateAsync(string resourceId, CancellationToken ct = default)
    {
        var vm = ProxmoxApiParser.ParseResourceId(resourceId);
        return vm.VmType == "qemu"
            ? PostVmStatusAsync(resourceId, "suspend", new FormUrlEncodedContent([new KeyValuePair<string, string>("todisk", "1")]), ct)
            : PostVmStatusAsync(resourceId, "shutdown", null, ct);
    }

    public async Task<IReadOnlyList<ResourceSnapshot>> ListSnapshotsAsync(string resourceId, CancellationToken ct = default)
    {
        var vm = ProxmoxApiParser.ParseResourceId(resourceId);
        using var http = await CreateAuthenticatedClientAsync(ct);
        using var resp = await http.GetAsync($"{_baseUrl}/api2/json/nodes/{vm.Node}/{vm.VmType}/{vm.VmId}/snapshot", ct);
        if (!resp.IsSuccessStatusCode) return [];

        var json = await resp.Content.ReadAsStringAsync(ct);
        return ProxmoxApiParser.ParseSnapshots(json);
    }

    public async Task CreateSnapshotAsync(string resourceId, string snapshotName, CancellationToken ct = default)
    {
        var vm = ProxmoxApiParser.ParseResourceId(resourceId);
        var safeSnap = ProxmoxApiParser.ValidateSnapshotIdentifier(snapshotName.Replace(' ', '-'));
        using var http = await CreateAuthenticatedClientAsync(ct);
        using var body = new FormUrlEncodedContent([new KeyValuePair<string, string>("snapname", safeSnap)]);
        using var resp = await http.PostAsync($"{_baseUrl}/api2/json/nodes/{vm.Node}/{vm.VmType}/{vm.VmId}/snapshot", body, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task ApplySnapshotAsync(string resourceId, string snapshotId, CancellationToken ct = default)
    {
        var vm = ProxmoxApiParser.ParseResourceId(resourceId);
        var safeSnap = ProxmoxApiParser.ValidateSnapshotIdentifier(snapshotId);
        using var http = await CreateAuthenticatedClientAsync(ct);
        using var resp = await http.PostAsync($"{_baseUrl}/api2/json/nodes/{vm.Node}/{vm.VmType}/{vm.VmId}/snapshot/{safeSnap}/rollback", null, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task DeleteSnapshotAsync(string resourceId, string snapshotId, CancellationToken ct = default)
    {
        var vm = ProxmoxApiParser.ParseResourceId(resourceId);
        var safeSnap = ProxmoxApiParser.ValidateSnapshotIdentifier(snapshotId);
        using var http = await CreateAuthenticatedClientAsync(ct);
        using var resp = await http.DeleteAsync($"{_baseUrl}/api2/json/nodes/{vm.Node}/{vm.VmType}/{vm.VmId}/snapshot/{safeSnap}", ct);
        resp.EnsureSuccessStatusCode();
    }

    public Task<IReadOnlyList<VirtualSwitchSummary>> ListSwitchesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<VirtualSwitchSummary>>([]);

    public Task<string> CreateVmAsync(VmCreateSpec spec, CancellationToken ct = default) =>
        throw new NotSupportedException("Local VM wizard targets Hyper-V; use Proxmox web console for initial ISO upload.");

    public async Task UpdateHardwareAsync(string resourceId, VmHardwareUpdate update, CancellationToken ct = default)
    {
        var vm = ProxmoxApiParser.ParseResourceId(resourceId);
        var fields = new List<KeyValuePair<string, string>>();
        if (update.CpuCores is >= 1 and <= 128)
        {
            fields.Add(new("cores", update.CpuCores.Value.ToString()));
        }
        if (update.MemoryMB is >= 128 and <= 1_048_576)
        {
            fields.Add(new("memory", update.MemoryMB.Value.ToString()));
        }
        if (fields.Count == 0) return;

        using var http = await CreateAuthenticatedClientAsync(ct);
        using var body = new FormUrlEncodedContent(fields);
        using var resp = await http.PutAsync($"{_baseUrl}/api2/json/nodes/{vm.Node}/{vm.VmType}/{vm.VmId}/config", body, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<DiagnosticCheck>> DiagnoseAsync(CancellationToken ct = default)
    {
        try
        {
            using var http = await CreateAuthenticatedClientAsync(ct);
            using var resp = await http.GetAsync($"{_baseUrl}/api2/json/version", ct);
            resp.EnsureSuccessStatusCode();

            return
            [
                new DiagnosticCheck
                {
                    Title = DisplayName,
                    Severity = DiagnosticSeverity.Ok,
                    Detail = $"Connected to {_baseUrl} · TLS Pin {_config.PinnedTlsCertSha256?[..Math.Min(19, _config.PinnedTlsCertSha256.Length)]}..."
                }
            ];
        }
        catch (Exception ex)
        {
            return
            [
                new DiagnosticCheck
                {
                    Title = DisplayName,
                    Severity = DiagnosticSeverity.Warning,
                    Detail = SecurityValidator.RedactSensitiveText(ex.Message)
                }
            ];
        }
    }

    private async Task PostVmStatusAsync(string resourceId, string action, HttpContent? content, CancellationToken ct)
    {
        var vm = ProxmoxApiParser.ParseResourceId(resourceId);
        using var http = await CreateAuthenticatedClientAsync(ct);
        using var resp = await http.PostAsync($"{_baseUrl}/api2/json/nodes/{vm.Node}/{vm.VmType}/{vm.VmId}/status/{action}", content, ct);
        resp.EnsureSuccessStatusCode();
    }

    private async Task<string?> TryQueryGuestIpv4Async(HttpClient http, string resourceId, CancellationToken ct)
    {
        try
        {
            var vm = ProxmoxApiParser.ParseResourceId(resourceId);
            var endpoint = vm.VmType == "lxc"
                ? $"{_baseUrl}/api2/json/nodes/{vm.Node}/lxc/{vm.VmId}/interfaces"
                : $"{_baseUrl}/api2/json/nodes/{vm.Node}/qemu/{vm.VmId}/agent/network-get-interfaces";

            using var resp = await http.GetAsync(endpoint, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync(ct);
            return ProxmoxApiParser.TryExtractPrimaryIpv4FromInterfacesJson(json);
        }
        catch
        {
            return null;
        }
    }

    private async Task<HttpClient> CreateAuthenticatedClientAsync(CancellationToken ct)
    {
        var secret = await _vault.GetSecretAsync(_config.VaultCredentialId, ct);
        if (string.IsNullOrWhiteSpace(secret))
        {
            throw new InvalidOperationException($"API token secret for Proxmox cluster '{_config.Name}' is missing from Vault.");
        }

        var expectedPin = _config.PinnedTlsCertSha256;
        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                {
                    if (cert is null) return false;
                    // Strict Pin Check if pinned
                    if (!string.IsNullOrWhiteSpace(expectedPin))
                    {
                        var actualPin = ComputeCertSha256(cert);
                        return CryptographicOperations.FixedTimeEquals(
                            Encoding.ASCII.GetBytes(expectedPin),
                            Encoding.ASCII.GetBytes(actualPin));
                    }

                    return errors == SslPolicyErrors.None;
                }
            }
        };

        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("PVEAPIToken", $"{_config.TokenId}={secret.Trim()}");
        return http;
    }

    public static string ComputeCertSha256(X509Certificate cert)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(cert.GetRawCertData(), hash);
        return "SHA256:" + Convert.ToHexString(hash);
    }
}
