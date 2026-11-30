using VDesk.Domain;

namespace VDesk.Application.Abstractions;

/// <summary>
/// Compute runtime engine (Hyper-V, WSL2, Docker/Podman/containerd, Proxmox VE, Apple Virtualization).
/// </summary>
public interface IRuntimeEngine
{
    string EngineId { get; }
    string DisplayName { get; }
    bool IsSupported { get; }

    Task<IReadOnlyList<ComputeResource>> ListResourcesAsync(CancellationToken ct = default);
    Task StartAsync(string resourceId, CancellationToken ct = default);
    Task ShutdownAsync(string resourceId, CancellationToken ct = default);
    Task TurnOffAsync(string resourceId, CancellationToken ct = default);
    Task RestartAsync(string resourceId, CancellationToken ct = default);
    Task SaveStateAsync(string resourceId, CancellationToken ct = default);

    Task<IReadOnlyList<ResourceSnapshot>> ListSnapshotsAsync(string resourceId, CancellationToken ct = default);
    Task CreateSnapshotAsync(string resourceId, string snapshotName, CancellationToken ct = default);
    Task ApplySnapshotAsync(string resourceId, string snapshotId, CancellationToken ct = default);
    Task DeleteSnapshotAsync(string resourceId, string snapshotId, CancellationToken ct = default);

    Task<IReadOnlyList<VirtualSwitchSummary>> ListSwitchesAsync(CancellationToken ct = default);
    Task<string> CreateVmAsync(VmCreateSpec spec, CancellationToken ct = default);
    Task UpdateHardwareAsync(string resourceId, VmHardwareUpdate update, CancellationToken ct = default);
    Task<IReadOnlyList<DiagnosticCheck>> DiagnoseAsync(CancellationToken ct = default);
}

/// <summary>
/// Unified virtual file system for SFTP, FTP/FTPS, WSL2, and Container filesystems.
/// </summary>
public sealed record VfsEntry(string Name, string FullPath, bool IsDirectory, long SizeBytes, DateTimeOffset ModifiedAt);

public interface IVirtualFileSystem : IAsyncDisposable
{
    string Scheme { get; }
    Task<IReadOnlyList<VfsEntry>> ListDirectoryAsync(string path, CancellationToken ct = default);
    Task UploadAsync(string localPath, string remotePath, IProgress<double>? progress = null, CancellationToken ct = default);
    Task DownloadAsync(string remotePath, string localPath, IProgress<double>? progress = null, CancellationToken ct = default);
    Task DeleteAsync(string remotePath, bool isDirectory, CancellationToken ct = default);
}

/// <summary>
/// Two-tier encrypted secret vault (OS Keystore + AES-256-GCM + optional Master Password & auto-lock).
/// </summary>
public interface IVaultService : IDisposable
{
    bool HasMasterPassword { get; }
    bool IsLocked { get; }

    Task SetSecretAsync(string credentialId, string secret, CancellationToken ct = default);
    Task<string?> GetSecretAsync(string credentialId, CancellationToken ct = default);
    Task DeleteSecretAsync(string credentialId, CancellationToken ct = default);

    Task EnableMasterPasswordAsync(string masterPassword, CancellationToken ct = default);
    Task DisableMasterPasswordAsync(string currentMasterPassword, CancellationToken ct = default);
    Task<bool> UnlockAsync(string masterPassword, CancellationToken ct = default);
    void Lock();
}

public interface IHostMonitor
{
    Task<HostTelemetry> SampleAsync(CancellationToken ct = default);
}

/// <summary>
/// Least-privilege helper: VDesk runs as standard user (asInvoker) and builds auditable one-shot UAC scripts
/// only when host-level network ACL or permission setup explicitly requires administrator consent.
/// </summary>
public interface IElevationService
{
    ElevatedScriptPreview BuildGrantVmConnectAccessPreview(string vmName, string userAccount);
    ElevatedScriptPreview BuildHyperVIsolationAclPreview(string vmName, string? allowedNasSmbIpv4 = null);
    ElevatedScriptPreview BuildCreateVirtualSwitchPreview(string switchName, string switchType);
    ElevatedScriptPreview BuildCustomExtendedAclRulePreview(string vmName, string direction, string action, string protocol, string remoteIpOrCidr, int remotePort, int weight);
    ElevatedScriptPreview BuildResizeVhdxPreview(string vhdxPath, int newSizeGb);
    Task<int> ExecuteApprovedPreviewAsync(ElevatedScriptPreview preview, CancellationToken ct = default);
}

