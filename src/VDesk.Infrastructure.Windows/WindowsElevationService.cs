using System.Diagnostics;
using System.Text;
using VDesk.Application.Abstractions;
using VDesk.Domain;

namespace VDesk.Infrastructure.Windows;

public sealed class WindowsElevationService : IElevationService
{
    public ElevatedScriptPreview BuildGrantVmConnectAccessPreview(string vmName, string userAccount)
    {
        var safeVm = SecurityValidator.ValidateSafeResourceName(vmName, nameof(vmName));
        if (string.IsNullOrWhiteSpace(userAccount) || userAccount.Length > 128 || userAccount.IndexOfAny(['\'', '"', '`', '$', ';', '|', '&', '\r', '\n', '\0']) >= 0)
        {
            throw new ArgumentException("Invalid Windows account name.", nameof(userAccount));
        }

        var escapedVm = SecurityValidator.EscapePowerShellSingleQuoted(safeVm);
        var escapedUser = SecurityValidator.EscapePowerShellSingleQuoted(userAccount.Trim());

        var script = $"""
            $ErrorActionPreference = 'Stop'
            Grant-VMConnectAccess -VMName '{escapedVm}' -UserName '{escapedUser}'
            """;

        return new ElevatedScriptPreview
        {
            Title = $"Grant Hyper-V Console Access ({safeVm})",
            Reason = $"Allows non-elevated {AppBranding.DisplayName} sessions to connect to Hyper-V port 2179 without running the UI as Administrator.",
            ScriptContent = script
        };
    }

    public ElevatedScriptPreview BuildHyperVIsolationAclPreview(string vmName, string? allowedNasSmbIpv4 = null)
    {
        var safeVm = SecurityValidator.ValidateSafeResourceName(vmName, nameof(vmName));
        var escapedVm = SecurityValidator.EscapePowerShellSingleQuoted(safeVm);

        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$vm = '{escapedVm}'");
        sb.AppendLine("Get-VMNetworkAdapterExtendedAcl -VMName $vm | Remove-VMNetworkAdapterExtendedAcl -Confirm:$false -ErrorAction SilentlyContinue");
        sb.AppendLine("# Block unsolicited inbound & RFC1918/IPv6 LAN lateral movement while preserving Default Switch DHCP + Internet");
        sb.AppendLine("Add-VMNetworkAdapterExtendedAcl -VMName $vm -Action Deny  -Direction Inbound  -Weight 10");
        sb.AppendLine("Add-VMNetworkAdapterExtendedAcl -VMName $vm -Action Allow -Direction Outbound -Weight 10 -Stateful $true");
        sb.AppendLine("Add-VMNetworkAdapterExtendedAcl -VMName $vm -Action Deny  -Direction Outbound -RemoteIPAddress '10.0.0.0/8'     -Weight 100");
        sb.AppendLine("Add-VMNetworkAdapterExtendedAcl -VMName $vm -Action Deny  -Direction Outbound -RemoteIPAddress '172.16.0.0/12'  -Weight 101");
        sb.AppendLine("Add-VMNetworkAdapterExtendedAcl -VMName $vm -Action Deny  -Direction Outbound -RemoteIPAddress '192.168.0.0/16' -Weight 102");
        sb.AppendLine("Add-VMNetworkAdapterExtendedAcl -VMName $vm -Action Deny  -Direction Outbound -RemoteIPAddress '169.254.0.0/16' -Weight 103");
        sb.AppendLine("Add-VMNetworkAdapterExtendedAcl -VMName $vm -Action Deny  -Direction Outbound -RemoteIPAddress '::/0'           -Weight 104");

        if (!string.IsNullOrWhiteSpace(allowedNasSmbIpv4))
        {
            var safeIp = SecurityValidator.ValidateIpv4HostAddress(allowedNasSmbIpv4, nameof(allowedNasSmbIpv4));
            sb.AppendLine($"# Explicit Stateful SMB exception ({safeIp}:445)");
            sb.AppendLine($"Add-VMNetworkAdapterExtendedAcl -VMName $vm -Action Allow -Direction Outbound -Protocol TCP -RemoteIPAddress '{safeIp}' -RemotePort 445 -Stateful $true -Weight 250");
        }

        sb.AppendLine("# Preserve Default Switch DHCP & DNS across dynamic subnet rotations");
        sb.AppendLine("Add-VMNetworkAdapterExtendedAcl -VMName $vm -Action Allow -Direction Outbound -Protocol UDP -LocalPort 68 -RemotePort 67 -Weight 300");
        sb.AppendLine("Add-VMNetworkAdapterExtendedAcl -VMName $vm -Action Allow -Direction Inbound  -Protocol UDP -LocalPort 68 -RemotePort 67 -RemoteIPAddress '172.16.0.0/12'  -Weight 302");
        sb.AppendLine("Add-VMNetworkAdapterExtendedAcl -VMName $vm -Action Allow -Direction Inbound  -Protocol UDP -LocalPort 68 -RemotePort 67 -RemoteIPAddress '192.168.0.0/16' -Weight 303");
        sb.AppendLine("Add-VMNetworkAdapterExtendedAcl -VMName $vm -Action Allow -Direction Outbound -Protocol UDP -RemotePort 53 -Stateful $true -Weight 310");
        sb.AppendLine("Add-VMNetworkAdapterExtendedAcl -VMName $vm -Action Allow -Direction Outbound -Protocol TCP -RemotePort 53 -Stateful $true -Weight 311");

        return new ElevatedScriptPreview
        {
            Title = $"Apply Hyper-V LAN Isolation Extended ACL ({safeVm})",
            Reason = "Configures hypervisor-level packet filtering on the VM switch port. Requires Hyper-V host administrator confirmation.",
            ScriptContent = sb.ToString()
        };
    }

