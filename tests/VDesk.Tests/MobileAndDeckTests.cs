using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using VDesk.Application.Abstractions;
using VDesk.Application.Localization;
using VDesk.Application.Workspace;
using VDesk.Domain;
using VDesk.Transports.Ssh;
using VDesk.UI.Mobile.Remote;
using VDesk.UI.Mobile.ViewModels;
using VDesk.UI.Shared.Abstractions;
using VDesk.UI.Shared.Remote;

namespace VDesk.Tests;

public sealed class MobileAndDeckTests
{
    [Theory]
    [InlineData("100.64.0.1:9470")]
    [InlineData("http://100.81.198.107:9470")]
    [InlineData("100.127.255.254")]
    [InlineData("http://[fd7a:115c:a1e0::1234]:9470")]
    [InlineData("127.0.0.1:9470")]
    [InlineData("http://localhost:9470")]
    public void TailscaleDeckClient_AllowsValidTailscaleAndLoopbackEndpoints(string raw)
    {
        var (http, ws, origin) = TailscaleDeckClient.ParseAndValidateEndpoint(raw);
        Assert.StartsWith("http", http.Scheme, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("ws", ws.Scheme, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(origin));
    }

    [Theory]
    [InlineData("8.8.8.8:9470")]
    [InlineData("192.168.0.50:9470")]
    [InlineData("10.0.0.5:9470")]
    [InlineData("100.63.255.255:9470")]
    [InlineData("100.128.0.1:9470")]
    [InlineData("http://example.com:9470")]
    [InlineData("")]
    public void TailscaleDeckClient_RejectsNonTailscaleEndpoints(string raw)
    {
        Assert.ThrowsAny<Exception>(() => TailscaleDeckClient.ParseAndValidateEndpoint(raw));
    }

    [Fact]
    public void VtModifierTransformer_EncodesStickyCtrlAndAltCorrectly()
    {
        Assert.Equal([0x03], VtModifierTransformer.ApplyModifiers("c"u8, ctrl: true, alt: false));
        Assert.Equal([0x04], VtModifierTransformer.ApplyModifiers("D"u8, ctrl: true, alt: false));
        Assert.Equal([0x1A], VtModifierTransformer.ApplyModifiers("z"u8, ctrl: true, alt: false));
        Assert.Equal([0x1B, (byte)'f'], VtModifierTransformer.ApplyModifiers("f"u8, ctrl: false, alt: true));
        Assert.Equal([0x1B, 0x03], VtModifierTransformer.ApplyModifiers("c"u8, ctrl: true, alt: true));
    }

    [Fact]
    public async Task TailscaleDeckClient_EndToEndWithGateway_AuthStatePowerAndPtyWebSocket()
    {
        string? capturedPowerNode = null;
        string? capturedPowerAction = null;
        int capturedCols = 0;
        int capturedRows = 0;

        using var gateway = new TailscaleRemoteWebGateway
        {
            StateSnapshotProvider = () => Task.FromResult(new RemoteHostStateDto(
                HostName: "STUDIO-HOST",
                CpuSummary: "CPU 11%",
                CpuHealthText: "Normal",
                RamSummary: "16.0 / 64.0 GB",
                RamHealthText: "Healthy",
                RamPercent: 25.0,
                HasBatchStopTargets: true,
                Folders: [],
                Nodes:
                [
                    new RemoteNodeSummaryDto(
                        Id: "vm-win11",
                        Name: "Win11-Sandbox",
                        Protocol: "HV",
                        StateText: "Running",
                        IsRunning: true,
                        IsManagedRuntime: true,
                        CanOpenTerminal: false,
                        CanOpenScreen: true,
                        MetricText: "4 vCPU",
                        DetailText: "Hyper-V · 2179")
                ])),
            PowerActionHandler = (id, act) =>
            {
                capturedPowerNode = id;
                capturedPowerAction = act;
                return Task.FromResult($"Executed {act} on {id}");
            },
            TerminalBridgeFactory = (_, _) => Task.FromResult<IRemoteTerminalBridge>(
                new LoopbackEchoPtyBridge((c, r) =>
                {
                    capturedCols = c;
                    capturedRows = r;
                }))
        };

        gateway.Start(port: 0, loopbackOnlyForTest: true);
        var endpoint = $"127.0.0.1:{gateway.BoundPort}";

        using var client = new TailscaleDeckClient();

        // 1. Wrong PIN must fail
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.AuthenticateAsync(endpoint, "000000"));
        Assert.False(client.IsAuthenticated);

        // 2. Valid PIN succeeds
        await client.AuthenticateAsync(endpoint, gateway.AccessPin);
        Assert.True(client.IsAuthenticated);

        // 3. State snapshot matches
        var state = await client.GetStateAsync();
        Assert.Equal("STUDIO-HOST", state.HostName);
        Assert.Single(state.Nodes);
        Assert.Equal("Win11-Sandbox", state.Nodes[0].Name);

        // 4. Power mutation passes CSRF & Same-Origin check
        var powerMsg = await client.ExecutePowerActionAsync("vm-win11", "restart");
        Assert.Equal("vm-win11", capturedPowerNode);
        Assert.Equal("restart", capturedPowerAction);
        Assert.Contains("restart", powerMsg, StringComparison.OrdinalIgnoreCase);

        // 5. WebSocket PTY terminal resize + echo round-trip
        using (var ws = await client.ConnectTerminalSocketAsync("__host_ps__"))
        {
            var resizeCmd = Encoding.UTF8.GetBytes("\x01RESIZE:100,32");
            await ws.SendAsync(resizeCmd, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);

            var pingBytes = Encoding.UTF8.GetBytes("uname -a\n");
            await ws.SendAsync(pingBytes, WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);

            var rxBuf = new byte[256];
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var res = await ws.ReceiveAsync(rxBuf, cts.Token);
            var echoed = Encoding.UTF8.GetString(rxBuf, 0, res.Count);

            Assert.Equal("ECHO:uname -a\n", echoed);
            Assert.Equal(100, capturedCols);
            Assert.Equal(32, capturedRows);
        }

        // 6. Disconnect clears session
        await client.DisconnectAsync();
        Assert.False(client.IsAuthenticated);
    }

