using System.Management;
using System.Net.NetworkInformation;
using System.Security.Principal;
using VDesk.Application.Abstractions;
using VDesk.Application.Localization;
using VDesk.Domain;

namespace VDesk.Engines.HyperV;

/// <summary>
/// Locale-independent, WQL-injection-hardened Hyper-V WMI v2 (root\virtualization\v2) runtime engine.
/// </summary>
public sealed class HyperVRuntimeEngine : IRuntimeEngine
{
    private const string HyperVNamespace = @"\\.\root\virtualization\v2";
    private const string HyperVAdminsWellKnownSid = "S-1-5-32-578"; // Builtin Hyper-V Administrators (locale-invariant)

    private bool? _cachedIsSupported;

    public string EngineId => "hyperv";
    public string DisplayName => "Hyper-V";

    public bool IsSupported
    {
        get
        {
            if (_cachedIsSupported.HasValue) return _cachedIsSupported.Value;
            try
            {
                var scope = ConnectScope();
                using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT Name FROM Msvm_VirtualSystemManagementService"));
                using var results = searcher.Get();
                _cachedIsSupported = results.Count > 0;
                return _cachedIsSupported.Value;
            }
            catch
            {
                _cachedIsSupported = false;
                return false;
            }
        }
    }

    public Task<IReadOnlyList<DiagnosticCheck>> DiagnoseAsync(CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<DiagnosticCheck>>(() =>
        {
            var checks = new List<DiagnosticCheck>();

            // 1. Check Hyper-V WMI v2 / VMMS availability
            var wmiReachable = false;
            try
            {
                var scope = ConnectScope();
                using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT Name FROM Msvm_VirtualSystemManagementService"));
                using var col = searcher.Get();
                wmiReachable = col.Count > 0;
                checks.Add(new DiagnosticCheck
                {
                    Title = "Hyper-V Management Service (vmms)",
                    Severity = wmiReachable ? DiagnosticSeverity.Ok : DiagnosticSeverity.Error,
                    Detail = wmiReachable
                        ? "Connected to root\\virtualization\\v2 namespace."
                        : "Management service returned no instances."
                });
            }
            catch (ManagementException mex) when (mex.ErrorCode == ManagementStatus.AccessDenied)
            {
                checks.Add(new DiagnosticCheck
                {
                    Title = "Hyper-V Management Service (vmms)",
                    Severity = DiagnosticSeverity.Warning,
                    Detail = "WMI access denied for standard user token. Add your account to 'Hyper-V Administrators' and sign in again.",
                    FixCommand = $"Add-LocalGroupMember -SID '{HyperVAdminsWellKnownSid}' -Member '{WindowsIdentity.GetCurrent().Name}'"
                });
            }
            catch (Exception ex)
            {
                checks.Add(new DiagnosticCheck
                {
                    Title = "Hyper-V Management Service (vmms)",
                    Severity = DiagnosticSeverity.Error,
                    Detail = SecurityValidator.RedactSensitiveText(ex.Message)
                });
            }

            // 2. Check Well-Known SID membership (works identically on Korean, English, Japanese, Chinese Windows)
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            var hyperVSid = new SecurityIdentifier(HyperVAdminsWellKnownSid);
            var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var hasGroupAccess = principal.IsInRole(hyperVSid) || principal.IsInRole(adminSid);

            checks.Add(new DiagnosticCheck
            {
                Title = "Hyper-V Non-Elevated Token Access",
                Severity = hasGroupAccess ? DiagnosticSeverity.Ok : DiagnosticSeverity.Warning,
                Detail = hasGroupAccess
                    ? "Current session token holds Hyper-V management rights without running UI as Administrator."
                    : "Account token lacks 'Hyper-V Administrators' (S-1-5-32-578) membership; per-VM Grant-VMConnectAccess or group membership is recommended.",
                FixCommand = hasGroupAccess ? null : $"Add-LocalGroupMember -SID '{HyperVAdminsWellKnownSid}' -Member '{identity.Name}'"
            });

            // 3. Check localhost:2179 VMBus RDP listener without spawning netstat.exe
            var port2179Listening = IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Any(ep => ep.Port == 2179);

            checks.Add(new DiagnosticCheck
            {
                Title = "VMBus Console Listener (TCP 2179)",
                Severity = port2179Listening ? DiagnosticSeverity.Ok : DiagnosticSeverity.Error,
                Detail = port2179Listening
                    ? "TCP port 2179 is active for VMBus/Enhanced console sessions."
                    : "TCP port 2179 is not listening. Verify Hyper-V Virtual Machine Management service is running."
            });

            return checks;
        }, ct);

    public Task<IReadOnlyList<ComputeResource>> ListResourcesAsync(CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<ComputeResource>>(() =>
        {
            var list = new List<ComputeResource>();
            var scope = ConnectScope();

            using var vsms = GetSingletonService(scope, "Msvm_VirtualSystemManagementService");
            using var inParams = vsms.GetMethodParameters("GetSummaryInformation");
            inParams["SettingData"] = null;
            // 0=Name(GUID), 1=ElementName, 4=NumberOfProcessors, 100=EnabledState, 101=ProcessorLoad, 103=MemoryUsage, 105=UpTime, 109=GuestOperatingSystem
            inParams["RequestedInformation"] = new ushort[] { 0, 1, 4, 100, 101, 103, 105, 109 };

            using var outParams = vsms.InvokeMethod("GetSummaryInformation", inParams, null);
            if (outParams?["SummaryInformation"] is ManagementBaseObject[] summaries)
            {
                foreach (var summary in summaries)
                {
                    ct.ThrowIfCancellationRequested();
                    using (summary)
                    {
                        var rawGuid = summary["Name"]?.ToString();
                        if (string.IsNullOrWhiteSpace(rawGuid) || !Guid.TryParse(rawGuid, out var parsedGuid))
                        {
                            continue; // Skip host entry if ever included
                        }

                        var vmId = parsedGuid.ToString("D").ToUpperInvariant();
                        var displayName = summary["ElementName"]?.ToString() ?? vmId;
                        var cores = summary["NumberOfProcessors"] is not null ? Convert.ToInt32(summary["NumberOfProcessors"]) : 0;
                        var enabledState = summary["EnabledState"] is not null ? Convert.ToUInt16(summary["EnabledState"]) : (ushort)0;
                        var cpuLoad = summary["ProcessorLoad"] is not null ? Convert.ToDouble(summary["ProcessorLoad"]) : 0.0;
                        var memMb = summary["MemoryUsage"] is not null ? Convert.ToInt64(summary["MemoryUsage"]) : 0L;
                        var uptimeMs = summary["UpTime"] is not null ? Convert.ToInt64(summary["UpTime"]) : 0L;
                        var guestOsDetail = summary["GuestOperatingSystem"]?.ToString();

                        var (gen, switchName, isoPath, firmwareOsHint) = TryReadVmSettingMetadata(scope, vmId, memMb, out var configuredMemMb);
                        if (memMb <= 0 && configuredMemMb > 0)
                        {
                            memMb = configuredMemMb;
                        }

                        var detectedOs = OsClassifier.ClassifyFromText(guestOsDetail);
                        if (detectedOs == GuestOsKind.Auto) detectedOs = OsClassifier.ClassifyFromText(isoPath);
                        if (detectedOs == GuestOsKind.Auto) detectedOs = OsClassifier.ClassifyFromText(displayName);
                        if (detectedOs == GuestOsKind.Auto) detectedOs = firmwareOsHint;

                        list.Add(new ComputeResource
                        {
                            EngineId = EngineId,
                            ResourceId = vmId,
                            Name = displayName,
                            Kind = ComputeKind.VirtualMachine,
                            State = MapEnabledState(enabledState),
                            CpuCores = cores,
                            CpuUsagePercent = cpuLoad,
                            MemoryAssignedMB = memMb,
                            SwitchOrNetwork = switchName,
                            AttachedIsoPath = isoPath,
                            Uptime = uptimeMs > 0 ? TimeSpan.FromMilliseconds(uptimeMs) : TimeSpan.Zero,
                            Generation = gen,
                            DetectedOs = detectedOs,
                            GuestOsDetail = guestOsDetail
                        });
                    }
                }
            }

            // Enrich running VMs with guest IPv4 (KVP integration service first, host ARP neighbor table as fallback)
            if (list.Any(r => r.State == ResourceState.Running))
            {
                var guestIps = GuestIpResolver.ResolveRunningVmIpv4(scope, list.Where(r => r.State == ResourceState.Running).Select(r => r.ResourceId));
                for (var i = 0; i < list.Count; i++)
                {
                    if (guestIps.TryGetValue(list[i].ResourceId, out var ip))
                    {
                        list[i] = list[i] with { IpAddress = ip };
                    }
                }
            }

            return list.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }, ct);

    public Task StartAsync(string resourceId, CancellationToken ct = default)
    {
        var vmGuid = SecurityValidator.ValidateGuid(resourceId, nameof(resourceId));
        return RequestVmStateChangeAsync(vmGuid, requestedState: 2, ct); // 2 = Enabled (Running)
    }

    public Task TurnOffAsync(string resourceId, CancellationToken ct = default)
    {
        var vmGuid = SecurityValidator.ValidateGuid(resourceId, nameof(resourceId));
        return RequestVmStateChangeAsync(vmGuid, requestedState: 3, ct); // 3 = Disabled (Hard Off)
    }

    public Task SaveStateAsync(string resourceId, CancellationToken ct = default)
    {
        var vmGuid = SecurityValidator.ValidateGuid(resourceId, nameof(resourceId));
        return RequestVmStateChangeAsync(vmGuid, requestedState: 32769, ct); // 32769 = SaveState (Offline)
    }

    public Task ShutdownAsync(string resourceId, CancellationToken ct = default)
    {
        var vmGuid = SecurityValidator.ValidateGuid(resourceId, nameof(resourceId));
        return Task.Run(() =>
        {
            var scope = ConnectScope();
            using var vm = GetVmByGuidOrThrow(scope, vmGuid);
            var enabledState = vm["EnabledState"] is not null ? Convert.ToUInt16(vm["EnabledState"]) : (ushort)0;
            if (enabledState == 3)
            {
                return; // Already Off — idempotent no-op
            }
            if (enabledState is 6 or 32769)
            {
                throw new InvalidOperationException(LocalizationService.T("Hv.ErrShutdownSaved"));
            }

            using var shutdownCollection = vm.GetRelated("Msvm_ShutdownComponent");
            var shutdownComp = shutdownCollection.Cast<ManagementObject>().FirstOrDefault()
                ?? throw new InvalidOperationException(LocalizationService.T("Hv.ErrShutdownCompMissing"));

            using (shutdownComp)
            {
                using var inParams = shutdownComp.GetMethodParameters("InitiateShutdown");
                inParams["Force"] = true;
                inParams["Reason"] = $"Initiated by {AppBranding.DisplayName}";
                using var outParams = shutdownComp.InvokeMethod("InitiateShutdown", inParams, null);
                VerifyWmiReturnValue(scope, outParams, "InitiateShutdown", currentEnabledState: enabledState);
            }
        }, ct);
    }

    public async Task RestartAsync(string resourceId, CancellationToken ct = default)
    {
        var vmGuid = SecurityValidator.ValidateGuid(resourceId, nameof(resourceId));
        await RequestVmStateChangeAsync(vmGuid, requestedState: 10, ct); // 10 = Reboot
    }

    public Task<IReadOnlyList<ResourceSnapshot>> ListSnapshotsAsync(string resourceId, CancellationToken ct = default)
    {
        var vmGuid = SecurityValidator.ValidateGuid(resourceId, nameof(resourceId));
        return Task.Run<IReadOnlyList<ResourceSnapshot>>(() =>
        {
            var snapshots = new List<ResourceSnapshot>();
            var scope = ConnectScope();
            using var vm = GetVmByGuidOrThrow(scope, vmGuid);
            using var settings = vm.GetRelated("Msvm_VirtualSystemSettingData");

            foreach (var vssd in settings.Cast<ManagementObject>())
            {
                using (vssd)
                {
                    var vsType = vssd["VirtualSystemType"]?.ToString() ?? string.Empty;
                    if (!vsType.Contains("Snapshot:Realized", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var instanceId = vssd["InstanceID"]?.ToString() ?? string.Empty;
                    var snapGuid = ExtractTrailingGuid(instanceId);
                    if (snapGuid is null) continue;

                    var name = vssd["ElementName"]?.ToString() ?? snapGuid;
                    var createdRaw = vssd["CreationTime"]?.ToString();
                    var createdAt = TryParseCimDateTime(createdRaw);
                    var parentRaw = vssd["Parent"]?.ToString();
                    var parentGuid = ExtractTrailingGuid(parentRaw);

                    snapshots.Add(new ResourceSnapshot
                    {
                        Id = snapGuid,
                        Name = name,
                        CreatedAt = createdAt,
                        ParentId = parentGuid
                    });
                }
            }

            return snapshots.OrderByDescending(s => s.CreatedAt).ToList();
        }, ct);
    }

    public Task CreateSnapshotAsync(string resourceId, string snapshotName, CancellationToken ct = default)
    {
        var vmGuid = SecurityValidator.ValidateGuid(resourceId, nameof(resourceId));
        var safeSnapName = SecurityValidator.ValidateSafeResourceName(snapshotName, nameof(snapshotName));

        return Task.Run(() =>
        {
            var scope = ConnectScope();
            using var vm = GetVmByGuidOrThrow(scope, vmGuid);
            using var snapSvc = GetSingletonService(scope, "Msvm_VirtualSystemSnapshotService");

            using var inParams = snapSvc.GetMethodParameters("CreateSnapshot");
            inParams["AffectedSystem"] = vm.Path.Path;
            inParams["SnapshotSettings"] = string.Empty;
            inParams["SnapshotType"] = (ushort)2; // Full/Production checkpoint

            using var outParams = snapSvc.InvokeMethod("CreateSnapshot", inParams, null);
            VerifyWmiReturnValue(scope, outParams, "CreateSnapshot");

            // Rename newly created snapshot if ResultingSnapshot path is available
            var snapPath = outParams?["ResultingSnapshot"]?.ToString();
            if (string.IsNullOrEmpty(snapPath) && outParams?["Job"]?.ToString() is { Length: > 0 } jobPath)
            {
                using var job = new ManagementObject(scope, new ManagementPath(jobPath), null);
                using var affected = job.GetRelated("Msvm_VirtualSystemSettingData");
                snapPath = affected.Cast<ManagementObject>().FirstOrDefault()?.Path.Path;
            }

            if (!string.IsNullOrEmpty(snapPath))
            {
                using var snapObj = new ManagementObject(scope, new ManagementPath(snapPath), null);
                snapObj.Get();
                snapObj["ElementName"] = safeSnapName;
                using var vsms = GetSingletonService(scope, "Msvm_VirtualSystemManagementService");
                using var modIn = vsms.GetMethodParameters("ModifySystemSettings");
                modIn["SystemSettings"] = snapObj.GetText(TextFormat.CimDtd20);
                using var modOut = vsms.InvokeMethod("ModifySystemSettings", modIn, null);
                VerifyWmiReturnValue(scope, modOut, "ModifySystemSettings");
            }
        }, ct);
    }

    public Task ApplySnapshotAsync(string resourceId, string snapshotId, CancellationToken ct = default)
    {
        var vmGuid = SecurityValidator.ValidateGuid(resourceId, nameof(resourceId));
        var snapGuid = SecurityValidator.ValidateGuid(snapshotId, nameof(snapshotId));

        return Task.Run(() =>
        {
            var scope = ConnectScope();
            using var vm = GetVmByGuidOrThrow(scope, vmGuid);
            using var snap = GetSnapshotByGuidOrThrow(scope, snapGuid);
            using var snapSvc = GetSingletonService(scope, "Msvm_VirtualSystemSnapshotService");

            using var inParams = snapSvc.GetMethodParameters("ApplySnapshot");
            inParams["Snapshot"] = snap.Path.Path;
            using var outParams = snapSvc.InvokeMethod("ApplySnapshot", inParams, null);
            VerifyWmiReturnValue(scope, outParams, "ApplySnapshot");
        }, ct);
    }

    public Task DeleteSnapshotAsync(string resourceId, string snapshotId, CancellationToken ct = default)
    {
        _ = SecurityValidator.ValidateGuid(resourceId, nameof(resourceId));
        var snapGuid = SecurityValidator.ValidateGuid(snapshotId, nameof(snapshotId));

        return Task.Run(() =>
        {
            var scope = ConnectScope();
            using var snap = GetSnapshotByGuidOrThrow(scope, snapGuid);
            using var snapSvc = GetSingletonService(scope, "Msvm_VirtualSystemSnapshotService");

            using var inParams = snapSvc.GetMethodParameters("DestroySnapshot");
            inParams["Snapshot"] = snap.Path.Path;
            using var outParams = snapSvc.InvokeMethod("DestroySnapshot", inParams, null);
            VerifyWmiReturnValue(scope, outParams, "DestroySnapshot");
        }, ct);
    }

    public Task<IReadOnlyList<VirtualSwitchSummary>> ListSwitchesAsync(CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<VirtualSwitchSummary>>(() =>
        {
            var result = new List<VirtualSwitchSummary>();
            var scope = ConnectScope();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT Name, ElementName FROM Msvm_VirtualEthernetSwitch"));
            using var switches = searcher.Get();

            foreach (var sw in switches.Cast<ManagementObject>())
            {
                ct.ThrowIfCancellationRequested();
                using (sw)
                {
                    var id = sw["Name"]?.ToString() ?? string.Empty;
                    var name = sw["ElementName"]?.ToString() ?? id;

                    using var ports = sw.GetRelated("Msvm_EthernetSwitchPort");
                    var portList = ports.Cast<ManagementObject>().ToList();
                    var hasExternal = false;
                    var hasInternal = false;

                    foreach (var port in portList)
                    {
                        using (port)
                        {
                            using var ext = port.GetRelated("Msvm_ExternalEthernetPort");
                            if (ext.Count > 0) hasExternal = true;
                            using var intr = port.GetRelated("Msvm_InternalEthernetPort");
                            if (intr.Count > 0) hasInternal = true;
                        }
                    }

                    var switchType = hasExternal
                        ? "External"
                        : hasInternal
                            ? "Internal / NAT"
                            : "Private";

                    var guestPorts = Math.Max(0, portList.Count - (hasExternal ? 1 : 0) - (hasInternal ? 1 : 0));

                    result.Add(new VirtualSwitchSummary
                    {
                        Id = id,
                        Name = name,
                        SwitchType = switchType,
                        AttachedCount = guestPorts
                    });
                }
            }

            return result.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }, ct);

    public Task UpdateHardwareAsync(string resourceId, VmHardwareUpdate update, CancellationToken ct = default)
    {
        var vmGuid = SecurityValidator.ValidateGuid(resourceId, nameof(resourceId));
        ArgumentNullException.ThrowIfNull(update);

        if (update.CpuCores is < 1 or > 128)
        {
            throw new ArgumentOutOfRangeException(nameof(update), "CPU cores must be between 1 and 128.");
        }

        if (update.MemoryMB is < 256 or > 1_048_576)
        {
            throw new ArgumentOutOfRangeException(nameof(update), "Memory must be between 256 MB and 1,048,576 MB.");
        }

        if (!string.IsNullOrWhiteSpace(update.IsoPath))
        {
            _ = SecurityValidator.ValidateSafeFilePath(update.IsoPath, [".iso"], mustExist: true, nameof(update.IsoPath));
        }

        return Task.Run(() =>
        {
            var scope = ConnectScope();
            using var vm = GetVmByGuidOrThrow(scope, vmGuid);
            using var vssd = GetActiveSettingDataOrThrow(vm);
            using var vsms = GetSingletonService(scope, "Msvm_VirtualSystemManagementService");

            var modifiedTexts = new List<string>();

            if (update.CpuCores.HasValue)
            {
                using var procCol = vssd.GetRelated("Msvm_ProcessorSettingData");
                using var proc = procCol.Cast<ManagementObject>().FirstOrDefault()
                    ?? throw new InvalidOperationException("ProcessorSettingData not found.");
                proc["VirtualQuantity"] = (ulong)update.CpuCores.Value;
                modifiedTexts.Add(proc.GetText(TextFormat.CimDtd20));
            }

            if (update.MemoryMB.HasValue)
            {
                using var memCol = vssd.GetRelated("Msvm_MemorySettingData");
                using var mem = memCol.Cast<ManagementObject>().FirstOrDefault()
                    ?? throw new InvalidOperationException("MemorySettingData not found.");
                mem["VirtualQuantity"] = (ulong)update.MemoryMB.Value;
                modifiedTexts.Add(mem.GetText(TextFormat.CimDtd20));
            }

            if (modifiedTexts.Count > 0)
            {
                using var inParams = vsms.GetMethodParameters("ModifyResourceSettings");
                inParams["ResourceSettings"] = modifiedTexts.ToArray();
                using var outParams = vsms.InvokeMethod("ModifyResourceSettings", inParams, null);
                VerifyWmiReturnValue(scope, outParams, "ModifyResourceSettings");
            }
        }, ct);
    }

    public Task<string> CreateVmAsync(VmCreateSpec spec, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var safeName = SecurityValidator.ValidateSafeResourceName(spec.Name, nameof(spec.Name));
        var safeRoot = SecurityValidator.ValidateSafeDirectoryPath(spec.StorageRoot, nameof(spec.StorageRoot));

        if (spec.Generation is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(spec), "Generation must be 1 or 2.");
        }

        if (spec.CpuCores is < 1 or > 128)
        {
            throw new ArgumentOutOfRangeException(nameof(spec), "CPU cores must be between 1 and 128.");
        }

        if (spec.MemoryMB is < 512 or > 1_048_576)
        {
            throw new ArgumentOutOfRangeException(nameof(spec), "Memory must be between 512 MB and 1,048,576 MB.");
        }

        if (spec.DiskSizeGB is < 4 or > 65536)
        {
            throw new ArgumentOutOfRangeException(nameof(spec), "Disk size must be between 4 GB and 65536 GB.");
        }

        if (!string.IsNullOrWhiteSpace(spec.IsoPath))
        {
            _ = SecurityValidator.ValidateSafeFilePath(spec.IsoPath, [".iso"], mustExist: true, nameof(spec.IsoPath));
        }

        if (!string.IsNullOrWhiteSpace(spec.AllowedNasSmbIp))
        {
            _ = SecurityValidator.ValidateIpv4HostAddress(spec.AllowedNasSmbIp, nameof(spec.AllowedNasSmbIp));
        }

        return Task.Run(() =>
        {
            var vmDir = Path.Combine(safeRoot, safeName);
            Directory.CreateDirectory(vmDir);

            var scope = ConnectScope();
            using var vsms = GetSingletonService(scope, "Msvm_VirtualSystemManagementService");
            using var vssdClass = new ManagementClass(scope, new ManagementPath("Msvm_VirtualSystemSettingData"), null);
            using var vssd = vssdClass.CreateInstance();

            vssd["ElementName"] = safeName;
            vssd["VirtualSystemSubType"] = spec.Generation == 2
                ? "Microsoft:Hyper-V:SubType:2"
                : "Microsoft:Hyper-V:SubType:1";
            vssd["ConfigurationDataRoot"] = vmDir;
            vssd["SnapshotDataRoot"] = vmDir;
            vssd["SwapFileDataRoot"] = vmDir;
            if (spec.Generation == 2)
            {
                vssd["SecureBootEnabled"] = spec.EnableSecureBoot;
                if (spec.GuestOs == GuestOsKind.Linux)
                {
                    // MicrosoftUEFICertificateAuthority allows Ubuntu, Debian, RHEL, Rocky & Fedora ISOs to boot cleanly with Secure Boot!
                    vssd["SecureBootTemplateId"] = "272e7447-90a4-4563-a4b9-8e4ab00526ce";
                }
            }

            using var inParams = vsms.GetMethodParameters("DefineSystem");
            inParams["SystemSettings"] = vssd.GetText(TextFormat.CimDtd20);
            inParams["ResourceSettings"] = Array.Empty<string>();
            inParams["ReferenceConfiguration"] = null;

            using var outParams = vsms.InvokeMethod("DefineSystem", inParams, null);
            VerifyWmiReturnValue(scope, outParams, "DefineSystem");

            var resultingPath = outParams?["ResultingSystem"]?.ToString();
            if (string.IsNullOrEmpty(resultingPath))
            {
                throw new InvalidOperationException("Hyper-V DefineSystem succeeded without returning ResultingSystem.");
            }

            using var createdVm = new ManagementObject(scope, new ManagementPath(resultingPath), null);
            createdVm.Get();
            var createdGuid = SecurityValidator.ValidateGuid(createdVm["Name"]?.ToString(), "CreatedVmGuid");

            // Apply requested CPU & RAM via UpdateHardwareAsync logic
            UpdateHardwareAsync(createdGuid, new VmHardwareUpdate
            {
                CpuCores = spec.CpuCores,
                MemoryMB = spec.MemoryMB
            }, ct).GetAwaiter().GetResult();

            return createdGuid;
        }, ct);
    }

    private Task RequestVmStateChangeAsync(string validatedVmGuid, ushort requestedState, CancellationToken ct) =>
        Task.Run(() =>
        {
            var scope = ConnectScope();
            using var vm = GetVmByGuidOrThrow(scope, validatedVmGuid);
            var currentState = vm["EnabledState"] is not null ? Convert.ToUInt16(vm["EnabledState"]) : (ushort)0;

            if (HyperVWmiDiagnostics.ShouldSkipIdempotentStateChange(currentState, requestedState))
            {
                return;
            }

            HyperVWmiDiagnostics.ValidateStatePreconditionOrThrow(currentState, requestedState);

            using var inParams = vm.GetMethodParameters("RequestStateChange");
            inParams["RequestedState"] = requestedState;
            using var outParams = vm.InvokeMethod("RequestStateChange", inParams, null);

            var ret = outParams is not null ? Convert.ToUInt32(outParams["ReturnValue"]) : uint.MaxValue;
            var hasSharedOrPassthrough = ret == 32775 && requestedState == 32769 && HasClusterSharedStorageOrPassThrough(vm);
            VerifyWmiReturnValue(scope, outParams, "RequestStateChange", requestedState, currentState, hasSharedOrPassthrough);
        }, ct);

    private static bool HasClusterSharedStorageOrPassThrough(ManagementObject vm)
    {
        try
        {
            using var vssd = GetActiveSettingDataOrThrow(vm);
            using var storageAllocs = vssd.GetRelated("Msvm_StorageAllocationSettingData");
            foreach (var sa in storageAllocs.Cast<ManagementObject>())
            {
                using (sa)
                {
                    if (sa["SupportPersistentReservations"] is not null && Convert.ToBoolean(sa["SupportPersistentReservations"]))
                    {
                        return true;
                    }

                    if (sa["HostResource"] is string[] media)
                    {
                        foreach (var path in media)
                        {
                            if (path.EndsWith(".vhds", StringComparison.OrdinalIgnoreCase) ||
                                path.Contains("Msvm_DiskDrive", StringComparison.OrdinalIgnoreCase))
                            {
                                return true;
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // Best-effort diagnostic enrichment
        }
        return false;
    }

    private static (int Generation, string? SwitchName, string? IsoPath, GuestOsKind FirmwareOsHint) TryReadVmSettingMetadata(
        ManagementScope scope,
        string validatedVmGuid,
        long currentMemMb,
        out long configuredMemMb)
    {
        configuredMemMb = 0;
        var generation = 2;
        string? switchName = null;
        string? isoPath = null;
        var firmwareOsHint = GuestOsKind.Auto;

        try
        {
            using var vm = GetVmByGuidOrThrow(scope, validatedVmGuid);
            using var vssd = GetActiveSettingDataOrThrow(vm);

            var subType = vssd["VirtualSystemSubType"]?.ToString();
            if (subType is not null && subType.EndsWith(":1", StringComparison.Ordinal))
            {
                generation = 1;
            }
            else
            {
                var sbTemplate = vssd["SecureBootTemplateId"]?.ToString();
                var sbEnabled = vssd["SecureBootEnabled"] is not null && Convert.ToBoolean(vssd["SecureBootEnabled"]);
                if (string.Equals(sbTemplate, "272e7447-90a4-4563-a4b9-8e4ab00526ce", StringComparison.OrdinalIgnoreCase))
                {
                    // Official Hyper-V MicrosoftUEFICertificateAuthority Linux Secure Boot template
                    firmwareOsHint = GuestOsKind.Linux;
                }
                else if (string.Equals(sbTemplate, "1734c6e8-3154-4dda-ba5f-a874cc483422", StringComparison.OrdinalIgnoreCase) && sbEnabled)
                {
                    firmwareOsHint = GuestOsKind.Windows;
                }
                else if (!sbEnabled)
                {
                    // Gen 2 with SecureBoot explicitly disabled is predominantly used for Linux distributions
                    firmwareOsHint = GuestOsKind.Linux;
                }
            }

            if (currentMemMb <= 0)
            {
                using var memCol = vssd.GetRelated("Msvm_MemorySettingData");
                var mem = memCol.Cast<ManagementObject>().FirstOrDefault();
                if (mem is not null)
                {
                    using (mem)
                    {
                        if (mem["VirtualQuantity"] is not null)
                        {
                            configuredMemMb = Convert.ToInt64(mem["VirtualQuantity"]);
                        }
                    }
                }
            }

            using var ethConns = vssd.GetRelated("Msvm_EthernetPortAllocationSettingData");
            foreach (var conn in ethConns.Cast<ManagementObject>())
            {
                using (conn)
                {
                    if (conn["HostResource"] is string[] hostRes && hostRes.Length > 0 && !string.IsNullOrEmpty(hostRes[0]))
                    {
                        using var swObj = new ManagementObject(scope, new ManagementPath(hostRes[0]), null);
                        swObj.Get();
                        switchName = swObj["ElementName"]?.ToString();
                        break;
                    }
                }
            }

            using var storageAllocs = vssd.GetRelated("Msvm_StorageAllocationSettingData");
            foreach (var sa in storageAllocs.Cast<ManagementObject>())
            {
                using (sa)
                {
                    if (sa["HostResource"] is string[] media && media.Length > 0 &&
                        media[0].EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
                    {
                        isoPath = media[0];
                        break;
                    }
                }
            }
        }
        catch
        {
            // Metadata enrichment is best-effort so primary VM listing never fails
        }

        return (generation, switchName, isoPath, firmwareOsHint);
    }

    private static ManagementScope ConnectScope()
    {
        var scope = new ManagementScope(HyperVNamespace);
        scope.Connect();
        return scope;
    }

    private static ManagementObject GetSingletonService(ManagementScope scope, string className)
    {
        using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery($"SELECT * FROM {className}"));
        return searcher.Get().Cast<ManagementObject>().FirstOrDefault()
            ?? throw new InvalidOperationException($"{className} not found in {HyperVNamespace}.");
    }

    private static ManagementObject GetVmByGuidOrThrow(ManagementScope scope, string validatedVmGuid)
    {
        // validatedVmGuid is strictly Guid.ToString("D").ToUpperInvariant()
        using var searcher = new ManagementObjectSearcher(
            scope,
            new ObjectQuery($"SELECT * FROM Msvm_ComputerSystem WHERE Name = '{validatedVmGuid}'"));
        return searcher.Get().Cast<ManagementObject>().FirstOrDefault()
            ?? throw new InvalidOperationException($"Hyper-V VM '{validatedVmGuid}' was not found.");
    }

    private static ManagementObject GetActiveSettingDataOrThrow(ManagementObject vm)
    {
        using var settings = vm.GetRelated(
            "Msvm_VirtualSystemSettingData",
            "Msvm_SettingsDefineState",
            null,
            null,
            null,
            null,
            false,
            null);

        return settings.Cast<ManagementObject>().FirstOrDefault()
            ?? throw new InvalidOperationException("Active Msvm_VirtualSystemSettingData was not found.");
    }

    private static ManagementObject GetSnapshotByGuidOrThrow(ManagementScope scope, string validatedSnapshotGuid)
    {
        using var searcher = new ManagementObjectSearcher(
            scope,
            new ObjectQuery($"SELECT * FROM Msvm_VirtualSystemSettingData WHERE InstanceID = 'Microsoft:{validatedSnapshotGuid}'"));
        return searcher.Get().Cast<ManagementObject>().FirstOrDefault()
            ?? throw new InvalidOperationException($"Snapshot '{validatedSnapshotGuid}' was not found.");
    }

    private static void VerifyWmiReturnValue(
        ManagementScope scope,
        ManagementBaseObject? outParams,
        string operation,
        ushort? requestedState = null,
        ushort? currentEnabledState = null,
        bool hasSharedStorage = false)
    {
        if (outParams is null)
        {
            throw new InvalidOperationException($"WMI {operation} returned null output parameters.");
        }

        var ret = Convert.ToUInt32(outParams["ReturnValue"]);
        if (ret == 0) return; // Completed synchronously

        if (ret == 4096) // Job started asynchronously
        {
            var jobPath = outParams["Job"]?.ToString()
                ?? throw new InvalidOperationException($"WMI {operation} returned 4096 without a Job path.");

            using var job = new ManagementObject(scope, new ManagementPath(jobPath), null);
            job.Get();
            var jobState = Convert.ToUInt16(job["JobState"]);

            // 2=New, 3=Starting, 4=Running
            var deadline = DateTime.UtcNow.AddMinutes(2);
            while (jobState is 2 or 3 or 4)
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException($"Hyper-V WMI job for {operation} timed out.");
                }

                Thread.Sleep(150);
                job.Get();
                jobState = Convert.ToUInt16(job["JobState"]);
            }

            if (jobState != 7) // 7 = Completed
            {
                var errDesc = SecurityValidator.RedactSensitiveText(job["ErrorDescription"]?.ToString());
                throw new InvalidOperationException($"Hyper-V {operation} job failed (JobState={jobState}): {errDesc}");
            }

            return;
        }

        throw new InvalidOperationException(
            HyperVWmiDiagnostics.FormatWmiFailureMessage(operation, ret, requestedState, currentEnabledState, hasSharedStorage));
    }

    private static ResourceState MapEnabledState(ushort state) => state switch
    {
        2 => ResourceState.Running,
        3 => ResourceState.Off,
        6 or 32769 => ResourceState.Saved,
        9 or 32768 => ResourceState.Paused,
        4 or 32773 or 32774 => ResourceState.Stopping,
        10 or 32770 => ResourceState.Starting,
        _ => ResourceState.Unknown
    };

    private static string? ExtractTrailingGuid(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return null;
        var idx = instanceId.LastIndexOf(':');
        var candidate = idx >= 0 ? instanceId[(idx + 1)..] : instanceId;
        var slashIdx = candidate.IndexOf('\\');
        if (slashIdx >= 0) candidate = candidate[..slashIdx];
        candidate = candidate.Trim('"', '\'');
        return Guid.TryParse(candidate, out var g) ? g.ToString("D").ToUpperInvariant() : null;
    }

    private static DateTimeOffset TryParseCimDateTime(string? cim)
    {
        if (string.IsNullOrWhiteSpace(cim)) return DateTimeOffset.UtcNow;
        try
        {
            var dt = ManagementDateTimeConverter.ToDateTime(cim);
            return new DateTimeOffset(dt);
        }
        catch
        {
            return DateTimeOffset.UtcNow;
        }
    }
}

/// <summary>
/// Pure, testable Hyper-V WMI v2 state-guard &amp; return-code translator (e.g., ReturnValue=32775 on FCI/Shared VHDX or Off VMs).
/// </summary>
public static class HyperVWmiDiagnostics
{
    public static bool ShouldSkipIdempotentStateChange(ushort currentEnabledState, ushort requestedState) =>
        (requestedState == 2 && currentEnabledState == 2) ||
        (requestedState == 3 && currentEnabledState == 3) ||
        (requestedState == 32769 && currentEnabledState is 6 or 32769);

    public static void ValidateStatePreconditionOrThrow(ushort currentEnabledState, ushort requestedState)
    {
        if (requestedState == 32769 && currentEnabledState == 3)
        {
            throw new InvalidOperationException(LocalizationService.T("Hv.ErrSaveWhenOff"));
        }

        if (requestedState == 10 && currentEnabledState != 2)
        {
            throw new InvalidOperationException(LocalizationService.T("Hv.ErrRestartWhenNotRunning"));
        }
    }

    public static string FormatWmiFailureMessage(
        string operation,
        uint returnValue,
        ushort? requestedState = null,
        ushort? currentEnabledState = null,
        bool hasSharedStorage = false)
    {
        if (returnValue == 32775) // Invalid state for this operation
        {
            if (requestedState == 32769) // SaveState
            {
                if (hasSharedStorage)
                {
                    return LocalizationService.T("Hv.Err32775ClusterShared");
                }

                if (currentEnabledState is not null and not 2)
                {
                    return LocalizationService.Tf("Hv.Err32775WrongStateFmt", currentEnabledState);
                }

                return LocalizationService.T("Hv.Err32775GenericSave");
            }

            return LocalizationService.Tf("Hv.Err32775GenericOpFmt", operation);
        }

        return returnValue switch
        {
            32768 => LocalizationService.Tf("Hv.Err32768Fmt", operation),
            32769 => LocalizationService.T("Hv.Err32769"),
            32770 => LocalizationService.Tf("Hv.Err32770Fmt", operation),
            32772 => LocalizationService.Tf("Hv.Err32772Fmt", operation),
            32773 => LocalizationService.Tf("Hv.Err32773Fmt", operation),
            32774 => LocalizationService.T("Hv.Err32774"),
            _ => $"Hyper-V {operation} failed with WMI ReturnValue={returnValue}."
        };
    }
}