        public ElevatedScriptPreview BuildCreateVirtualSwitchPreview(string switchName, string switchType)
    {
        var safeName = SecurityValidator.ValidateSafeResourceName(switchName, nameof(switchName));
        var normalizedType = string.Equals(switchType, "Private", StringComparison.OrdinalIgnoreCase) ? "Private" : "Internal";
        var escapedName = SecurityValidator.EscapePowerShellSingleQuoted(safeName);

        var script = $"""
            $ErrorActionPreference = 'Stop'
            New-VMSwitch -Name '{escapedName}' -SwitchType {normalizedType}
            """;

        return new ElevatedScriptPreview
        {
            Title = $"Create Hyper-V Virtual Switch ({safeName} · {normalizedType})",
            Reason = "Creates a new host virtual Ethernet switch. Requires Hyper-V Administrator confirmation.",
            ScriptContent = script
        };
    }

    public ElevatedScriptPreview BuildCustomExtendedAclRulePreview(
        string vmName,
        string direction,
        string action,
        string protocol,
        string remoteIpOrCidr,
        int remotePort,
        int weight)
    {
        var safeVm = SecurityValidator.ValidateSafeResourceName(vmName, nameof(vmName));
        var safeDir = string.Equals(direction, "Inbound", StringComparison.OrdinalIgnoreCase) ? "Inbound" : "Outbound";
        var safeAct = string.Equals(action, "Allow", StringComparison.OrdinalIgnoreCase) ? "Allow" : "Deny";
        var safeProto = protocol?.ToUpperInvariant() switch
        {
            "UDP" => "UDP",
            "ANY" => "ANY",
            _ => "TCP"
        };
        var safeCidr = SecurityValidator.ValidateIpv4OrCidr(remoteIpOrCidr, nameof(remoteIpOrCidr));
        var safeWeight = Math.Clamp(weight, 1, 1000);
        var escapedVm = SecurityValidator.EscapePowerShellSingleQuoted(safeVm);

        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.Append($"Add-VMNetworkAdapterExtendedAcl -VMName '{escapedVm}' -Direction {safeDir} -Action {safeAct} -RemoteIPAddress '{safeCidr}'");
        if (safeProto != "ANY")
        {
            sb.Append($" -Protocol {safeProto}");
            if (remotePort is >= 1 and <= 65535)
            {
                sb.Append($" -RemotePort {remotePort}");
            }
        }
        if (safeAct == "Allow" && safeProto is "TCP" or "UDP")
        {
            sb.Append(" -Stateful $true");
        }
        sb.AppendLine($" -Weight {safeWeight}");

        return new ElevatedScriptPreview
        {
            Title = $"Add Extended ACL Rule ({safeVm} · {safeAct} {safeDir} {safeCidr})",
            Reason = "Applies a hypervisor switch-port packet filter rule on the selected VM.",
            ScriptContent = sb.ToString()
        };
    }

    public ElevatedScriptPreview BuildResizeVhdxPreview(string vhdxPath, int newSizeGb)
    {
        var safePath = SecurityValidator.ValidateSafeFilePath(vhdxPath, [".vhdx", ".vhd"], mustExist: true, nameof(vhdxPath));
        if (newSizeGb is < 4 or > 65536)
        {
            throw new ArgumentOutOfRangeException(nameof(newSizeGb), "Target VHDX size must be between 4 GB and 65536 GB.");
        }

        var escapedPath = SecurityValidator.EscapePowerShellSingleQuoted(safePath);
        var script = $"""
            $ErrorActionPreference = 'Stop'
            Resize-VHD -Path '{escapedPath}' -SizeBytes ({newSizeGb}GB)
            """;

        return new ElevatedScriptPreview
        {
            Title = $"Expand Virtual Disk ({Path.GetFileName(safePath)} → {newSizeGb} GB)",
            Reason = "Expands the virtual hard disk capacity (VM should be powered off).",
            ScriptContent = script
        };
    }

    public async Task<int> ExecuteApprovedPreviewAsync(ElevatedScriptPreview preview, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preview);

        // Stage inside ACL-hardened AppData folder instead of shared %TEMP% to prevent TOCTOU/symlink hijacking before elevation
        var runAsDir = Path.Combine(AppBranding.DataDirectory, "runas");
        NtfsAclHardener.HardenDirectory(runAsDir);

        var scriptPath = Path.Combine(runAsDir, $"approved-{Guid.NewGuid():N}.ps1");
        try
        {
            await File.WriteAllTextAsync(scriptPath, preview.ScriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);
            NtfsAclHardener.HardenFile(scriptPath);

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{scriptPath}\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start elevated PowerShell process.");
            await proc.WaitForExitAsync(ct);
            return proc.ExitCode;
        }
        finally
        {
            if (File.Exists(scriptPath))
            {
                File.Delete(scriptPath);
            }
        }
    }
}