    [Fact]
    public async Task MobileShellViewModel_ConnectionLifecycleVaultAndBackNavigation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"kekodek-mobile-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var repo = new WorkspaceRepository(Path.Combine(tempDir, "workspace.json"));
            using var vault = new InMemoryTestVault();
            var knownHosts = new KnownHostsStore(Path.Combine(tempDir, "known_hosts.json"));
            var loc = new LocalizationService("ko");

            using var vm = new MobileShellViewModel(repo, vault, knownHosts, loc);
            await vm.InitializeAsync();

            Assert.Equal("원격 데크", vm.LblTabDeck);
            Assert.True(vm.HasNoConnections);

            // Add a vault secret
            vm.NewCredLabel = "Homelab-Ed25519";
            vm.NewCredKindIndex = 1;
            vm.NewCredUsername = "ubuntu";
            vm.NewCredSecret = "test-secret-material";
            await vm.AddVaultCredentialAsync();
            Assert.Single(vm.Credentials);

            // Open modal -> back navigation closes modal first
            vm.OpenNewConnectionModal();
            Assert.True(vm.IsNewConnModalOpen);
            Assert.True(vm.TryHandleBackNavigation());
            Assert.False(vm.IsNewConnModalOpen);

            // Save a new SSH connection
            vm.OpenNewConnectionModal();
            vm.NewConnName = "prod-api-01";
            vm.NewConnTransportIndex = 0; // SSH
            vm.NewConnHost = "10.0.1.10";
            vm.NewConnPort = "2222";
            vm.SelectedVaultCred = vm.Credentials[0];
            await vm.SaveNewConnectionAsync();

            Assert.Single(vm.DirectConnections);
            Assert.Equal(2222, vm.DirectConnections[0].Port);

            // Switch language to Japanese and verify live label update
            vm.SelectedLanguageIndex = 3; // ja
            Assert.Equal("リモートデッキ", vm.LblTabDeck);

            // Switch to Settings tab (index 4) -> Back returns to Connections tab (index 1), then next Back returns false
            vm.SwitchTab("4");
            Assert.Equal(4, vm.ActiveTabIndex);
            Assert.True(vm.IsTabSettings);
            Assert.True(vm.TryHandleBackNavigation());
            Assert.Equal(1, vm.ActiveTabIndex);
            Assert.False(vm.TryHandleBackNavigation());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task MobileShellViewModel_FoldersSecurityEditSshImportThemeAndKnownHostsParity()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"kekodek-mobile-parity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var repo = new WorkspaceRepository(Path.Combine(tempDir, "workspace.json"));
            using var vault = new InMemoryTestVault();
            var knownHosts = new KnownHostsStore(Path.Combine(tempDir, "known_hosts.json"));
            var loc = new LocalizationService("ko");

