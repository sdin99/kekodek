using System.Diagnostics;
using System.Text;
using VDesk.Application.Abstractions;
using VDesk.Domain;

namespace VDesk.Engines.Wsl;

public sealed class WslRuntimeEngine : IRuntimeEngine
{
    public string EngineId => "wsl";
    public string DisplayName => "WSL2 Linux";

    public bool IsSupported => File.Exists(GetWslExePath());

    public async Task<IReadOnlyList<ComputeResource>> ListResourcesAsync(CancellationToken ct = default)
    {
        if (!IsSupported) return [];

        var (exitCode, stdout) = await RunWslCommandAsync(["--list", "--verbose"], ct);
        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout)) return [];

        var parsed = WslOutputParser.ParseListVerbose(stdout);
        var vmmemMb = parsed.Any(d => d.State == ResourceState.Running) ? SampleVmmemWorkingSetMb() : 0L;
        return parsed.Select(d => new ComputeResource
        {
            EngineId = EngineId,
            ResourceId = d.Name,
            Name = d.Name,
            Kind = ComputeKind.WslDistro,
            State = d.State,
            Generation = d.Version,
            MemoryAssignedMB = d.State == ResourceState.Running ? vmmemMb : 0L,
            DetectedOs = GuestOsKind.Linux,
            SwitchOrNetwork = $"WSL{d.Version}" + (d.IsDefault ? " · Default" : string.Empty)
        }).ToList();
    }

    private static long SampleVmmemWorkingSetMb()
    {
        try
        {
            long bytes = 0;
            foreach (var name in new[] { "vmmemWSL", "vmmem" })
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    using (p)
                    {
                        bytes += p.WorkingSet64;
                    }
                }
            }
            return bytes > 0 ? bytes / (1024 * 1024) : 0L;
        }
        catch
        {
            return 0L;
        }
    }

    public async Task StartAsync(string resourceId, CancellationToken ct = default)
    {
        var safeDistro = SecurityValidator.ValidateSafeResourceName(resourceId, nameof(resourceId));
        _ = await RunWslCommandAsync(["--distribution", safeDistro, "--exec", "true"], ct);
    }

    public Task ShutdownAsync(string resourceId, CancellationToken ct = default) =>
        TerminateDistroAsync(resourceId, ct);

    public Task TurnOffAsync(string resourceId, CancellationToken ct = default) =>
        TerminateDistroAsync(resourceId, ct);

    public Task SaveStateAsync(string resourceId, CancellationToken ct = default) =>
        TerminateDistroAsync(resourceId, ct);

    public async Task RestartAsync(string resourceId, CancellationToken ct = default)
    {
        await TerminateDistroAsync(resourceId, ct);
        await StartAsync(resourceId, ct);
    }

    public Task<IReadOnlyList<ResourceSnapshot>> ListSnapshotsAsync(string resourceId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ResourceSnapshot>>([]);

    public Task CreateSnapshotAsync(string resourceId, string snapshotName, CancellationToken ct = default) =>
        throw new NotSupportedException("Use 'wsl --export' for WSL2 distribution backups.");

    public Task ApplySnapshotAsync(string resourceId, string snapshotId, CancellationToken ct = default) =>
        throw new NotSupportedException("Snapshots are not applicable to WSL2 distributions.");

    public Task DeleteSnapshotAsync(string resourceId, string snapshotId, CancellationToken ct = default) =>
        throw new NotSupportedException("Snapshots are not applicable to WSL2 distributions.");

    public Task<IReadOnlyList<VirtualSwitchSummary>> ListSwitchesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<VirtualSwitchSummary>>([]);

    public Task<string> CreateVmAsync(VmCreateSpec spec, CancellationToken ct = default) =>
        throw new NotSupportedException("Use Hyper-V engine for full VM creation.");

    public Task UpdateHardwareAsync(string resourceId, VmHardwareUpdate update, CancellationToken ct = default) =>
        throw new NotSupportedException("WSL2 shares dynamic host resources via .wslconfig.");

    public async Task<IReadOnlyList<DiagnosticCheck>> DiagnoseAsync(CancellationToken ct = default)
    {
        if (!IsSupported)
        {
            return
            [
                new DiagnosticCheck
                {
                    Title = "Windows Subsystem for Linux (WSL2)",
                    Severity = DiagnosticSeverity.Warning,
                    Detail = "wsl.exe was not found on this host."
                }
            ];
        }

        var resources = await ListResourcesAsync(ct);
        var running = resources.Count(r => r.State == ResourceState.Running);
        return
        [
            new DiagnosticCheck
            {
                Title = "WSL2 Lightweight Linux Engine",
                Severity = DiagnosticSeverity.Ok,
                Detail = $"{resources.Count} distribution(s) installed ({running} running)."
            }
        ];
    }

    /// <summary>
    /// Live WSL2 RAM reclamation: drops Linux pagecache/dentries/inodes inside running WSL2 VM
    /// without terminating active shells or containers!
    /// </summary>
    public async Task<bool> ReclaimCachedMemoryAsync(CancellationToken ct = default)
    {
        var resources = await ListResourcesAsync(ct);
        var running = resources.FirstOrDefault(r => r.State == ResourceState.Running);
        if (running is null) return false;

        var safeDistro = SecurityValidator.ValidateSafeResourceName(running.ResourceId, "distro");
        var (code, _) = await RunWslCommandAsync(
            ["--distribution", safeDistro, "--user", "root", "--exec", "sh", "-c", "sync && echo 3 > /proc/sys/vm/drop_caches"],
            ct);
        return code == 0;
    }

    public async Task ShutdownAllWslAsync(CancellationToken ct = default)
    {
        _ = await RunWslCommandAsync(["--shutdown"], ct);
    }

    private async Task TerminateDistroAsync(string resourceId, CancellationToken ct)
    {
        var safeDistro = SecurityValidator.ValidateSafeResourceName(resourceId, nameof(resourceId));
        _ = await RunWslCommandAsync(["--terminate", safeDistro], ct);
    }

    private static string GetWslExePath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wsl.exe");

    private static async Task<(int ExitCode, string StdOut)> RunWslCommandAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = GetWslExePath(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // wsl.exe emits UTF-16LE for management flags (--list, --status); WSL_UTF8=1 standardizes output cleanly on Win11!
            StandardOutputEncoding = Encoding.UTF8
        };
        psi.Environment["WSL_UTF8"] = "1";
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi);
        if (proc is null) return (-1, string.Empty);

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        var stdout = await stdoutTask;
        return (proc.ExitCode, stdout);
    }
}
