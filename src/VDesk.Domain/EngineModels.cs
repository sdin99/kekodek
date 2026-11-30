namespace VDesk.Domain;

public sealed record ComputeResource
{
    public required string EngineId { get; init; }
    public required string ResourceId { get; init; }
    public required string Name { get; init; }
    public ComputeKind Kind { get; init; } = ComputeKind.VirtualMachine;
    public ResourceState State { get; init; } = ResourceState.Unknown;
    public int CpuCores { get; init; }
    public double CpuUsagePercent { get; init; }
    public long MemoryAssignedMB { get; init; }
    public string? SwitchOrNetwork { get; init; }
    public string? IpAddress { get; init; }
    public string? AttachedIsoPath { get; init; }
    public TimeSpan Uptime { get; init; }
    public int Generation { get; init; } = 2;
    public GuestOsKind DetectedOs { get; init; } = GuestOsKind.Auto;
    public string? GuestOsDetail { get; init; }
}

public sealed record ResourceSnapshot
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public string? ParentId { get; init; }
}

public sealed record VirtualSwitchSummary
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string SwitchType { get; init; }
    public string? SubnetOrAdapter { get; init; }
    public int AttachedCount { get; init; }
}

public sealed record VmCreateSpec
{
    public required string Name { get; init; }
    public string StorageRoot { get; init; } = @"C:\Hyper-V";
    public GuestOsKind GuestOs { get; init; } = GuestOsKind.Windows;
    public int Generation { get; init; } = 2;
    public int CpuCores { get; init; } = 4;
    public long MemoryMB { get; init; } = 6144;
    public int DiskSizeGB { get; init; } = 100;
    public string? SwitchName { get; init; } = "Default Switch";
    public string? IsoPath { get; init; }
    public bool EnableSecureBoot { get; init; } = true;
    public bool EnableTpm { get; init; } = true;
    public bool ApplyIsolatedLanBlockAcl { get; init; }
    public string? AllowedNasSmbIp { get; init; }
}

public sealed record VmHardwareUpdate
{
    public int? CpuCores { get; init; }
    public long? MemoryMB { get; init; }
    public string? SwitchName { get; init; }
    public string? IsoPath { get; init; }
    public bool EjectIso { get; init; }
}

public sealed record HostTelemetry
{
    public double CpuPercent { get; init; }
    public long TotalMemoryMB { get; init; }
    public long UsedMemoryMB { get; init; }
    public long FreeMemoryMB => Math.Max(0, TotalMemoryMB - UsedMemoryMB);
}

public sealed record DiagnosticCheck
{
    public required string Title { get; init; }
    public required DiagnosticSeverity Severity { get; init; }
    public required string Detail { get; init; }
    public string? FixCommand { get; init; }
}

/// <summary>
/// Auditable, injection-checked elevated operation preview shown to the user before requesting one-shot UAC approval.
/// </summary>
public sealed record ElevatedScriptPreview
{
    public required string Title { get; init; }
    public required string Reason { get; init; }
    public required string ScriptContent { get; init; }
}

public static class OsClassifier
{
    private static readonly string[] LinuxTokens =
    [
        "linux", "ubuntu", "debian", "rocky", "alma", "centos", "rhel", "fedora",
        "kali", "arch", "suse", "alpine", "freebsd", "nixos", "proxmox", "pve",
        "cka", "k8s", "kube", "talos", "flatcar", "coreos", "raspbian"
    ];

    private static readonly string[] WindowsTokens =
    [
        "windows", "win10", "win11", "win20", "win-", "-win", "w11", "w10",
        "server20", "mssql", "-dc", "dc1", "dc2", "-sql", "sql1", "sql2"
    ];

    public static GuestOsKind ClassifyFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return GuestOsKind.Auto;
        var lower = text.ToLowerInvariant();

        foreach (var token in LinuxTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
            {
                return GuestOsKind.Linux;
            }
        }

        foreach (var token in WindowsTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
            {
                return GuestOsKind.Windows;
            }
        }

        return GuestOsKind.Auto;
    }

    public static GuestOsKind Resolve(ConnectionNode node, ComputeResource? live = null)
    {
        if (node.OsOverride != GuestOsKind.Auto)
        {
            return node.OsOverride;
        }

        if (live is not null)
        {
            if (live.Kind == ComputeKind.Container) return GuestOsKind.Container;
            if (live.Kind is ComputeKind.WslDistro or ComputeKind.LxcContainer) return GuestOsKind.Linux;
            if (live.DetectedOs != GuestOsKind.Auto) return live.DetectedOs;

            var fromGuestDetail = ClassifyFromText(live.GuestOsDetail);
            if (fromGuestDetail != GuestOsKind.Auto) return fromGuestDetail;

            var fromIso = ClassifyFromText(live.AttachedIsoPath);
            if (fromIso != GuestOsKind.Auto) return fromIso;

            var fromLiveName = ClassifyFromText(live.Name);
            if (fromLiveName != GuestOsKind.Auto) return fromLiveName;
        }

        if (node.Runtime is { } rt)
        {
            if (string.Equals(rt.EngineId, "wsl", StringComparison.OrdinalIgnoreCase)) return GuestOsKind.Linux;
            if (string.Equals(rt.EngineId, "containers", StringComparison.OrdinalIgnoreCase)) return GuestOsKind.Container;
        }

        var fromName = ClassifyFromText(node.Name);
        if (fromName != GuestOsKind.Auto) return fromName;

        if (!string.IsNullOrWhiteSpace(node.Username))
        {
            var u = node.Username.Trim().ToLowerInvariant();
            if (u is "root" or "ubuntu" or "debian" or "ec2-user" or "rocky" or "centos" or "admin" && node.Transport == TransportKind.Ssh)
            {
                return GuestOsKind.Linux;
            }
            if (u is "administrator")
            {
                return GuestOsKind.Windows;
            }
        }

        return node.Transport switch
        {
            TransportKind.Ssh => GuestOsKind.Linux,
            TransportKind.Rdp or TransportKind.HyperVConsole => GuestOsKind.Windows,
            _ => GuestOsKind.Auto
        };
    }
}