            AppThemePreference? observedTheme = null;
            using var vm = new MobileShellViewModel(repo, vault, knownHosts, loc)
            {
                ThemePreferenceChanged = p => observedTheme = p
            };
            await vm.InitializeAsync();

            // 1. Create root folder + subfolder (2-level hierarchy alongside default starter folders)
            var initialFolderCount = vm.FolderGroups.Count;
            vm.OpenFolderModal();
            Assert.True(vm.IsFolderModalOpen);
            vm.NewFolderName = "회사 서버";
            vm.NewFolderAllowBatchStop = true;
            await vm.SaveNewFolderAsync();
            Assert.False(vm.IsFolderModalOpen);
            Assert.Equal(initialFolderCount + 1, vm.FolderGroups.Count);
            var corpRoot = Assert.Single(vm.FolderGroups, f => f.Name == "회사 서버");

            vm.OpenFolderModal();
            vm.NewFolderName = "DB 클러스터";
            vm.SelectedParentFolderOption = vm.RootParentFolders.First(f => f.FolderId == corpRoot.Id);
            await vm.SaveNewFolderAsync();
            corpRoot = Assert.Single(vm.FolderGroups, f => f.Name == "회사 서버");
            Assert.Single(corpRoot.SubFolders);

            // 2. Import ~/.ssh/config text safely
            const string sshCfg = """
                Host db-primary
                    HostName 10.20.30.40
                    User postgres
                    Port 2222
                """;
            var imported = await vm.ImportSshConfigTextAsync(sshCfg);
            Assert.Equal(1, imported);
            Assert.Single(vm.DirectConnections);

            // 3. Edit connection: move into subfolder, pin, and set Isolated security preset
            var targetConn = vm.DirectConnections[0];
            vm.OpenEditConnectionModal(targetConn);
            Assert.True(vm.IsEditingExistingConn);
            vm.NewConnName = "Prod-DB-Primary";
            vm.SelectedConnFolderOption = vm.AssignableFolders.First(f => f.DisplayText.Contains("DB 클러스터", StringComparison.Ordinal));
            vm.SelectSecurityPreset("Isolated");
            Assert.False(vm.ConnAllowClipboard);
            vm.NewConnIsPinned = true;
            await vm.SaveNewConnectionAsync();

            Assert.Equal("Prod-DB-Primary", vm.DirectConnections[0].Name);
            Assert.Equal(SecurityPreset.Isolated, vm.DirectConnections[0].SecurityPolicy.Preset);
            Assert.False(vm.DirectConnections[0].SecurityPolicy.AllowClipboard);
            Assert.True(vm.DirectConnections[0].IsPinned);
            Assert.Single(vm.QuickLaunchConnections);
            corpRoot = Assert.Single(vm.FolderGroups, f => f.Name == "회사 서버");
            Assert.Single(corpRoot.SubFolders[0].Items);

            // 4. Deleting parent folder promotes subfolder to root; deleting subfolder moves connection to ungrouped
            await vm.DeleteFolderAsync(corpRoot);
            Assert.DoesNotContain(vm.FolderGroups, f => f.Name == "회사 서버");
            var promotedSub = Assert.Single(vm.FolderGroups, f => f.Name == "DB 클러스터");
            Assert.Single(promotedSub.Items);

            await vm.DeleteFolderAsync(promotedSub);
            Assert.Single(vm.DirectConnections);
            Assert.Single(vm.UngroupedConnections);

            // 5. Theme & Terminal Blink Cursor persistence
            vm.SetThemePreference("Light");
            Assert.Equal(AppThemePreference.Light, vm.ThemePreference);
            Assert.Equal(AppThemePreference.Light, observedTheme);

            vm.BlinkTerminalCursor = true;
            Assert.True(VtTerminalCanvas.GlobalBlinkCursor);
            vm.BlinkTerminalCursor = false;
            Assert.False(VtTerminalCanvas.GlobalBlinkCursor);

