using System.Globalization;
using Avalonia.Controls;
using VDesk.Application.Abstractions;
using VDesk.Application.Localization;
using VDesk.Application.Workspace;
using VDesk.Domain;
using VDesk.Transports.Ssh;
using VDesk.UI.Shared.Abstractions;
using VDesk.UI.Shared.Controls;
using VDesk.UI.Shared.Remote;
using VDesk.UI.Shared.Themes;
using VDesk.UI.Shared.ViewModels;

namespace VDesk.Tests;

public sealed class WorkbenchViewModelTests
{
    private sealed class StubMonitor : IHostMonitor
    {
        public Task<HostTelemetry> SampleAsync(CancellationToken ct = default) =>
            Task.FromResult(new HostTelemetry { CpuPercent = 18.5, TotalMemoryMB = 32768, UsedMemoryMB = 16384 });
    }

    private sealed class StubVault : IVaultService
    {
        public bool HasMasterPassword => false;
        public bool IsLocked => false;
        public Task SetSecretAsync(string credentialId, string secret, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string?> GetSecretAsync(string credentialId, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task DeleteSecretAsync(string credentialId, CancellationToken ct = default) => Task.CompletedTask;
        public Task EnableMasterPasswordAsync(string masterPassword, CancellationToken ct = default) => Task.CompletedTask;
        public Task DisableMasterPasswordAsync(string currentMasterPassword, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> UnlockAsync(string masterPassword, CancellationToken ct = default) => Task.FromResult(true);
        public void Lock() { }
        public void Dispose() { }
    }

    private sealed class FakeSessionHandle : ISessionControlHandle
    {
        public Control View { get; } = new Border();
        public bool UseEnhancedMode { get; set; } = true;
        public bool AutoSyncDisplaySettings { get; set; } = true;
        public bool SupportsNativeFs { get; set; }
        public int NativeFsCallCount { get; private set; }
        public int FitCallCount { get; private set; }
        public bool? LastContainerFsState { get; private set; }
        public bool IsDisposed { get; private set; }
        public event Action? ExitedCleanly;
        public event Action<RemoteHostTelemetry>? RemoteTelemetryUpdated;
        public event Action<SessionErrorDiagnostic?>? ErrorDiagnosticReported;
        public event Action<VerifiedInteractiveLogin>? InteractiveLoginSucceeded;
        public void Reconnect() { }
        public void FitResolution() => FitCallCount++;
        public void SetContainerFullScreen(bool isFullScreen) => LastContainerFsState = isFullScreen;
        public bool TryEnterNativeFullScreen()
        {
            if (!SupportsNativeFs) return false;
            NativeFsCallCount++;
            return true;
        }
        public void SimulateRemoteExit() => ExitedCleanly?.Invoke();
        public void SimulateRemoteTelemetry(double cpu, double usedGb, double totalGb) =>
            RemoteTelemetryUpdated?.Invoke(new RemoteHostTelemetry(cpu, usedGb, totalGb));
        public void SimulateError(SessionErrorDiagnostic diag) =>
            ErrorDiagnosticReported?.Invoke(diag);
        public void SimulateInteractiveLogin(string user, string secret) =>
            InteractiveLoginSucceeded?.Invoke(new VerifiedInteractiveLogin(user, secret));
        public void Dispose() => IsDisposed = true;
    }

    private sealed class FakeSshFactory(FakeSessionHandle handle) : ISessionViewFactory
    {
        public bool CanHandle(TransportKind kind) => kind is TransportKind.Ssh or TransportKind.HyperVConsole;
        public ISessionControlHandle CreateSession(ConnectionNode node, string? decryptedSecret, Action<string> onStatus) => handle;
    }

    private sealed class CapturingFactory : ISessionViewFactory
    {
        public List<ConnectionNode> CreatedNodes { get; } = [];
        public bool CanHandle(TransportKind kind) => kind is TransportKind.Ssh or TransportKind.HyperVConsole or TransportKind.Rdp;
        public ISessionControlHandle CreateSession(ConnectionNode node, string? decryptedSecret, Action<string> onStatus)
        {
            CreatedNodes.Add(node);
            return new FakeSessionHandle();
        }
    }

    [Fact]
    public async Task WorkbenchViewModel_DragReorderLinuxSshShellAndVaultUsernamePropagation()
    {
        // RDP DOMAIN\user splitting keeps Microsoft accounts and UPNs intact
        Assert.Equal(("CORP", "alice"), VDesk.Transports.Rdp.Windows.RdpNativeSessionView.SplitDomainAndUser(@"CORP\alice"));
        Assert.Equal((".", "admin"), VDesk.Transports.Rdp.Windows.RdpNativeSessionView.SplitDomainAndUser(@".\admin"));
        Assert.Equal(((string?)null, @"MicrosoftAccount\me@outlook.com"), VDesk.Transports.Rdp.Windows.RdpNativeSessionView.SplitDomainAndUser(@"MicrosoftAccount\me@outlook.com"));
        Assert.Equal(((string?)null, "bob@corp.local"), VDesk.Transports.Rdp.Windows.RdpNativeSessionView.SplitDomainAndUser("bob@corp.local"));

        var tempWs = Path.Combine(Path.GetTempPath(), $"vdesk-ws-dnd-{Guid.NewGuid():N}.json");
        try
        {
            var repo = new WorkspaceRepository(tempWs);
            var doc = WorkspaceRepository.CreateDefaultDocument();
            var f1 = new FolderNode { Id = "fld-dnd-1", Name = "DnD-One", SortOrder = 100 };
            var f2 = new FolderNode { Id = "fld-dnd-2", Name = "DnD-Two", SortOrder = 101 };
            doc.Folders.Add(f1);
            doc.Folders.Add(f2);
            doc.Credentials.Add(new CredentialMetadata { Id = "cred-kube", Name = "Kube", Username = "kube" });

            ConnectionNode Ssh(string name, int sort) => new()
            {
                Name = name, FolderId = f1.Id, Transport = TransportKind.Ssh, Host = "10.0.0.9", Port = 22, SortOrder = sort
            };
            doc.Connections.Add(Ssh("Alpha", 10));
            doc.Connections.Add(Ssh("Bravo", 20));
            doc.Connections.Add(Ssh("Charlie", 30));

            var linuxVmNode = new ConnectionNode
            {
                Name = "cka-cp1",
                FolderId = f2.Id,
                Transport = TransportKind.HyperVConsole,
                PreferDirectConnect = true,
                CredentialId = "cred-kube",
                Runtime = new RuntimeBinding { EngineId = "hyperv", ResourceId = Guid.NewGuid().ToString("D") }
            };
            var rdpNode = new ConnectionNode
            {
                Name = "Work-RDP", FolderId = f2.Id, Transport = TransportKind.Rdp, Host = "10.0.0.5", Port = 3389, CredentialId = "cred-kube"
            };
            ConnectionNode WinVm(string name) => new()
            {
                Name = name,
                FolderId = f2.Id,
                Transport = TransportKind.HyperVConsole,
                PreferDirectConnect = true,
                CredentialId = "cred-kube",
                Runtime = new RuntimeBinding { EngineId = "hyperv", ResourceId = Guid.NewGuid().ToString("D") }
            };
            var workVmNode = WinVm("Work-Windows");
            var bankVmNode = WinVm("Bank-Windows");
            doc.Connections.Add(linuxVmNode);
            doc.Connections.Add(rdpNode);
            doc.Connections.Add(workVmNode);
            doc.Connections.Add(bankVmNode);
            await repo.SaveAsync(doc);

            var factory = new CapturingFactory();
            using var vm = new MainWorkbenchViewModel(
                repo, new LocalizationService("ko"), Array.Empty<IRuntimeEngine>(), [factory], new StubVault(), new StubMonitor());
            vm.PortProbe = (_, _) => Task.FromResult(true);
            await vm.InitializeAsync();

            // 1) Drag node 'Charlie' before 'Alpha' inside the same folder
            var g1 = vm.FolderGroups.Single(g => g.Id == f1.Id);
            var g2 = vm.FolderGroups.Single(g => g.Id == f2.Id);
            var alpha = g1.Items.Single(n => n.Name == "Alpha");
            var bravo = g1.Items.Single(n => n.Name == "Bravo");
            var charlie = g1.Items.Single(n => n.Name == "Charlie");
            await vm.MoveNodeAsync(charlie, g1, alpha);
            Assert.Equal(["Charlie", "Alpha", "Bravo"], g1.Items.Select(n => n.Name).ToArray());

            // 2) Drag 'Bravo' onto another folder header (append into folder)
            await vm.MoveNodeAsync(bravo, g2, beforeItem: null);
            Assert.DoesNotContain(bravo, g1.Items);
            Assert.Same(bravo, g2.Items.Last());
            Assert.Equal(f2.Id, bravo.Node.FolderId);

            // 3) Drag folder 'DnD-Two' to the very top and verify persistence
            await vm.MoveFolderAsync(g2, vm.FolderGroups[0]);
            Assert.Same(g2, vm.FolderGroups[0]);
            var reloaded = await repo.LoadAsync();
            Assert.Equal(f2.Id, reloaded.Folders.OrderBy(f => f.SortOrder).First().Id);
            Assert.Equal(["Charlie", "Alpha"], reloaded.Connections
                .Where(c => c.FolderId == f1.Id).OrderBy(c => c.SortOrder).Select(c => c.Name).ToArray());

            // 4) Linux Hyper-V VM in 'VDesk Terminal' mode opens SSH to the KVP/ARP-discovered guest IP with the Vault username
            var linuxItem = new NodeItemViewModel(linuxVmNode, new ComputeResource
            {
                EngineId = "hyperv",
                ResourceId = linuxVmNode.Runtime!.ResourceId,
                Name = "cka-cp1",
                State = ResourceState.Running,
                IpAddress = "172.20.1.15",
                DetectedOs = GuestOsKind.Linux
            });
            await vm.ConnectNodeAsync(linuxItem);
            var sshNode = factory.CreatedNodes.Last();
            Assert.Equal(TransportKind.Ssh, sshNode.Transport);
            Assert.Equal("172.20.1.15", sshNode.Host);
            Assert.Equal(22, sshNode.Port);
            Assert.Equal("kube", sshNode.Username);
            Assert.Equal(linuxVmNode.Id, sshNode.Id);

            // 5) Windows RDP: Vault credential username is carried into the session for auto-logon
            await vm.ConnectNodeAsync(new NodeItemViewModel(rdpNode));
            var rdpSessionNode = factory.CreatedNodes.Last();
            Assert.Equal(TransportKind.Rdp, rdpSessionNode.Transport);
            Assert.Equal("kube", rdpSessionNode.Username);

            // 6) Tab drag reorders only the visual strip — live session hosts (OpenTabs) never move
            Assert.Equal(2, vm.TabStrip.Count);
            var linuxTab = vm.TabStrip[0];
            var rdpTab = vm.TabStrip[1];
            vm.MoveSessionTab(rdpTab, linuxTab);
            Assert.Same(rdpTab, vm.TabStrip[0]);
            Assert.Same(linuxTab, vm.OpenTabs[0]);

            // Closing the active (first-in-strip) tab selects its visual neighbour
            vm.SelectSessionTabCommand.Execute(rdpTab);
            vm.CloseSessionTabCommand.Execute(rdpTab);
            Assert.Same(linuxTab, vm.ActiveSessionTab);
            Assert.Single(vm.TabStrip);

            ComputeResource RunningWin(ConnectionNode n, string ip) => new()
            {
                EngineId = "hyperv", ResourceId = n.Runtime!.ResourceId, Name = n.Name,
                State = ResourceState.Running, IpAddress = ip, DetectedOs = GuestOsKind.Windows
            };

            // 7) Windows Hyper-V VM in 'Direct RDP' mode → real RDP to guest IP:3389 (Vault credentials reach Windows → auto-logon)
            await vm.ConnectNodeAsync(new NodeItemViewModel(workVmNode, RunningWin(workVmNode, "172.20.1.20")));
            var workSession = factory.CreatedNodes.Last();
            Assert.Equal(TransportKind.Rdp, workSession.Transport);
            Assert.Equal("172.20.1.20", workSession.Host);
            Assert.Equal(3389, workSession.Port);
            Assert.Equal("kube", workSession.Username);

            // 8) Remote Desktop turned OFF inside the VM → falls back to the 2179 console instead of failing
            vm.PortProbe = (_, _) => Task.FromResult(false);
            await vm.ConnectNodeAsync(new NodeItemViewModel(bankVmNode, RunningWin(bankVmNode, "172.20.1.21")));
            Assert.Equal(TransportKind.HyperVConsole, factory.CreatedNodes.Last().Transport);
            Assert.Contains("Remote Desktop is off", vm.StatusBanner);

            // 9) Console mode on a Windows VM shows the "console cannot auto-logon" notice next to the Vault binding
            vm.SelectNodeCommand.Execute(vm.FilteredNodes.Single(n => n.Id == bankVmNode.Id));
            Assert.True(vm.IsSelectedHyperVVm);
            Assert.False(vm.ShowConsoleAutoLogonNotice);
            await vm.SetSelectedConnectModeCommand.ExecuteAsync(false);
            Assert.True(vm.ShowConsoleAutoLogonNotice);
            Assert.False((await repo.LoadAsync()).Connections.Single(c => c.Id == bankVmNode.Id).PreferDirectConnect);
        }
        finally
        {
            if (File.Exists(tempWs)) File.Delete(tempWs);
        }
    }

    [Fact]
    public async Task WorkbenchViewModel_HandlesModalsAirspaceAndExitConfirmationPersistence()
    {
        var tempWs = Path.Combine(Path.GetTempPath(), $"vdesk-ws-ui-{Guid.NewGuid():N}.json");
        try
        {
            var repo = new WorkspaceRepository(tempWs);
            var doc = WorkspaceRepository.CreateDefaultDocument();
            doc.Connections.Add(new ConnectionNode
            {
                Name = "Homelab-SSH",
                FolderId = "fld-servers",
                Transport = TransportKind.Ssh,
                Host = "192.168.0.50",
                Port = 22
            });
            await repo.SaveAsync(doc);

            using var vm = new MainWorkbenchViewModel(
                repo,
                new LocalizationService("ko"),
                Array.Empty<IRuntimeEngine>(),
                Array.Empty<ISessionViewFactory>(),
                new StubVault(),
                new StubMonitor());

            await vm.InitializeAsync(startBackgroundLoops: false);
            Assert.Single(vm.FilteredNodes);

            await vm.ConnectNodeAsync(vm.FilteredNodes[0]);
            Assert.Single(vm.OpenTabs);
            Assert.True(vm.ShowSessionCanvas);

            vm.OpenNewConnectionModalCommand.Execute(null);
            Assert.True(vm.IsAnyModalOpen);
            Assert.False(vm.ShowSessionCanvas);
            vm.CloseNewConnectionModalCommand.Execute(null);
            Assert.True(vm.ShowSessionCanvas);

            Assert.True(vm.ShouldInterceptWindowClose);
            vm.RequestExitConfirmation();
            Assert.True(vm.IsExitConfirmModalOpen);
            vm.DontAskExitConfirmAgain = true;

            var exitRaised = false;
            vm.ConfirmedWindowExitRequested += () => exitRaised = true;
            await vm.ConfirmCloseAllTabsAndExitCommand.ExecuteAsync(null);

            Assert.True(exitRaised);
            Assert.Empty(vm.OpenTabs);

            var reloaded = await repo.LoadAsync();
            Assert.False(reloaded.ConfirmCloseWithActiveSessions);
        }
        finally
        {
            if (File.Exists(tempWs)) File.Delete(tempWs);
        }
    }

    [Fact]
    public async Task WorkbenchViewModel_AutoClosesTabWhenSessionExitsCleanly()
    {
        var tempWs = Path.Combine(Path.GetTempPath(), $"vdesk-ws-autoclose-{Guid.NewGuid():N}.json");
        try
        {
            var repo = new WorkspaceRepository(tempWs);
            var doc = WorkspaceRepository.CreateDefaultDocument();
            doc.Connections.Add(new ConnectionNode
            {
                Name = "Ubuntu-SSH",
                FolderId = "fld-servers",
                Transport = TransportKind.Ssh,
                Host = "192.168.0.60",
                Port = 22
            });
            await repo.SaveAsync(doc);

            var fakeHandle = new FakeSessionHandle();
            using var vm = new MainWorkbenchViewModel(
                repo,
                new LocalizationService("ko"),
                Array.Empty<IRuntimeEngine>(),
                [new FakeSshFactory(fakeHandle)],
                new StubVault(),
                new StubMonitor());

            await vm.InitializeAsync(startBackgroundLoops: false);
            await vm.ConnectNodeAsync(vm.FilteredNodes[0]);
            Assert.Single(vm.OpenTabs);

            // Simulate typing 'exit' or Ctrl+D in SSH (or graceful OS logoff/shutdown in RDP)
            fakeHandle.SimulateRemoteExit();

            Assert.Empty(vm.OpenTabs);
            Assert.True(fakeHandle.IsDisposed);
            Assert.True(vm.IsDashboardSelected);
        }
        finally
        {
            if (File.Exists(tempWs)) File.Delete(tempWs);
        }
    }

    [Fact]
    public async Task WorkbenchViewModel_UpdatesSegmentedPillsMemoryBreakdownAndSpinners()
    {
        var tempWs = Path.Combine(Path.GetTempPath(), $"vdesk-ws-pills-{Guid.NewGuid():N}.json");
        try
        {
            var repo = new WorkspaceRepository(tempWs);
            var doc = WorkspaceRepository.CreateDefaultDocument();
            doc.Connections.Add(new ConnectionNode
            {
                Name = "Dev-Server",
                FolderId = "fld-servers",
                Transport = TransportKind.Ssh,
                Host = "192.168.0.70",
                Port = 22
            });
            await repo.SaveAsync(doc);

            using var vm = new MainWorkbenchViewModel(
                repo,
                new LocalizationService("ko"),
                Array.Empty<IRuntimeEngine>(),
                Array.Empty<ISessionViewFactory>(),
                new StubVault(),
                new StubMonitor());

            await vm.InitializeAsync(startBackgroundLoops: false);

            // Multi-segment RAM breakdown + smooth sparkline values populated
            Assert.NotEmpty(vm.MemorySegments);
            Assert.NotEmpty(vm.CpuHistoryValues);

            // Selected row highlight active on first node
            Assert.NotNull(vm.SelectedNode);
            Assert.True(vm.SelectedNode!.IsSelected);

            // Segmented protocol switcher updates default port and active brush
            vm.ChooseModalTransportCommand.Execute(TransportKind.Vnc);
            Assert.Equal(5900, vm.ConnPortInput);
            Assert.NotSame(vm.ModalVncBg, vm.ModalRdpBg);

            vm.ChooseModalTransportCommand.Execute(TransportKind.Ssh);
            Assert.Equal(22, vm.ConnPortInput);

            // Collapsible folder chevron toggles cleanly
            var folder = vm.FolderGroups[0];
            Assert.True(folder.IsExpanded);
            Assert.Equal("▾", folder.ChevronGlyph);
            folder.ToggleExpandedCommand.Execute(null);
            Assert.False(folder.IsExpanded);
            Assert.Equal("▸", folder.ChevronGlyph);

            // Session negotiating spinner tracks handshake status text
            var tab = new SessionTabViewModel(vm.SelectedNode.Node, null, "Connecting to 192.168.0.70:22...");
            Assert.True(tab.IsNegotiatingSpinnerVisible);
            tab.StatusText = "SSH Connected · 192.168.0.70:22";
            Assert.False(tab.IsNegotiatingSpinnerVisible);
        }
        finally
        {
            if (File.Exists(tempWs)) File.Delete(tempWs);
        }
    }

    [Fact]
    public async Task WorkbenchViewModel_PreservesInstancesInPlaceAndRoutesNativeAndImmersiveFullScreen()
    {
        var tempWs = Path.Combine(Path.GetTempPath(), $"vdesk-ws-fs-{Guid.NewGuid():N}.json");
        try
        {
            var repo = new WorkspaceRepository(tempWs);
            var doc = WorkspaceRepository.CreateDefaultDocument();
            doc.Connections.Add(new ConnectionNode
            {
                Name = "Win-RDP",
                FolderId = "fld-servers",
                Transport = TransportKind.Ssh,
                Host = "192.168.0.80",
                Port = 22
            });
            await repo.SaveAsync(doc);

            var handle = new FakeSessionHandle { SupportsNativeFs = false };
            using var vm = new MainWorkbenchViewModel(
                repo,
                new LocalizationService("ko"),
                Array.Empty<IRuntimeEngine>(),
                [new FakeSshFactory(handle)],
                new StubVault(),
                new StubMonitor());

            await vm.InitializeAsync(startBackgroundLoops: false);
            var originalNodeInstance = vm.FilteredNodes[0];
            var originalFolderInstance = vm.FolderGroups[0];
            originalFolderInstance.IsExpanded = false;

            // Refresh must keep exact same NodeItemViewModel & FolderGroupViewModel instances (zero flicker!)
            await vm.RefreshAllAsync();
            Assert.Same(originalNodeInstance, vm.FilteredNodes[0]);
            Assert.Same(originalFolderInstance, vm.FolderGroups[0]);
            Assert.False(originalFolderInstance.IsExpanded);

            await vm.ConnectNodeAsync(originalNodeInstance);
            var openTab = vm.OpenTabs[0];

            // Auto-sync display toggle & fit
            openTab.ToggleAutoSyncResolutionCommand.Execute(null);
            Assert.False(handle.AutoSyncDisplaySettings);
            openTab.ToggleAutoSyncResolutionCommand.Execute(null);
            Assert.True(handle.AutoSyncDisplaySettings);
            Assert.Equal(1, handle.FitCallCount);

            // Unified Citrix VDI fullscreen sets container fullscreen on handle and hides shell chrome
            vm.EnterSessionFullScreenCommand.Execute(null);
            Assert.True(vm.IsImmersiveFullScreen);
            Assert.False(vm.IsShellChromeVisible);
            Assert.Equal(true, handle.LastContainerFsState);
            vm.ExitImmersiveFullScreenCommand.Execute(null);
            Assert.False(vm.IsImmersiveFullScreen);
            Assert.Equal(false, handle.LastContainerFsState);

            // Optional native fullscreen override path still works if a transport opts in
            handle.SupportsNativeFs = true;
            vm.EnterSessionFullScreenCommand.Execute(null);
            Assert.Equal(1, handle.NativeFsCallCount);
            Assert.False(vm.IsImmersiveFullScreen);

            // Closing the last session tab while in fullscreen automatically restores normal window mode
            handle.SupportsNativeFs = false;
            vm.EnterSessionFullScreenCommand.Execute(null);
            Assert.True(vm.IsImmersiveFullScreen);
            vm.CloseSessionTabCommand.Execute(vm.ActiveSessionTab);
            Assert.False(vm.IsImmersiveFullScreen);
        }
        finally
        {
            if (File.Exists(tempWs)) File.Delete(tempWs);
        }
    }

    [Fact]
    public async Task WorkbenchViewModel_SupportsFolderManagementNodeMoveRenameAndUpperTransportLabels()
    {
        Assert.Equal("SSH", UpperTransportConverter.Instance.Convert(TransportKind.Ssh, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal("RDP", UpperTransportConverter.Instance.Convert(TransportKind.Rdp, typeof(string), null, CultureInfo.InvariantCulture));
        Assert.Equal("SFTP", UpperTransportConverter.Instance.Convert(TransportKind.Sftp, typeof(string), null, CultureInfo.InvariantCulture));

        var tempWs = Path.Combine(Path.GetTempPath(), $"vdesk-ws-folders-{Guid.NewGuid():N}.json");
        try
        {
            var repo = new WorkspaceRepository(tempWs);
            var doc = WorkspaceRepository.CreateDefaultDocument();
            doc.Connections.Add(new ConnectionNode
            {
                Name = "Work-VM",
                FolderId = "fld-work",
                Transport = TransportKind.HyperVConsole,
                Host = "localhost",
                Port = 2179,
                Runtime = new RuntimeBinding { EngineId = "hyperv", ResourceId = Guid.NewGuid().ToString("D") }
            });
            await repo.SaveAsync(doc);

            using var vm = new MainWorkbenchViewModel(
                repo,
                new LocalizationService("ko"),
                Array.Empty<IRuntimeEngine>(),
                Array.Empty<ISessionViewFactory>(),
                new StubVault(),
                new StubMonitor());

            await vm.InitializeAsync(startBackgroundLoops: false);
            var initialFolderCount = vm.FolderGroups.Count;

            // 1. Add a custom folder
            vm.NewFolderNameInput = "Production-Cloud";
            await vm.AddFolderCommand.ExecuteAsync(null);
            Assert.Equal(initialFolderCount + 1, vm.FolderGroups.Count);
            var customFolder = vm.FolderGroups.Single(g => g.Name == "Production-Cloud");

            // 2. Rename the custom folder
            customFolder.EditableName = "Prod-Core";
            await vm.SaveFolderRenameCommand.ExecuteAsync(customFolder);
            Assert.Equal("Prod-Core", customFolder.Name);

            // 3. Move & rename the selected Hyper-V node into the new folder
            vm.SelectedNode = vm.FilteredNodes[0];
            vm.EditNodeName = "Main-Workstation";
            vm.EditNodeFolder = customFolder;
            await vm.SaveSelectedEndpointEditsCommand.ExecuteAsync(null);

            Assert.Equal("Main-Workstation", vm.SelectedNode.Name);
            Assert.Single(customFolder.Items);

            // 4. Delete the custom folder -> node moves safely to fallback folder without data loss
            await vm.DeleteFolderCommand.ExecuteAsync(customFolder);
            Assert.Equal(initialFolderCount, vm.FolderGroups.Count);
            Assert.Single(vm.FilteredNodes);
            Assert.Equal("Main-Workstation", vm.FilteredNodes[0].Name);
        }
        finally
        {
            if (File.Exists(tempWs)) File.Delete(tempWs);
        }
    }

    [Fact]
    public async Task WorkbenchViewModel_SupportsDataGripInlineTreeEditingSettingsAndSshKeyAuth()
    {
        var sshKeyNode = new ConnectionNode
        {
            Name = "Prod-EC2",
            Transport = TransportKind.Ssh,
            Host = "10.0.0.12",
            Port = 22,
            Username = "ubuntu",
            PrivateKeyPath = "~/.ssh/id_ed25519"
        };
        Assert.True(SshAuthBuilder.CanConnectWithoutPrompt(sshKeyNode, vaultSecret: null));

        var tempWs = Path.Combine(Path.GetTempPath(), $"vdesk-ws-inline-{Guid.NewGuid():N}.json");
        try
        {
            var repo = new WorkspaceRepository(tempWs);
            var doc = WorkspaceRepository.CreateDefaultDocument();
            doc.Connections.Add(sshKeyNode with { FolderId = "fld-servers" });
            await repo.SaveAsync(doc);

            using var vm = new MainWorkbenchViewModel(
                repo,
                new LocalizationService("ko"),
                Array.Empty<IRuntimeEngine>(),
                Array.Empty<ISessionViewFactory>(),
                new StubVault(),
                new StubMonitor());

            await vm.InitializeAsync(startBackgroundLoops: false);

            // Steady cursor is default (BlinkTerminalCursor == false)
            Assert.False(vm.BlinkTerminalCursor);
            Assert.False(VtTerminalCanvas.GlobalBlinkCursor);

            // Dedicated Settings tab switches cleanly
            vm.ShowSettingsRailCommand.Execute(null);
            Assert.True(vm.IsSettingsViewVisible);

            // DataGrip-style inline folder creation enters edit mode directly inside tree
            await vm.AddInlineFolderCommand.ExecuteAsync(null);
            var inlineFolder = vm.FolderGroups.Last();
            Assert.True(inlineFolder.IsEditing);
            inlineFolder.EditableName = "AWS-Cluster";
            await inlineFolder.CommitInlineRenameAsync();
            Assert.False(inlineFolder.IsEditing);
            Assert.Equal("AWS-Cluster", inlineFolder.Name);

            // DataGrip-style F2 inline node rename + 1-click context menu folder move
            var nodeVm = vm.FilteredNodes[0];
            vm.BeginRenameNodeCommand.Execute(nodeVm);
            Assert.True(nodeVm.IsEditing);
            nodeVm.EditableName = "Prod-Gateway";
            await nodeVm.CommitInlineRenameAsync();
            Assert.Equal("Prod-Gateway", nodeVm.Name);

            await vm.MoveNodeToFolderAsync(nodeVm, inlineFolder);
            Assert.Single(inlineFolder.Items);

            // Language dropdown updates CurrentCode cleanly
            vm.SelectedLocaleOption = vm.AvailableLocales.Single(l => l.Code == "en");
            Assert.Equal("en", vm.Loc.CurrentCode);

            // Granular redirection checkbox switches node preset to SecurityPreset.Custom & persists
            vm.SelectedNode = nodeVm;
            Assert.False(vm.SecAllowDrives);
            vm.SecAllowDrives = true;
            await Task.Delay(30);
            Assert.Equal(SecurityPreset.Custom, nodeVm.Node.SecurityPolicy.Preset);
            Assert.True(nodeVm.Node.SecurityPolicy.AllowDrives);
            Assert.Equal("Custom", nodeVm.SecurityBadge);

            // Selecting Isolated preset snaps all granular toggles back to Isolated rules
            await vm.SetSelectedSecurityPresetCommand.ExecuteAsync(SecurityPreset.Isolated);
            Assert.False(vm.SecAllowClipboard);
            Assert.False(vm.SecAllowDrives);

            // Live Light / Dark / System theme preference switching persists to workspace.json
            AppThemePreference? notifiedPref = null;
            vm.ThemePreferenceChanged = p => notifiedPref = p;
            await vm.ChooseThemePreferenceCommand.ExecuteAsync(AppThemePreference.Light);
            Assert.Equal(AppThemePreference.Light, vm.ThemePreference);
            Assert.Equal(AppThemePreference.Light, notifiedPref);

            var reloadedDoc = await repo.LoadAsync();
            Assert.Equal(AppThemePreference.Light, reloadedDoc.ThemePreference);

            // OS auto-detection + manual OS override + Linux Hyper-V Basic Console auto-selection
            var linuxVmNode = new ConnectionNode
            {
                Name = "cka-worker1",
                Transport = TransportKind.HyperVConsole,
                Runtime = new RuntimeBinding { EngineId = "hyperv", ResourceId = Guid.NewGuid().ToString("D") }
            };
            var winVmNode = new ConnectionNode
            {
                Name = "Work-Windows",
                Transport = TransportKind.HyperVConsole,
                Runtime = new RuntimeBinding { EngineId = "hyperv", ResourceId = Guid.NewGuid().ToString("D") }
            };
            var linuxItem = new NodeItemViewModel(linuxVmNode);
            var winItem = new NodeItemViewModel(winVmNode);

            Assert.Equal(GuestOsKind.Linux, linuxItem.EffectiveOs);
            Assert.Same(NodeItemViewModel.GeoOsLinux, linuxItem.IconGeometry);
            Assert.Same(ThemePalette.OsLinuxFg, linuxItem.IconBrush);
            Assert.Equal(GuestOsKind.Windows, winItem.EffectiveOs);
            Assert.Same(NodeItemViewModel.GeoOsWindows, winItem.IconGeometry);
            Assert.Same(ThemePalette.OsWindowsFg, winItem.IconBrush);
            Assert.NotSame(linuxItem.IconBrush, winItem.IconBrush);

            // Manual OS override in Inspector persists and flips icon immediately
            await vm.SetSelectedOsOverrideCommand.ExecuteAsync(GuestOsKind.Linux);
            Assert.Equal(GuestOsKind.Linux, nodeVm.EffectiveOs);
            Assert.Same(NodeItemViewModel.GeoOsLinux, nodeVm.IconGeometry);

            // Folder Batch Stop & Warm Startup Sync Feedback
            var labVmGuid = Guid.NewGuid().ToString("D").ToUpperInvariant();
            var labWs = Path.Combine(Path.GetTempPath(), $"vdesk-ws-batch-{Guid.NewGuid():N}.json");
            try
            {
                var labRepo = new WorkspaceRepository(labWs);
                var labDoc = WorkspaceRepository.CreateDefaultDocument();
                labDoc.Connections.Add(new ConnectionNode
                {
                    Name = "cka-node1",
                    FolderId = "fld-labs",
                    Transport = TransportKind.HyperVConsole,
                    Runtime = new RuntimeBinding { EngineId = "hyperv", ResourceId = labVmGuid }
                });
                await labRepo.SaveAsync(labDoc);

                var gate = new TaskCompletionSource<IReadOnlyList<ComputeResource>>();
                var stubEngine = new StubRuntimeEngine("hyperv", gate);
                using var batchVm = new MainWorkbenchViewModel(
                    labRepo,
                    new LocalizationService("ko"),
                    [stubEngine],
                    Array.Empty<ISessionViewFactory>(),
                    new StubVault(),
                    new StubMonitor());

                var initTask = batchVm.InitializeAsync(startBackgroundLoops: false);
                await Task.Delay(30);
                Assert.True(batchVm.ShowWarmStartupSyncBanner);
                Assert.Equal("확인 중", batchVm.FilteredNodes[0].StatePillText);

                gate.SetResult(
                [
                    new ComputeResource
                    {
                        EngineId = "hyperv",
                        ResourceId = labVmGuid,
                        Name = "cka-node1",
                        State = ResourceState.Running,
                        MemoryAssignedMB = 2048
                    }
                ]);
                await initTask;

                Assert.False(batchVm.ShowWarmStartupSyncBanner);

                var labsGroup = batchVm.FolderGroups.Single(g => g.Id == "fld-labs");
                await batchVm.StopFolderResourcesAsync(labsGroup);
                Assert.Contains(labVmGuid, stubEngine.SavedResourceIds);
            }
            finally
            {
                if (File.Exists(labWs)) File.Delete(labWs);
            }

            // Connecting a Linux Hyper-V VM starts directly in Basic mode + Dashboard rail & SessionTabBar visibility lifecycle
            var hvHandle = new FakeSessionHandle { UseEnhancedMode = true };
            using var hvVm = new MainWorkbenchViewModel(
                repo,
                new LocalizationService("ko"),
                Array.Empty<IRuntimeEngine>(),
                [new FakeSshFactory(hvHandle)],
                new StubVault(),
                new StubMonitor());
            await hvVm.InitializeAsync(startBackgroundLoops: false);
            Assert.False(hvVm.IsSessionTabBarVisible);
            Assert.Same(ThemePalette.SegSelectedAccent, hvVm.RailDashboardBg);

            await hvVm.ConnectNodeAsync(linuxItem);
            Assert.True(hvVm.IsSessionTabBarVisible);
            Assert.False(hvHandle.UseEnhancedMode);
            Assert.Equal("Basic", hvVm.ActiveSessionTab!.ModeButtonLabel);
            Assert.False(hvVm.ActiveSessionTab.SupportsDynamicResolution);

            var activeTab = hvVm.ActiveSessionTab!;
            Assert.True(activeTab.IsActive);
            Assert.Same(ThemePalette.SegTransparent, hvVm.RailDashboardBg);

            hvVm.ShowSettingsRailCommand.Execute(null);
            Assert.False(activeTab.IsActive);
            Assert.Same(ThemePalette.SegTransparent, hvVm.RailDashboardBg);

            hvVm.SelectDashboardCommand.Execute(null);
            Assert.False(activeTab.IsActive);
            Assert.Same(ThemePalette.SegSelectedAccent, hvVm.RailDashboardBg);

            hvVm.SelectSessionTabCommand.Execute(activeTab);
            Assert.True(activeTab.IsActive);
            Assert.Same(ThemePalette.SegTransparent, hvVm.RailDashboardBg);

            hvVm.CloseSessionTabCommand.Execute(activeTab);
            Assert.False(hvVm.IsSessionTabBarVisible);
            Assert.Same(ThemePalette.SegSelectedAccent, hvVm.RailDashboardBg);

            // Ensure no third-party 'OrbStack' trademark appears in Wsl.SectionTitle
            Assert.DoesNotContain("OrbStack", hvVm.Loc["Wsl.SectionTitle"], StringComparison.OrdinalIgnoreCase);

            // Inline Vault Credential via Dropdown Option ("+ 새 자격증명 추가...", no "바로" wording!)
            Assert.DoesNotContain("바로", hvVm.Loc["Vault.QuickAddBtn"]);
            Assert.DoesNotContain("바로", hvVm.Loc["Vault.QuickAddTitle"]);
            Assert.DoesNotContain("바로", hvVm.Loc["Vault.QuickAddSubtitle"]);
            Assert.Contains(hvVm.VaultDropdownOptions, o => o.IsAddNewAction);

            hvVm.OpenNewConnectionModalCommand.Execute(null);
            hvVm.ConnHostInput = "10.10.10.20";
            hvVm.ConnUserInput = "";
            hvVm.ModalVaultOption = hvVm.VaultDropdownOptions.Last(o => o.IsAddNewAction);
            Assert.Null(hvVm.ModalVaultOption); // Reverted cleanly so "+ 새 자격증명 추가..." is never stuck as selected item
            Assert.True(hvVm.IsNewConnectionModalOpen);
            Assert.True(hvVm.IsQuickVaultModalOpen);

            hvVm.QuickCredName = "Quick-Ubuntu";
            hvVm.QuickCredUsername = "ubuntu";
            hvVm.QuickCredSecret = "s3cret";
            await hvVm.SaveQuickVaultCredentialCommand.ExecuteAsync(null);
            Assert.False(hvVm.IsQuickVaultModalOpen);
            Assert.True(hvVm.IsNewConnectionModalOpen);
            Assert.Equal("Quick-Ubuntu", hvVm.ConnSelectedCredential?.Name);
            Assert.Equal("Quick-Ubuntu", hvVm.ModalVaultOption?.Credential?.Name);
            Assert.Equal("ubuntu", hvVm.ConnUserInput);
            Assert.DoesNotContain("바로", hvVm.StatusBanner);
            Assert.True(hvVm.DismissTopmostModal());
            Assert.False(hvVm.IsNewConnectionModalOpen);

            // Inspector inline Vault via Dropdown Option auto-selects & persists to selected connection
            hvVm.SelectedNode = hvVm.FilteredNodes[0];
            hvVm.EditNodeUsername = "";
            hvVm.InspectorVaultOption = hvVm.VaultDropdownOptions.Last(o => o.IsAddNewAction);
            Assert.True(hvVm.IsQuickVaultModalOpen);
            hvVm.QuickCredName = "Inspector-Key";
            hvVm.QuickCredUsername = "devops";
            hvVm.QuickCredSecret = "pw-999";
            await hvVm.SaveQuickVaultCredentialCommand.ExecuteAsync(null);
            Assert.Equal("Inspector-Key", hvVm.EditNodeCredential?.Name);
            Assert.Equal("Inspector-Key", hvVm.InspectorVaultOption?.Credential?.Name);
            Assert.Equal("devops", hvVm.EditNodeUsername);

            // Unified Confirmation Dialog: intercepts live tab close, persists ConfirmCloseSingleTab = false via checkbox
            var confirmTabHandle = new FakeSessionHandle();
            using var confirmVm = new MainWorkbenchViewModel(
                repo,
                new LocalizationService("ko"),
                Array.Empty<IRuntimeEngine>(),
                [new FakeSshFactory(confirmTabHandle)],
                new StubVault(),
                new StubMonitor());
            await confirmVm.InitializeAsync(startBackgroundLoops: false);
            await confirmVm.ConnectNodeAsync(confirmVm.FilteredNodes[0]);
            var liveTab = Assert.Single(confirmVm.OpenTabs);

            confirmVm.RequestCloseSessionTabCommand.Execute(liveTab);
            Assert.True(confirmVm.IsConfirmModalOpen);
            Assert.Single(confirmVm.OpenTabs);
            Assert.True(confirmVm.DismissTopmostModal());
            Assert.False(confirmVm.IsConfirmModalOpen);
            Assert.Single(confirmVm.OpenTabs); // Canceling keeps session alive!

            confirmVm.RequestCloseSessionTabCommand.Execute(liveTab);
            confirmVm.ConfirmModalDontAskChecked = true;
            await confirmVm.AcceptConfirmModalCommand.ExecuteAsync(null);
            Assert.Empty(confirmVm.OpenTabs);
            Assert.False(confirmVm.ConfirmCloseSingleTab);
            Assert.False((await repo.LoadAsync()).ConfirmCloseSingleTab);

            // Destructive connection delete only fires after confirmation acceptance
            var targetConn = confirmVm.FilteredNodes.First(n => !n.IsManagedRuntime);
            confirmVm.SelectedNode = targetConn;
            confirmVm.RequestDeleteConnectionCommand.Execute(null);
            Assert.True(confirmVm.IsConfirmModalOpen);
            Assert.True(confirmVm.IsConfirmDanger);
            confirmVm.CancelConfirmModalCommand.Execute(null);
            Assert.Contains(confirmVm.FilteredNodes, n => n.Id == targetConn.Id);
            confirmVm.RequestDeleteConnectionCommand.Execute(null);
            await confirmVm.AcceptConfirmModalCommand.ExecuteAsync(null);
            Assert.DoesNotContain(confirmVm.FilteredNodes, n => n.Id == targetConn.Id);

            // 1. Pending folder creation cancels cleanly on Escape or empty commit with zero leftover "새 폴더"
            var folderCountBefore = hvVm.FolderGroups.Count;
            await hvVm.AddInlineFolderCommand.ExecuteAsync(null);
            Assert.Equal(folderCountBefore + 1, hvVm.FolderGroups.Count);
            var pendingRoot = hvVm.FolderGroups.Last();
            Assert.True(pendingRoot.IsPendingCreation);
            pendingRoot.EditableName = "ShouldBeDiscarded";
            pendingRoot.CancelInlineRename(); // Escape / [×] button
            Assert.Equal(folderCountBefore, hvVm.FolderGroups.Count);

            await hvVm.AddInlineFolderCommand.ExecuteAsync(null);
            var pendingEmpty = hvVm.FolderGroups.Last();
            pendingEmpty.EditableName = "   ";
            await pendingEmpty.CommitInlineRenameAsync(); // LostFocus while empty -> auto-discards!
            Assert.Equal(folderCountBefore, hvVm.FolderGroups.Count);

            // 2. 2-Level Subfolders: create subfolder under root, cap at 2 levels, and promote back to root
            var labsRoot = hvVm.FolderGroups.Single(g => g.Id == "fld-labs");
            await hvVm.AddInlineSubFolderAsync(labsRoot);
            var subPending = Assert.Single(labsRoot.SubFolders);
            subPending.EditableName = "CKA-Cluster";
            await subPending.CommitInlineRenameAsync();
            var ckaSub = Assert.Single(labsRoot.SubFolders);
            Assert.True(ckaSub.IsSubFolder);
            Assert.Contains("CKA-Cluster", ckaSub.DisplayHierarchyName);
            Assert.Contains(hvVm.AssignableFolders, f => f.Id == ckaSub.Id);

            // Invoking AddInlineSubFolderAsync on a 2nd-level subfolder creates a sibling (never 3rd level)
            await hvVm.AddInlineSubFolderAsync(ckaSub);
            Assert.Equal(2, labsRoot.SubFolders.Count);
            Assert.Empty(ckaSub.SubFolders);
            labsRoot.SubFolders.Last().CancelInlineRename();
            Assert.Single(labsRoot.SubFolders);

            await hvVm.PromoteSubFolderToRootAsync(ckaSub);
            Assert.Empty(labsRoot.SubFolders);
            Assert.Contains(hvVm.FolderGroups, g => g.Name == "CKA-Cluster" && !g.IsSubFolder);

            // 3. Inspector auto-syncs with active session tab + shows mismatch banner when clicking another tree node + remote telemetry & error log copy
            var sshNodeA = new ConnectionNode { Name = "SSH-Alpha", Transport = TransportKind.Ssh, Host = "10.0.1.10", Port = 22 };
            var sshNodeB = new ConnectionNode { Name = "SSH-Beta", Transport = TransportKind.Ssh, Host = "10.0.1.11", Port = 22 };
            var docForSync = await repo.LoadAsync();
            docForSync.Connections.Add(sshNodeA);
            docForSync.Connections.Add(sshNodeB);
            await repo.SaveAsync(docForSync);

            var teleHandle = new FakeSessionHandle();
            using var syncVm = new MainWorkbenchViewModel(
                repo,
                new LocalizationService("ko"),
                Array.Empty<IRuntimeEngine>(),
                [new FakeSshFactory(teleHandle)],
                new StubVault(),
                new StubMonitor());
            string? copiedLog = null;
            syncVm.CopyTextToClipboardCallback = txt => { copiedLog = txt; return Task.CompletedTask; };
            await syncVm.InitializeAsync(startBackgroundLoops: false);

            var alphaVm = syncVm.FilteredNodes.Single(n => n.Name == "SSH-Alpha");
            var betaVm = syncVm.FilteredNodes.Single(n => n.Name == "SSH-Beta");
            await syncVm.ConnectNodeAsync(alphaVm);
            Assert.Same(alphaVm, syncVm.SelectedNode);
            Assert.False(syncVm.IsInspectorViewingDifferentFromActiveTab);

            // Selecting Beta in the tree while Alpha tab is active raises mismatch notice; SyncInspectorToActiveTab snaps back!
            syncVm.SelectedNode = betaVm;
            Assert.True(syncVm.IsInspectorViewingDifferentFromActiveTab);
            Assert.Contains("SSH-Alpha", syncVm.InspectorTabMismatchText);
            syncVm.SyncInspectorToActiveTabCommand.Execute(null);
            Assert.Same(alphaVm, syncVm.SelectedNode);
            Assert.False(syncVm.IsInspectorViewingDifferentFromActiveTab);

            // Remote host telemetry updates tree right metric & inspector load summary
            teleHandle.SimulateRemoteTelemetry(27.4, 3.2, 8.0);
            Assert.Equal("27%", alphaVm.TreeRightMetric);
            Assert.Contains("CPU 27%", syncVm.SelectedLoadSummary);

            // Connection error diagnostic populates session banner + modal + redacted 1-click clipboard copy
            var diag = SessionErrorDiagnostic.FromException(
                "SSH 연결 오류",
                sshNodeA,
                new InvalidOperationException("Connection refused on port 22 (password=topsecret123)"));
            teleHandle.SimulateError(diag);
            Assert.True(syncVm.ActiveSessionTab!.HasError);
            Assert.True(syncVm.HasRecentError);
            syncVm.OpenErrorLogModalCommand.Execute(null);
            Assert.True(syncVm.IsErrorLogModalOpen);
            await syncVm.CopyErrorLogCommand.ExecuteAsync(null);
            Assert.NotNull(copiedLog);
            Assert.Contains("SSH-Alpha", copiedLog);
            Assert.DoesNotContain("topsecret123", copiedLog);
            Assert.True(syncVm.DismissTopmostModal());
            Assert.False(syncVm.IsErrorLogModalOpen);

            // 4. Per-host spinner state text ("종료 중" / "기동 중") + Quick Launch pinning + Post-login Save-to-Vault
            using (betaVm.BeginActivity("종료 중"))
            {
                Assert.True(betaVm.ShowSpinner);
                Assert.Equal("종료 중", betaVm.TreeRightMetric);
                Assert.Equal("종료 중", betaVm.StatePillText);
            }
            Assert.False(betaVm.ShowSpinner);

            await syncVm.TogglePinNodeAsync(betaVm);
            Assert.True(betaVm.IsPinned);
            Assert.Same(betaVm, syncVm.QuickLaunchNodes[0]);

            teleHandle.SimulateInteractiveLogin("ubuntu", "verified-pw-777");
            Assert.True(syncVm.ActiveSessionTab!.HasVaultSaveOffer);
            await syncVm.SaveSessionOfferToVaultAsync(syncVm.ActiveSessionTab);
            Assert.False(syncVm.ActiveSessionTab.HasVaultSaveOffer);
            Assert.NotNull(alphaVm.Node.CredentialId);
            Assert.Equal("ubuntu", alphaVm.Node.Username);

            // 5. Tailscale Remote Console: strict CGNAT allowlist + live HTTP PIN auth + session invalidation
            Assert.True(TailscaleRemoteWebGateway.IsAllowedClientAddress(System.Net.IPAddress.Loopback));
            Assert.True(TailscaleRemoteWebGateway.IsAllowedClientAddress(System.Net.IPAddress.Parse("100.101.42.99")));
            Assert.True(TailscaleRemoteWebGateway.IsAllowedClientAddress(System.Net.IPAddress.Parse("fd7a:115c:a1e0::1")));
            Assert.False(TailscaleRemoteWebGateway.IsAllowedClientAddress(System.Net.IPAddress.Parse("192.168.1.50")));
            Assert.False(TailscaleRemoteWebGateway.IsAllowedClientAddress(System.Net.IPAddress.Parse("10.0.0.5")));
            Assert.False(TailscaleRemoteWebGateway.IsAllowedClientAddress(System.Net.IPAddress.Parse("100.128.0.1")));

            syncVm.RemoteConsolePort = 0; // Ephemeral test port
            syncVm.StartRemoteConsoleInternal(loopbackOnlyForTest: true);
            Assert.True(syncVm.IsRemoteConsoleRunning);

            using var handler = new HttpClientHandler { UseCookies = true };
            using var http = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{syncVm.RemoteGateway.BoundPort}") };

            var unauthResp = await http.GetAsync("/api/state");
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unauthResp.StatusCode);

            var badAuth = await http.PostAsync("/api/auth", new StringContent("""{"pin":"000000"}""", System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, badAuth.StatusCode);

            var goodAuth = await http.PostAsync("/api/auth", new StringContent($$"""{"pin":"{{syncVm.RemoteConsolePin}}"}""", System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(System.Net.HttpStatusCode.OK, goodAuth.StatusCode);

            var stateResp = await http.GetAsync("/api/state");
            Assert.Equal(System.Net.HttpStatusCode.OK, stateResp.StatusCode);
            var stateJson = await stateResp.Content.ReadAsStringAsync();
            Assert.Contains("SSH-Alpha", stateJson);

            // Regenerating PIN rotates HMAC signing key and immediately revokes old mobile sessions!
            syncVm.RegenerateRemoteConsolePin();
            var revokedResp = await http.GetAsync("/api/state");
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, revokedResp.StatusCode);
        }
        finally
        {
            if (File.Exists(tempWs)) File.Delete(tempWs);
        }
    }

    [Fact]
    public async Task VdiSecurityPolicyAndClusterBatchStop_SyncsLiveSessionAndFallsBackToGracefulShutdown()
    {
        var tempWs = Path.Combine(Path.GetTempPath(), $"vdesk-ws-vdi-{Guid.NewGuid():N}.json");
        try
        {
            var repo = new WorkspaceRepository(tempWs);
            var doc = WorkspaceRepository.CreateDefaultDocument();
            var fciVmGuid = Guid.NewGuid().ToString("D").ToUpperInvariant();
            doc.Connections.Add(new ConnectionNode
            {
                Id = "node-fci",
                Name = "fci-sql1",
                FolderId = "fld-labs",
                Transport = TransportKind.HyperVConsole,
                Host = "localhost",
                Port = 2179,
                Runtime = new RuntimeBinding { EngineId = "hyperv", ResourceId = fciVmGuid }
            });
            await repo.SaveAsync(doc);

            var fciEngine = new ClusterRejectingSaveEngine("hyperv", fciVmGuid);
            var vdiFactory = new VdiInspectableSessionFactory();

            using var vm = new MainWorkbenchViewModel(
                repo,
                new LocalizationService("ko"),
                [fciEngine],
                [vdiFactory],
                new StubVault(),
                new StubMonitor());

            await vm.InitializeAsync(startBackgroundLoops: false);
            var fciNodeVm = vm.FilteredNodes.Single(n => n.Name == "fci-sql1");

            // Running VM shows CanControlRunningPower = true, CanStartManagedPower = false
            Assert.True(fciNodeVm.CanControlRunningPower);
            Assert.False(fciNodeVm.CanStartManagedPower);

            await vm.ConnectNodeAsync(fciNodeVm);
            Assert.NotNull(vm.ActiveSessionTab);
            Assert.True(vm.ActiveSessionTab!.SupportsDeviceRedirection);
            Assert.True(vm.ActiveSessionTab.SupportsSpecialKeys);

            // Live VDI Devices & Security update persists USB + Drives and triggers handle reconnect
            var nextPolicy = vm.ActiveSessionTab.Node.SecurityPolicy with
            {
                Preset = SecurityPreset.Custom,
                AllowDrives = true,
                AllowUsbDevices = true,
                AllowSmartCards = true
            };
            await vm.ApplyActiveSessionSecurityPolicyAsync(nextPolicy, reconnectNow: true);
            Assert.True(vm.ActiveSessionTab.Node.SecurityPolicy.AllowUsbDevices);
            Assert.True(vm.ActiveSessionTab.Node.SecurityPolicy.AllowDrives);
            Assert.Contains("USB", vm.ActiveSessionTab.SecurityShieldText);
            Assert.Equal(1, vdiFactory.LastHandle!.PolicyReconnectCount);

            // Special keys route cleanly to session handle
            vm.ActiveSessionTab.SendSpecialKey(RemoteSpecialKeyKind.CtrlAltDel);
            Assert.Equal(RemoteSpecialKeyKind.CtrlAltDel, vdiFactory.LastHandle.LastSentKey);

            // Batch stop on FCI cluster VM: SaveState throws WMI 32775 -> falls back to graceful ShutdownAsync (NOT hard TurnOffAsync!)
            var labsGroup = vm.FolderGroups.Single(g => g.Id == "fld-labs");
            await vm.StopFolderResourcesAsync(labsGroup);
            Assert.Equal(1, fciEngine.SaveAttemptCount);
            Assert.Equal(1, fciEngine.GracefulShutdownCount);
            Assert.Equal(0, fciEngine.HardTurnOffCount);

            // Once Off, CanStartManagedPower = true and CanControlRunningPower = false!
            Assert.False(fciNodeVm.CanControlRunningPower);
            Assert.True(fciNodeVm.CanStartManagedPower);
        }
        finally
        {
            if (File.Exists(tempWs)) File.Delete(tempWs);
        }
    }

    private sealed class ClusterRejectingSaveEngine(string engineId, string vmId) : IRuntimeEngine
    {
        private ResourceState _state = ResourceState.Running;
        public int SaveAttemptCount { get; private set; }
        public int GracefulShutdownCount { get; private set; }
        public int HardTurnOffCount { get; private set; }
        public string EngineId { get; } = engineId;
        public string DisplayName => EngineId;
        public bool IsSupported => true;

        public Task<IReadOnlyList<ComputeResource>> ListResourcesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ComputeResource>>(
            [
                new ComputeResource
                {
                    EngineId = EngineId,
                    ResourceId = vmId,
                    Name = "fci-sql1",
                    Kind = ComputeKind.VirtualMachine,
                    State = _state,
                    CpuCores = 4,
                    MemoryAssignedMB = 8192
                }
            ]);

        public Task SaveStateAsync(string resourceId, CancellationToken ct = default)
        {
            SaveAttemptCount++;
            throw new InvalidOperationException("WMI ReturnValue=32775");
        }

        public Task ShutdownAsync(string resourceId, CancellationToken ct = default)
        {
            GracefulShutdownCount++;
            _state = ResourceState.Off;
            return Task.CompletedTask;
        }

        public Task TurnOffAsync(string resourceId, CancellationToken ct = default)
        {
            HardTurnOffCount++;
            _state = ResourceState.Off;
            return Task.CompletedTask;
        }

        public Task StartAsync(string resourceId, CancellationToken ct = default) { _state = ResourceState.Running; return Task.CompletedTask; }
        public Task RestartAsync(string resourceId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<ResourceSnapshot>> ListSnapshotsAsync(string resourceId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ResourceSnapshot>>([]);
        public Task CreateSnapshotAsync(string resourceId, string snapshotName, CancellationToken ct = default) => Task.CompletedTask;
        public Task ApplySnapshotAsync(string resourceId, string snapshotId, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteSnapshotAsync(string resourceId, string snapshotId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<VirtualSwitchSummary>> ListSwitchesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<VirtualSwitchSummary>>([]);
        public Task<string> CreateVmAsync(VmCreateSpec spec, CancellationToken ct = default) => Task.FromResult(string.Empty);
        public Task UpdateHardwareAsync(string resourceId, VmHardwareUpdate update, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<DiagnosticCheck>> DiagnoseAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DiagnosticCheck>>([]);
    }

    private sealed class VdiInspectableSessionFactory : ISessionViewFactory
    {
        public VdiInspectableHandle? LastHandle { get; private set; }
        public bool CanHandle(TransportKind kind) => kind == TransportKind.HyperVConsole;
        public ISessionControlHandle CreateSession(ConnectionNode node, string? decryptedSecret, Action<string> onStatus) =>
            LastHandle = new VdiInspectableHandle();
    }

    private sealed class VdiInspectableHandle : ISessionControlHandle
    {
        public Avalonia.Controls.Control View { get; } = new Avalonia.Controls.Border();
        public bool UseEnhancedMode { get; set; } = true;
        public bool SupportsSpecialKeys => true;
        public bool SupportsDeviceRedirection => true;
        public int PolicyReconnectCount { get; private set; }
        public RemoteSpecialKeyKind? LastSentKey { get; private set; }
        public event Action? ExitedCleanly { add { } remove { } }
        public void Reconnect() { }
        public void FitResolution() { }
        public void SendSpecialKey(RemoteSpecialKeyKind key) => LastSentKey = key;
        public void ApplyUpdatedNodePolicy(ConnectionNode updatedNode, bool reconnectNow)
        {
            if (reconnectNow) PolicyReconnectCount++;
        }
        public void Dispose() { }
    }

    [Fact]
    public async Task MultiSessionSplitViewCpuHealthAndRemoteScreenStream_WorksEndToEnd()
    {
        var tempWs = Path.Combine(Path.GetTempPath(), $"vdesk-ws-split-{Guid.NewGuid():N}.json");
        try
        {
            var repo = new WorkspaceRepository(tempWs);
            var doc = WorkspaceRepository.CreateDefaultDocument();
            doc.Folders.Add(new FolderNode { Id = "sub-db", Name = "DB-Cluster", ParentId = "fld-servers", SortOrder = 1 });
            doc.Connections.Add(new ConnectionNode
            {
                Id = "ssh-prod",
                Name = "Prod-Linux",
                FolderId = "sub-db",
                Transport = TransportKind.Ssh,
                Host = "10.0.1.10",
                Port = 22
            });
            doc.Connections.Add(new ConnectionNode
            {
                Id = "rdp-win",
                Name = "Win-Server",
                FolderId = "fld-servers",
                Transport = TransportKind.Rdp,
                Host = "10.0.1.20",
                Port = 3389
            });
            doc.Connections.Add(new ConnectionNode
            {
                Id = "hv-console-single",
                Name = "Local-Win11",
                FolderId = "fld-labs",
                Transport = TransportKind.HyperVConsole,
                Host = "localhost",
                Port = 2179,
                Runtime = new RuntimeBinding { EngineId = "hyperv", ResourceId = Guid.NewGuid().ToString("D") }
            });
            await repo.SaveAsync(doc);

            var screenBridge = new StubRemoteScreenBridge();
            var factory = new ScreenCapableTestFactory(screenBridge);

            using var vm = new MainWorkbenchViewModel(
                repo,
                new LocalizationService("ko"),
                Array.Empty<IRuntimeEngine>(),
                [factory],
                new StubVault(),
                new StubMonitor());

            var prevUi = CultureInfo.CurrentUICulture;
            try
            {
                // Simulate English OS (like GitHub Actions windows-latest) to ensure explicit "ko" Loc is preserved when doc.Language == "auto"!
                CultureInfo.CurrentUICulture = new CultureInfo("en-US");
                await vm.InitializeAsync(startBackgroundLoops: false);
            }
            finally
            {
                CultureInfo.CurrentUICulture = prevUi;
            }

            // 1. CPU & Memory health pills show unified Korean status labels
            Assert.Equal("원활", vm.CpuHealthText);
            Assert.Equal("원활", vm.RamHealthText);
            vm.CpuRatioPercent = 65;
            Assert.Equal("보통", vm.CpuHealthText);
            vm.CpuRatioPercent = 91;
            Assert.Equal("혼잡", vm.CpuHealthText);

            // 2. Multi-session tabs: SSH opens Prod-Linux and Prod-Linux #2; single-seat 2179 reuses existing tab safely
            var sshNode = vm.FilteredNodes.Single(n => n.Id == "ssh-prod");
            var hvNode = vm.FilteredNodes.Single(n => n.Id == "hv-console-single");
            var rdpNode = vm.FilteredNodes.Single(n => n.Id == "rdp-win");

            await vm.ConnectNodeAsync(sshNode);
            Assert.Single(vm.OpenTabs);
            Assert.Equal("Prod-Linux", vm.OpenTabs[0].Title);

            // Split View with 1 open tab exposes Right Empty Split Picker first
            vm.ToggleSplitViewCommand.Execute(null);
            Assert.True(vm.IsSplitViewEnabled);
            Assert.True(vm.ShowSplitRightEmptyState);
            Assert.Equal(SessionViewportSlot.SplitLeft, vm.OpenTabs[0].ViewportSlot);

            // Clicking "+ 현재 호스트 새 세션으로 열기" opens Prod-Linux #2 straight into Right Split!
            await vm.DuplicateActiveTabToRightSplitCommand.ExecuteAsync(null);
            Assert.Equal(2, vm.OpenTabs.Count);
            Assert.Equal("Prod-Linux #2", vm.OpenTabs[1].Title);
            Assert.False(vm.ShowSplitRightEmptyState);
            Assert.Same(vm.OpenTabs[0], vm.LeftSplitTab);
            Assert.Same(vm.OpenTabs[1], vm.RightSplitTab);
            Assert.Equal(SessionViewportSlot.SplitLeft, vm.OpenTabs[0].ViewportSlot);
            Assert.Equal(SessionViewportSlot.SplitRight, vm.OpenTabs[1].ViewportSlot);

            // Selecting Left vs Right tab changes ActiveSessionTab WITHOUT swapping Left/Right pane slots!
            vm.SelectSessionTabCommand.Execute(vm.OpenTabs[0]);
            Assert.Same(vm.OpenTabs[0], vm.ActiveSessionTab);
            Assert.Same(vm.OpenTabs[0], vm.LeftSplitTab);
            Assert.Same(vm.OpenTabs[1], vm.RightSplitTab);

            // SwapSplitPanes swaps Left & Right cleanly
            vm.SwapSplitPanesCommand.Execute(null);
            Assert.Same(vm.OpenTabs[1], vm.LeftSplitTab);
            Assert.Same(vm.OpenTabs[0], vm.RightSplitTab);

            vm.ExitSplitViewCommand.Execute(null);
            Assert.False(vm.IsSplitViewEnabled);

            // Raw Hyper-V 2179 single-seat console reuses existing tab instead of kicking itself off
            await vm.ConnectNodeAsync(hvNode);
            var countAfterFirstHv = vm.OpenTabs.Count;
            await vm.ConnectNodeAsync(hvNode);
            Assert.Equal(countAfterFirstHv, vm.OpenTabs.Count);

            // 3. Tailscale Remote Console: 2-level folder tree, no "랩" wording, + live WebSocket /ws/screen JPEG stream & input!
            vm.RemoteConsolePort = 0;
            vm.StartRemoteConsoleInternal(loopbackOnlyForTest: true);

            var cookieContainer = new System.Net.CookieContainer();
            using var handler = new HttpClientHandler { UseCookies = true, CookieContainer = cookieContainer };
            var baseUri = new Uri($"http://127.0.0.1:{vm.RemoteGateway.BoundPort}");
            using var http = new HttpClient(handler) { BaseAddress = baseUri };

            var html = await http.GetStringAsync("/");
            Assert.DoesNotContain("실행 중 랩 일괄 절전", html);
            Assert.Contains("빠른 일괄 종료", html);
            Assert.Contains("interactive-widget=resizes-content", html);
            Assert.Contains("visualViewport", html);
            Assert.Contains("remoteCursor", html);

            // DNS Rebinding & Cross-Origin (CSWSH / CSRF) security checks
            Assert.False(VDesk.UI.Shared.Remote.TailscaleRemoteWebGateway.IsAllowedHostHeader(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["host"] = "evil-rebind.example:9470" }));
            Assert.True(VDesk.UI.Shared.Remote.TailscaleRemoteWebGateway.IsAllowedHostHeader(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["host"] = $"100.101.102.103:{vm.RemoteGateway.BoundPort}" }));
            Assert.False(VDesk.UI.Shared.Remote.TailscaleRemoteWebGateway.IsAllowedSameOrigin(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["host"] = $"127.0.0.1:{vm.RemoteGateway.BoundPort}",
                    ["origin"] = "http://evil.example"
                }));
            Assert.True(VDesk.UI.Shared.Remote.TailscaleRemoteWebGateway.IsAllowedSameOrigin(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["host"] = $"127.0.0.1:{vm.RemoteGateway.BoundPort}",
                    ["origin"] = $"http://127.0.0.1:{vm.RemoteGateway.BoundPort}"
                }));

            using (var evilOriginReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth")
            {
                Content = new StringContent($$"""{"pin":"{{vm.RemoteConsolePin}}"}""", System.Text.Encoding.UTF8, "application/json")
            })
            {
                evilOriginReq.Headers.TryAddWithoutValidation("Origin", "http://evil.example");
                using var evilResp = await http.SendAsync(evilOriginReq);
                Assert.Equal(System.Net.HttpStatusCode.Forbidden, evilResp.StatusCode);
            }

            var authResp = await http.PostAsync("/api/auth", new StringContent($$"""{"pin":"{{vm.RemoteConsolePin}}"}""", System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(System.Net.HttpStatusCode.OK, authResp.StatusCode);

            var stateJson = await http.GetStringAsync("/api/state");
            Assert.Contains("DB-Cluster", stateJson); // 2nd-level subfolder preserved in Remote Console tree!
            Assert.Contains("canOpenScreen", stateJson);

            using var wsClient = new System.Net.WebSockets.ClientWebSocket();
            wsClient.Options.Cookies = cookieContainer;
            await wsClient.ConnectAsync(new Uri($"ws://127.0.0.1:{vm.RemoteGateway.BoundPort}/ws/screen?id=rdp-win"), CancellationToken.None);

            var frameBuf = new byte[4096];
            using var wsTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var frameRes = await wsClient.ReceiveAsync(frameBuf, wsTimeout.Token);
            Assert.Equal(System.Net.WebSockets.WebSocketMessageType.Binary, frameRes.MessageType);
            Assert.True(frameRes.Count >= 4);

            var ptrCmd = System.Text.Encoding.UTF8.GetBytes("""{"t":"ptr","a":"click","x":0.25,"y":0.75,"b":0,"w":0}""");
            await wsClient.SendAsync(ptrCmd, System.Net.WebSockets.WebSocketMessageType.Text, true, wsTimeout.Token);
            var keyCmd = System.Text.Encoding.UTF8.GetBytes("""{"t":"key","k":"CtrlAltDel"}""");
            await wsClient.SendAsync(keyCmd, System.Net.WebSockets.WebSocketMessageType.Text, true, wsTimeout.Token);
            var chordCmd = System.Text.Encoding.UTF8.GetBytes("""{"t":"key","k":"v","c":true,"s":false,"a":false,"w":false}""");
            await wsClient.SendAsync(chordCmd, System.Net.WebSockets.WebSocketMessageType.Text, true, wsTimeout.Token);
            await Task.Delay(120);

            Assert.Equal("click", screenBridge.LastPointerAction);
            Assert.Equal("CtrlAltDel", screenBridge.LastSpecialKey);
            Assert.Equal("Ctrl+v", screenBridge.LastChordSummary);
            await wsClient.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
        }
        finally
        {
            if (File.Exists(tempWs)) File.Delete(tempWs);
        }
    }

    private sealed class ScreenCapableTestFactory(IRemoteScreenBridge screenBridge) : ISessionViewFactory
    {
        public bool CanHandle(TransportKind kind) => kind is TransportKind.Ssh or TransportKind.Rdp or TransportKind.HyperVConsole;
        public ISessionControlHandle CreateSession(ConnectionNode node, string? decryptedSecret, Action<string> onStatus) =>
            new ScreenCapableTestHandle(screenBridge);
    }

    private sealed class ScreenCapableTestHandle(IRemoteScreenBridge screenBridge) : ISessionControlHandle
    {
        public Control View { get; } = new Border();
        public bool UseEnhancedMode { get; set; } = true;
        public event Action? ExitedCleanly { add { } remove { } }
        public void Reconnect() { }
        public void FitResolution() { }
        public IRemoteScreenBridge? CreateRemoteScreenBridge() => screenBridge;
        public void Dispose() { }
    }

    private sealed class StubRemoteScreenBridge : IRemoteScreenBridge
    {
        public string? LastPointerAction { get; private set; }
        public string? LastSpecialKey { get; private set; }
        public string? LastChordSummary { get; private set; }
        public Task<byte[]?> CaptureJpegFrameAsync(int maxWidth, int jpegQuality, CancellationToken ct) =>
            Task.FromResult<byte[]?>([0xFF, 0xD8, 0xFF, 0xD9]);
        public void SendPointerEvent(string action, double normX, double normY, int button, int wheelDelta) =>
            LastPointerAction = action;
        public void SendKeyText(string text) { }
        public void SendSpecialKey(string keyName) => LastSpecialKey = keyName;
        public void SendKeyChord(string keyOrChar, bool ctrl, bool shift, bool alt, bool win) =>
            LastChordSummary = $"{(ctrl ? "Ctrl+" : "")}{(shift ? "Shift+" : "")}{(alt ? "Alt+" : "")}{(win ? "Win+" : "")}{keyOrChar}";
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubRuntimeEngine(string engineId, TaskCompletionSource<IReadOnlyList<ComputeResource>> firstPollGate) : IRuntimeEngine
    {
        private IReadOnlyList<ComputeResource>? _latest;
        public List<string> SavedResourceIds { get; } = [];
        public string EngineId { get; } = engineId;
        public string DisplayName => EngineId;
        public bool IsSupported => true;

        public async Task<IReadOnlyList<ComputeResource>> ListResourcesAsync(CancellationToken ct = default)
        {
            var initial = await firstPollGate.Task;
            return _latest ??= initial;
        }

        public Task SaveStateAsync(string resourceId, CancellationToken ct = default)
        {
            SavedResourceIds.Add(resourceId);
            _latest = (_latest ?? []).Select(r => r.ResourceId == resourceId ? r with { State = ResourceState.Saved } : r).ToList();
            return Task.CompletedTask;
        }

        public Task StartAsync(string resourceId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ShutdownAsync(string resourceId, CancellationToken ct = default) => Task.CompletedTask;
        public Task TurnOffAsync(string resourceId, CancellationToken ct = default) => Task.CompletedTask;
        public Task RestartAsync(string resourceId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<ResourceSnapshot>> ListSnapshotsAsync(string resourceId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ResourceSnapshot>>([]);
        public Task CreateSnapshotAsync(string resourceId, string snapshotName, CancellationToken ct = default) => Task.CompletedTask;
        public Task ApplySnapshotAsync(string resourceId, string snapshotId, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteSnapshotAsync(string resourceId, string snapshotId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<VirtualSwitchSummary>> ListSwitchesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<VirtualSwitchSummary>>([]);
        public Task<string> CreateVmAsync(VmCreateSpec spec, CancellationToken ct = default) => Task.FromResult(string.Empty);
        public Task UpdateHardwareAsync(string resourceId, VmHardwareUpdate update, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<DiagnosticCheck>> DiagnoseAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DiagnosticCheck>>([]);
    }
}