            // 6. Pinned SSH KnownHosts listing & removal in Settings
            knownHosts.PinHostKey("10.20.30.40", 2222, "ssh-ed25519", "SHA256:testfingerprint12345");
            vm.RefreshKnownHosts();
            Assert.Single(vm.KnownHostItems);
            vm.RemoveKnownHost(vm.KnownHostItems[0]);
            Assert.Empty(vm.KnownHostItems);
            Assert.True(vm.HasNoKnownHosts);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AndroidCjkFontAndThemeWiring_AreEmbeddedAndConfiguredProperly()
    {
        var repoRoot = FindRepoRoot();
        var fontPath = Path.Combine(repoRoot, "src", "VDesk.App.Android", "Assets", "Fonts", "NotoSansCJKkr-Regular.otf");
        var oflPath = Path.Combine(repoRoot, "src", "VDesk.App.Android", "Assets", "Fonts", "OFL.txt");
        var mainActPath = Path.Combine(repoRoot, "src", "VDesk.App.Android", "MainActivity.cs");
        var androidAppCsPath = Path.Combine(repoRoot, "src", "VDesk.App.Android", "AndroidApp.axaml.cs");
        var themeXamlPath = Path.Combine(repoRoot, "src", "VDesk.UI.Shared", "Themes", "VDeskTheme.axaml");

        Assert.True(File.Exists(fontPath), "NotoSansCJKkr-Regular.otf must exist in VDesk.App.Android/Assets/Fonts.");
        Assert.True(File.Exists(oflPath), "SIL OFL 1.1 license must accompany the embedded Noto Sans CJK font.");

        var info = new FileInfo(fontPath);
        Assert.True(info.Length > 10_000_000, "Embedded Pan-CJK OpenType font appears truncated.");

        // Verify valid CFF OpenType ('OTTO') magic header
        Span<byte> header = stackalloc byte[4];
        using (var fs = File.OpenRead(fontPath))
        {
            Assert.Equal(4, fs.Read(header));
        }
        Assert.Equal("OTTO", Encoding.ASCII.GetString(header));

        // Verify Avalonia composite FontFamily parses embedded CJK URI cleanly
        var parsed = Avalonia.Media.FontFamily.Parse("fonts:Inter#Inter, fonts:NotoCjk#Noto Sans CJK KR");
        Assert.Contains("Noto Sans CJK KR", parsed.FamilyNames);

        Assert.Contains("avares://Kekodek.Android/Assets/Fonts", File.ReadAllText(mainActPath), StringComparison.Ordinal);
        Assert.Contains("ContentControlThemeFontFamily", File.ReadAllText(androidAppCsPath), StringComparison.Ordinal);
        Assert.Contains("fonts:NotoCjk#Noto Sans CJK KR", File.ReadAllText(themeXamlPath), StringComparison.Ordinal);
    }

    [Fact]
    public void GitHubWorkflows_ComplyWithSec440Policy51And54()
    {
        var repoRoot = FindRepoRoot();
        var wfDir = Path.Combine(repoRoot, ".github", "workflows");
        var files = Directory.GetFiles(wfDir, "*.yml");
        Assert.NotEmpty(files);

        var usesRegex = new Regex(@"^\s*-?\s*uses:\s*([^\s#]+)(.*)$", RegexOptions.Compiled);
        var sha40Regex = new Regex(@"@[0-9a-f]{40}$", RegexOptions.Compiled);
        var patchCommentRegex = new Regex(@"#\s*v\d+\.\d+\.\d+", RegexOptions.Compiled);

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var lines = File.ReadAllLines(file);

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith('#')) continue;

                // POLICY [5.4]: Never use pull_request_target trigger
                Assert.DoesNotContain("pull_request_target:", trimmed, StringComparison.Ordinal);

                // Pinned runner images (no ubuntu-latest / windows-latest)
                if (trimmed.StartsWith("runs-on:", StringComparison.Ordinal))
                {
                    var codeOnly = line.Split('#')[0];
                    Assert.DoesNotContain("-latest", codeOnly, StringComparison.Ordinal);
                }

                // POLICY [5.1]: 40-char commit SHA + # vX.Y.Z comment on all external actions
                var m = usesRegex.Match(line);
                if (m.Success)
                {
                    var target = m.Groups[1].Value;
                    var trailing = m.Groups[2].Value;
                    if (target.StartsWith("./", StringComparison.Ordinal) ||
                        target.StartsWith("docker://", StringComparison.Ordinal) ||
                        target.StartsWith("sdin99/", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    Assert.True(
                        sha40Regex.IsMatch(target),
                        $"[POLICY 5.1] {name}:{i + 1} uses '{target}' must be pinned to a 40-char commit SHA.");
                    Assert.True(
                        patchCommentRegex.IsMatch(trailing),
                        $"[POLICY 5.1] {name}:{i + 1} uses '{target}' must include a '# vX.Y.Z' patch version comment.");
                }
            }
        }
    }

    [Fact]
    public void ProductionSource_NeverUsesUnguardedOutboundCleartextHttpInMobileOrEngines()
    {
        var repoRoot = FindRepoRoot();
        var mobileAndProxmoxDirs = new[]
        {
            Path.Combine(repoRoot, "src", "VDesk.UI.Mobile"),
            Path.Combine(repoRoot, "src", "VDesk.App.Android"),
            Path.Combine(repoRoot, "src", "VDesk.Engines.Proxmox")
        };

        foreach (var dir in mobileAndProxmoxDirs)
        {
            foreach (var csFile in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                if (csFile.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var fileName = Path.GetFileName(csFile);
                if (string.Equals(fileName, "TailscaleDeckClient.cs", StringComparison.Ordinal))
                {
                    // TailscaleDeckClient is the single audited gate enforcing CGNAT (100.64.0.0/10, fd7a:115c:a1e0::/48) & loopback.
                    continue;
                }

                var lines = File.ReadAllLines(csFile);
                for (var i = 0; i < lines.Length; i++)
                {
                    var code = lines[i].Split("//")[0];
                    Assert.DoesNotContain("\"http://", code, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "VDesk.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate VDesk.sln root.");
    }

    private sealed class LoopbackEchoPtyBridge(Action<int, int> onResize) : IRemoteTerminalBridge
    {
        private readonly Channel<byte[]> _echo = Channel.CreateUnbounded<byte[]>();

        public Task WriteInputAsync(ReadOnlyMemory<byte> utf8Bytes, CancellationToken ct)
        {
            var prefixed = Encoding.UTF8.GetBytes("ECHO:" + Encoding.UTF8.GetString(utf8Bytes.Span));
            _echo.Writer.TryWrite(prefixed);
            return Task.CompletedTask;
        }

        public async Task<int> ReadOutputAsync(Memory<byte> buffer, CancellationToken ct)
        {
            var next = await _echo.Reader.ReadAsync(ct);
            next.CopyTo(buffer);
            return next.Length;
        }

        public void Resize(int cols, int rows) => onResize(cols, rows);

        public ValueTask DisposeAsync()
        {
            _echo.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class InMemoryTestVault : IVaultService
    {
        private readonly Dictionary<string, string> _secrets = new(StringComparer.Ordinal);
        private string? _master;

        public bool HasMasterPassword => _master is not null;
        public bool IsLocked { get; private set; }

        public Task SetSecretAsync(string credentialId, string secret, CancellationToken ct = default)
        {
            if (IsLocked) throw new VaultLockedException();
            _secrets[SecurityValidator.ValidateCredentialId(credentialId)] = secret;
            return Task.CompletedTask;
        }

        public Task<string?> GetSecretAsync(string credentialId, CancellationToken ct = default)
        {
            if (IsLocked) throw new VaultLockedException();
            return Task.FromResult(_secrets.GetValueOrDefault(SecurityValidator.ValidateCredentialId(credentialId)));
        }

        public Task DeleteSecretAsync(string credentialId, CancellationToken ct = default)
        {
            _secrets.Remove(SecurityValidator.ValidateCredentialId(credentialId));
            return Task.CompletedTask;
        }

        public Task EnableMasterPasswordAsync(string masterPassword, CancellationToken ct = default)
        {
            _master = masterPassword;
            IsLocked = false;
            return Task.CompletedTask;
        }

        public Task DisableMasterPasswordAsync(string currentMasterPassword, CancellationToken ct = default)
        {
            _master = null;
            IsLocked = false;
            return Task.CompletedTask;
        }

        public Task<bool> UnlockAsync(string masterPassword, CancellationToken ct = default)
        {
            if (_master == masterPassword)
            {
                IsLocked = false;
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }

        public void Lock()
        {
            if (_master is not null) IsLocked = true;
        }

        public void Dispose() => _secrets.Clear();
    }
}
