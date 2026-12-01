using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VDesk.Application.Abstractions;
using VDesk.Application.Localization;
using VDesk.Application.Workspace;
using VDesk.Domain;
using VDesk.Engines.Proxmox;
using VDesk.Transports.Ssh;
using VDesk.UI.Mobile.Remote;
using VDesk.UI.Mobile.Views;
using VDesk.UI.Shared.Abstractions;
using VDesk.UI.Shared.Remote;

namespace VDesk.UI.Mobile.ViewModels;

public sealed partial class MobileSessionItem : ObservableObject, IDisposable
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public required string Title { get; init; }
    public required string Subtitle { get; init; }
    public required ISessionControlHandle Handle { get; init; }

    public void Dispose() => Handle.Dispose();
}

public sealed partial class MobileShellViewModel : ObservableObject, IDisposable
{
    private const string SavedDeckEndpointCredId = "mobile_saved_deck_endpoint";

    private readonly WorkspaceRepository _repo;
    private readonly IVaultService _vault;
    private readonly KnownHostsStore _knownHosts;
    private readonly TailscaleDeckClient _deckClient;

    private WorkspaceDocument _doc = WorkspaceRepository.CreateDefaultDocument();
    private readonly List<ConnectionNode> _allConnections = [];
    private bool _disposed;

    public LocalizationService Loc { get; }

    public ObservableCollection<RemoteNodeSummaryDto> DeckNodes { get; } = [];
    public ObservableCollection<ConnectionNode> DirectConnections { get; } = [];
    public ObservableCollection<ComputeResource> ProxmoxResources { get; } = [];
    public ObservableCollection<MobileSessionItem> OpenSessions { get; } = [];
    public ObservableCollection<CredentialMetadata> Credentials { get; } = [];

    public IReadOnlyList<string> TransportOptions { get; } = ["SSH", "SFTP", "FTPS", "VNC"];
    public IReadOnlyList<string> CredentialKindOptions { get; } = ["Password", "SSH Private Key (PEM)", "API Token"];
    public IReadOnlyList<string> LanguageCodes { get; } = ["auto", "ko", "en", "ja", "zh"];

    [ObservableProperty] private int _activeTabIndex = 1;
    [ObservableProperty] private string _statusMessage = "Kekodek Ready";
    [ObservableProperty] private string _searchQuery = string.Empty;

    // Tab 0: Tailscale Companion Deck
    [ObservableProperty] private string _deckEndpoint = string.Empty;
    [ObservableProperty] private string _deckPin = string.Empty;
    [ObservableProperty] private bool _isDeckConnected;
    [ObservableProperty] private string _deckHostName = "-";
    [ObservableProperty] private string _deckCpuSummary = "-";
    [ObservableProperty] private string _deckRamSummary = "-";

    // Tab 1: Direct Connections + New Connection Modal
    [ObservableProperty] private bool _isNewConnModalOpen;
    [ObservableProperty] private string _newConnName = string.Empty;
    [ObservableProperty] private int _newConnTransportIndex;
    [ObservableProperty] private string _newConnHost = string.Empty;
    [ObservableProperty] private string _newConnPort = "22";
    [ObservableProperty] private string _newConnUsername = "root";
    [ObservableProperty] private CredentialMetadata? _selectedVaultCred;

    // Proxmox Cluster Onboarding
    [ObservableProperty] private string _newPveName = string.Empty;
    [ObservableProperty] private string _newPveUrl = string.Empty;
    [ObservableProperty] private string _newPveTokenId = string.Empty;
    [ObservableProperty] private string _newPveTokenSecret = string.Empty;

    // Tab 2: Active Sessions
    [ObservableProperty] private MobileSessionItem? _activeSession;

    // Tab 3: Vault & Settings
    [ObservableProperty] private bool _isVaultLocked;
    [ObservableProperty] private bool _hasMasterPassword;
    [ObservableProperty] private string _masterPasswordInput = string.Empty;
    [ObservableProperty] private string _newCredLabel = string.Empty;
    [ObservableProperty] private int _newCredKindIndex;
    [ObservableProperty] private string _newCredUsername = string.Empty;
    [ObservableProperty] private string _newCredSecret = string.Empty;
    [ObservableProperty] private int _selectedLanguageIndex;

    public bool IsTabDeck => ActiveTabIndex == 0;
    public bool IsTabDirect => ActiveTabIndex == 1;
    public bool IsTabSessions => ActiveTabIndex == 2;
    public bool IsTabVault => ActiveTabIndex == 3;
    public bool HasActiveSession => ActiveSession is not null;
    public bool HasNoSessions => OpenSessions.Count == 0;
    public bool HasNoConnections => DirectConnections.Count == 0;

    // Localized Computed Labels (auto-refreshed on language switch)
    public string LblTabDeck => Loc["Mobile.TabDeck"];
    public string LblTabConnections => Loc["Mobile.TabConnections"];
    public string LblTabSessions => $"{Loc["Mobile.TabSessions"]} ({OpenSessions.Count})";
    public string LblTabVault => Loc["Mobile.TabVault"];
    public string LblDeckTitle => Loc["Mobile.DeckTitle"];
    public string LblDeckSubtitle => Loc["Mobile.DeckSubtitle"];
    public string LblDeckHostHint => Loc["Mobile.DeckHostHint"];
    public string LblDeckPinHint => Loc["Mobile.DeckPinHint"];
    public string LblDeckConnect => Loc["Mobile.DeckConnect"];
    public string LblDeckDisconnect => Loc["Mobile.DeckDisconnect"];
    public string LblDeckHostShell => Loc["Mobile.DeckHostShell"];
    public string LblDirectTitle => Loc["Mobile.DirectTitle"];
    public string LblDirectSubtitle => Loc["Mobile.DirectSubtitle"];
    public string LblNewConnection => "+ " + Loc["App.NewConnection"];
    public string LblSearchHint => Loc["App.SearchPlaceholder"];
    public string LblEmptyConnections => Loc["Mobile.EmptyConnections"];
    public string LblEmptySessions => Loc["Mobile.EmptySessions"];
    public string LblVaultTitle => Loc["Vault.Title"];
    public string LblMasterLock => Loc["Vault.MasterLock"];
    public string LblMasterHint => Loc["Vault.MasterPlaceholder"];
    public string LblEnableOrUnlock => Loc["Vault.EnableOrUnlock"];
    public string LblLockNow => Loc["Vault.LockNow"];
    public string LblLanguageSection => Loc["Mobile.LanguageSection"];
    public string LblSave => Loc["Action.Save"];
    public string LblCancel => Loc["Action.Cancel"];
    public string LblRefresh => Loc["Action.Refresh"];
    public string LblCloseSession => Loc["Mobile.CloseSession"];

    public MobileShellViewModel(
        WorkspaceRepository repo,
        IVaultService vault,
        KnownHostsStore? knownHosts = null,
        LocalizationService? loc = null,
        TailscaleDeckClient? deckClient = null)
    {
        _repo = repo;
        _vault = vault;
        _knownHosts = knownHosts ?? new KnownHostsStore();
        Loc = loc ?? new LocalizationService("auto");
        Loc.MakeProcessDefault();
        _deckClient = deckClient ?? new TailscaleDeckClient();
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        _doc = await _repo.LoadAsync(ct);
        if (!string.Equals(_doc.Language, "auto", StringComparison.OrdinalIgnoreCase) || Loc.IsAutoMode)
        {
            Loc.SetLanguage(_doc.Language);
        }

        var langIdx = -1;
        for (var i = 0; i < LanguageCodes.Count; i++)
        {
            if (string.Equals(LanguageCodes[i], _doc.Language, StringComparison.OrdinalIgnoreCase))
            {
                langIdx = i;
                break;
            }
        }
        SelectedLanguageIndex = langIdx >= 0 ? langIdx : 0;

        _allConnections.Clear();
        _allConnections.AddRange(_doc.Connections.Where(c =>
            c.Transport is TransportKind.Ssh or TransportKind.Sftp or TransportKind.Ftp or TransportKind.Vnc));

        Credentials.Clear();
        foreach (var c in _doc.Credentials) Credentials.Add(c);

        RefreshVaultLockState();
        ApplyConnectionFilter();

        if (!IsVaultLocked)
        {
            try
            {
                var savedEp = await _vault.GetSecretAsync(SavedDeckEndpointCredId, ct);
                if (!string.IsNullOrWhiteSpace(savedEp))
                {
                    DeckEndpoint = savedEp;
                }
            }
            catch { }

            await RefreshProxmoxAsync();
        }

        RaiseLocalizedProperties();
    }

    partial void OnActiveTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsTabDeck));
        OnPropertyChanged(nameof(IsTabDirect));
        OnPropertyChanged(nameof(IsTabSessions));
        OnPropertyChanged(nameof(IsTabVault));
    }

    partial void OnActiveSessionChanged(MobileSessionItem? value)
    {
        OnPropertyChanged(nameof(HasActiveSession));
    }

    partial void OnSearchQueryChanged(string value) => ApplyConnectionFilter();

    partial void OnNewConnTransportIndexChanged(int value)
    {
        NewConnPort = value switch
        {
            0 => "22",   // SSH
            1 => "22",   // SFTP
            2 => "990",  // FTPS
            3 => "5900", // VNC
            _ => "22"
        };
    }

    partial void OnSelectedLanguageIndexChanged(int value)
    {
        if (value < 0 || value >= LanguageCodes.Count) return;
        var code = LanguageCodes[value];
        if (string.Equals(_doc.Language, code, StringComparison.OrdinalIgnoreCase)) return;

        _doc.Language = code;
        Loc.SetLanguage(code);
        RaiseLocalizedProperties();
        _ = _repo.SaveAsync(_doc);
    }

    [RelayCommand]
    public void SwitchTab(string indexStr)
    {
        if (int.TryParse(indexStr, out var idx) && idx is >= 0 and <= 3)
        {
            ActiveTabIndex = idx;
        }
    }

    /// <summary>
    /// Handles Android hardware/gesture back navigation cleanly before exiting the Activity.
    /// </summary>
    public bool TryHandleBackNavigation()
    {
        if (IsNewConnModalOpen)
        {
            IsNewConnModalOpen = false;
            return true;
        }

        if (ActiveTabIndex != 1)
        {
            ActiveTabIndex = 1;
            return true;
        }

        return false;
    }

    // ── Mode 1: Tailscale Desktop Companion Deck ───────────────────────────

    [RelayCommand]
    public async Task ConnectDeckAsync()
    {
        try
        {
            await _deckClient.AuthenticateAsync(DeckEndpoint, DeckPin);
            DeckPin = string.Empty; // Wipe entered PIN from UI box immediately
            IsDeckConnected = true;

            if (!IsVaultLocked && !string.IsNullOrWhiteSpace(DeckEndpoint))
            {
                try { await _vault.SetSecretAsync(SavedDeckEndpointCredId, DeckEndpoint.Trim()); } catch { }
            }

            await RefreshDeckStateAsync();
            StatusMessage = string.Format(System.Globalization.CultureInfo.InvariantCulture, Loc["Mobile.DeckConnectedFmt"], DeckHostName);
        }
        catch (Exception ex)
        {
            IsDeckConnected = false;
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    public async Task RefreshDeckStateAsync()
    {
        if (!_deckClient.IsAuthenticated) return;
        try
        {
            var state = await _deckClient.GetStateAsync();
            DeckHostName = state.HostName;
            DeckCpuSummary = state.CpuSummary;
            DeckRamSummary = state.RamSummary;

            DeckNodes.Clear();
            foreach (var n in state.Nodes)
            {
                DeckNodes.Add(n);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    public async Task DisconnectDeckAsync()
    {
        await _deckClient.DisconnectAsync();
        IsDeckConnected = false;
        DeckNodes.Clear();
        DeckHostName = "-";
        DeckCpuSummary = "-";
        DeckRamSummary = "-";
        StatusMessage = "Deck Disconnected";
    }

    [RelayCommand]
    public void OpenDeckHostShell()
    {
        if (!_deckClient.IsAuthenticated) return;
        var handle = new DeckTerminalSessionView(_deckClient, "__host_ps__", msg => StatusMessage = msg);
        RegisterAndActivateSession(new MobileSessionItem
        {
            Title = $"{DeckHostName} · PS",
            Subtitle = "Tailscale Deck PTY",
            Handle = handle
        });
    }

    [RelayCommand]
    public void OpenDeckNodeTerminal(RemoteNodeSummaryDto? node)
    {
        if (node is null || !_deckClient.IsAuthenticated) return;
        var handle = new DeckTerminalSessionView(_deckClient, node.Id, msg => StatusMessage = msg);
        RegisterAndActivateSession(new MobileSessionItem
        {
            Title = node.Name,
            Subtitle = $"Deck · {node.Protocol}",
            Handle = handle
        });
    }

    [RelayCommand]
    public void OpenDeckNodeScreen(RemoteNodeSummaryDto? node)
    {
        if (node is null || !_deckClient.IsAuthenticated) return;
        var handle = new DeckScreenSessionView(_deckClient, node.Id, msg => StatusMessage = msg);
        RegisterAndActivateSession(new MobileSessionItem
        {
            Title = $"{node.Name} (Screen)",
            Subtitle = $"Deck Live · {node.Protocol}",
            Handle = handle
        });
    }

    [RelayCommand]
    public async Task DeckStartNodeAsync(RemoteNodeSummaryDto? node)
    {
        if (node is null) return;
        await RunDeckPowerAsync(node.Id, "start");
    }

    [RelayCommand]
    public async Task DeckShutdownNodeAsync(RemoteNodeSummaryDto? node)
    {
        if (node is null) return;
        await RunDeckPowerAsync(node.Id, "shutdown");
    }

    private async Task RunDeckPowerAsync(string nodeId, string action)
    {
        try
        {
            StatusMessage = await _deckClient.ExecutePowerActionAsync(nodeId, action);
            await RefreshDeckStateAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    // ── Mode 2: Standalone Direct Connections & Proxmox ────────────────────

    [RelayCommand]
    public void OpenNewConnectionModal()
    {
        NewConnName = string.Empty;
        NewConnHost = string.Empty;
        NewConnTransportIndex = 0;
        NewConnPort = "22";
        NewConnUsername = "root";
        SelectedVaultCred = null;
        IsNewConnModalOpen = true;
    }

    [RelayCommand]
    public void CancelNewConnectionModal() => IsNewConnModalOpen = false;

    [RelayCommand]
    public async Task SaveNewConnectionAsync()
    {
        try
        {
            var host = SecurityValidator.ValidateHostOrAddress(NewConnHost, nameof(NewConnHost));
            var port = int.TryParse(NewConnPort, out var p) ? SecurityValidator.ValidatePort(p) : 22;
            var transport = NewConnTransportIndex switch
            {
                0 => TransportKind.Ssh,
                1 => TransportKind.Sftp,
                2 => TransportKind.Ftp,
                3 => TransportKind.Vnc,
                _ => TransportKind.Ssh
            };

            var name = string.IsNullOrWhiteSpace(NewConnName) ? $"{transport.ToString().ToUpperInvariant()} {host}" : NewConnName.Trim();
            var user = string.IsNullOrWhiteSpace(NewConnUsername) ? SelectedVaultCred?.Username : NewConnUsername.Trim();

            var node = new ConnectionNode
            {
                Name = name,
                Transport = transport,
                Host = host,
                Port = port,
                Username = user,
                CredentialId = SelectedVaultCred?.Id,
                SecurityPolicy = SessionSecurityPolicy.FromPreset(SecurityPreset.Standard)
            };

            _doc.Connections.Add(node);
            _allConnections.Add(node);
            await _repo.SaveAsync(_doc);

            IsNewConnModalOpen = false;
            ApplyConnectionFilter();
            StatusMessage = $"Saved: {node.Name}";
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    public async Task DeleteConnectionAsync(ConnectionNode? node)
    {
        if (node is null) return;
        _doc.Connections.RemoveAll(c => c.Id == node.Id);
        _allConnections.RemoveAll(c => c.Id == node.Id);
        await _repo.SaveAsync(_doc);
        ApplyConnectionFilter();
    }

    [RelayCommand]
    public async Task ConnectDirectNodeAsync(ConnectionNode? node)
    {
        if (node is null) return;

        string? secret = null;
        if (!string.IsNullOrWhiteSpace(node.CredentialId) && !IsVaultLocked)
        {
            try
            {
                secret = await _vault.GetSecretAsync(node.CredentialId);
            }
            catch (Exception ex)
            {
                StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
            }
        }

        ISessionControlHandle handle = node.Transport switch
        {
            TransportKind.Sftp or TransportKind.Ftp =>
                new MobileFileExplorerView(node, secret, _knownHosts, msg => StatusMessage = msg),
            TransportKind.Vnc =>
                new MobileVncSessionHost(node, secret, msg => StatusMessage = msg),
            _ =>
                new MobileSshSessionHost(node, secret, _knownHosts, msg => StatusMessage = msg)
        };

        RegisterAndActivateSession(new MobileSessionItem
        {
            Title = node.Name,
            Subtitle = $"{node.Transport.ToString().ToUpperInvariant()} · {node.Host}:{node.Port}",
            Handle = handle
        });
    }

    [RelayCommand]
    public async Task AddProxmoxClusterAsync()
    {
        if (IsVaultLocked)
        {
            StatusMessage = "Unlock Vault before adding a Proxmox cluster.";
            return;
        }

        try
        {
            var pinSha256 = await ProxmoxRuntimeEngine.ProbeAndCaptureTlsPinAsync(
                NewPveUrl,
                NewPveTokenId,
                NewPveTokenSecret);

            var credId = $"pve_{Guid.NewGuid():N}";
            await _vault.SetSecretAsync(credId, NewPveTokenSecret);
            NewPveTokenSecret = string.Empty;

            var cfg = new ProxmoxClusterConfig
            {
                Name = string.IsNullOrWhiteSpace(NewPveName) ? "Proxmox" : NewPveName.Trim(),
                BaseUrl = NewPveUrl.Trim(),
                TokenId = NewPveTokenId.Trim(),
                VaultCredentialId = credId,
                PinnedTlsCertSha256 = pinSha256
            };

            _doc.ProxmoxClusters.Add(cfg);
            await _repo.SaveAsync(_doc);
            await RefreshProxmoxAsync();
            StatusMessage = $"Proxmox pinned ({pinSha256[..12]}...)";
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    public async Task RefreshProxmoxAsync()
    {
        if (IsVaultLocked) return;
        ProxmoxResources.Clear();
        foreach (var cfg in _doc.ProxmoxClusters)
        {
            try
            {
                var engine = new ProxmoxRuntimeEngine(cfg, _vault);
                var list = await engine.ListResourcesAsync();
                foreach (var r in list) ProxmoxResources.Add(r);
            }
            catch (Exception ex)
            {
                StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
            }
        }
    }

    [RelayCommand]
    public async Task StartProxmoxResourceAsync(ComputeResource? res)
    {
        if (res is null) return;
        await RunProxmoxPowerAsync(res, (eng, id) => eng.StartAsync(id));
    }

    [RelayCommand]
    public async Task ShutdownProxmoxResourceAsync(ComputeResource? res)
    {
        if (res is null) return;
        await RunProxmoxPowerAsync(res, (eng, id) => eng.ShutdownAsync(id));
    }

    private async Task RunProxmoxPowerAsync(ComputeResource res, Func<ProxmoxRuntimeEngine, string, Task> op)
    {
        var cfg = _doc.ProxmoxClusters.FirstOrDefault(c => $"proxmox:{c.Id}" == res.EngineId);
        if (cfg is null) return;
        try
        {
            var eng = new ProxmoxRuntimeEngine(cfg, _vault);
            await op(eng, res.ResourceId);
            await RefreshProxmoxAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    // ── Tab 2: Session Management ──────────────────────────────────────────

    private void RegisterAndActivateSession(MobileSessionItem item)
    {
        item.Handle.ExitedCleanly += () => CloseSession(item);
        OpenSessions.Add(item);
        ActiveSession = item;
        ActiveTabIndex = 2;
        OnPropertyChanged(nameof(HasNoSessions));
        OnPropertyChanged(nameof(LblTabSessions));
    }

    [RelayCommand]
    public void SelectSession(MobileSessionItem? item)
    {
        if (item is not null) ActiveSession = item;
    }

    [RelayCommand]
    public void CloseActiveSession()
    {
        if (ActiveSession is not null)
        {
            CloseSession(ActiveSession);
        }
    }

    public void CloseSession(MobileSessionItem item)
    {
        var idx = OpenSessions.IndexOf(item);
        if (idx < 0) return;

        OpenSessions.RemoveAt(idx);
        item.Dispose();

        if (ReferenceEquals(ActiveSession, item))
        {
            ActiveSession = OpenSessions.Count > 0
                ? OpenSessions[Math.Clamp(idx - 1, 0, OpenSessions.Count - 1)]
                : null;
        }

        OnPropertyChanged(nameof(HasNoSessions));
        OnPropertyChanged(nameof(LblTabSessions));
    }

    // ── Tab 3: Vault & Master Password ─────────────────────────────────────

    [RelayCommand]
    public async Task AddVaultCredentialAsync()
    {
        if (IsVaultLocked)
        {
            StatusMessage = "Vault is locked.";
            return;
        }
        if (string.IsNullOrWhiteSpace(NewCredLabel) || string.IsNullOrEmpty(NewCredSecret))
        {
            return;
        }

        try
        {
            var kind = NewCredKindIndex switch
            {
                1 => CredentialKind.SshPrivateKey,
                2 => CredentialKind.ApiToken,
                _ => CredentialKind.Password
            };

            var meta = new CredentialMetadata
            {
                Name = NewCredLabel.Trim(),
                Kind = kind,
                Username = string.IsNullOrWhiteSpace(NewCredUsername) ? null : NewCredUsername.Trim()
            };

            await _vault.SetSecretAsync(meta.Id, NewCredSecret);
            NewCredSecret = string.Empty;
            NewCredLabel = string.Empty;
            NewCredUsername = string.Empty;

            _doc.Credentials.Add(meta);
            Credentials.Add(meta);
            await _repo.SaveAsync(_doc);
            StatusMessage = $"Vault saved: {meta.Name}";
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    public async Task DeleteVaultCredentialAsync(CredentialMetadata? meta)
    {
        if (meta is null) return;
        try
        {
            await _vault.DeleteSecretAsync(meta.Id);
            _doc.Credentials.RemoveAll(c => c.Id == meta.Id);
            Credentials.Remove(meta);
            await _repo.SaveAsync(_doc);
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    public async Task EnableOrUnlockMasterAsync()
    {
        if (string.IsNullOrEmpty(MasterPasswordInput)) return;
        try
        {
            var pwd = MasterPasswordInput;
            MasterPasswordInput = string.Empty;

            if (_vault.HasMasterPassword)
            {
                var ok = await _vault.UnlockAsync(pwd);
                StatusMessage = ok ? "Vault Unlocked" : "Invalid Master Password";
            }
            else
            {
                await _vault.EnableMasterPasswordAsync(pwd);
                StatusMessage = "Master Password Enabled";
            }
            RefreshVaultLockState();
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    public void LockVaultNow()
    {
        _vault.Lock();
        RefreshVaultLockState();
        StatusMessage = "Vault Locked";
    }

    private void RefreshVaultLockState()
    {
        HasMasterPassword = _vault.HasMasterPassword;
        IsVaultLocked = _vault.IsLocked;
    }

    private void ApplyConnectionFilter()
    {
        var q = SearchQuery.Trim();
        DirectConnections.Clear();
        foreach (var c in _allConnections)
        {
            if (string.IsNullOrEmpty(q) ||
                c.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Host.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Transport.ToString().Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                DirectConnections.Add(c);
            }
        }
        OnPropertyChanged(nameof(HasNoConnections));
    }

    private void RaiseLocalizedProperties()
    {
        OnPropertyChanged(nameof(LblTabDeck));
        OnPropertyChanged(nameof(LblTabConnections));
        OnPropertyChanged(nameof(LblTabSessions));
        OnPropertyChanged(nameof(LblTabVault));
        OnPropertyChanged(nameof(LblDeckTitle));
        OnPropertyChanged(nameof(LblDeckSubtitle));
        OnPropertyChanged(nameof(LblDeckHostHint));
        OnPropertyChanged(nameof(LblDeckPinHint));
        OnPropertyChanged(nameof(LblDeckConnect));
        OnPropertyChanged(nameof(LblDeckDisconnect));
        OnPropertyChanged(nameof(LblDeckHostShell));
        OnPropertyChanged(nameof(LblDirectTitle));
        OnPropertyChanged(nameof(LblDirectSubtitle));
        OnPropertyChanged(nameof(LblNewConnection));
        OnPropertyChanged(nameof(LblSearchHint));
        OnPropertyChanged(nameof(LblEmptyConnections));
        OnPropertyChanged(nameof(LblEmptySessions));
        OnPropertyChanged(nameof(LblVaultTitle));
        OnPropertyChanged(nameof(LblMasterLock));
        OnPropertyChanged(nameof(LblMasterHint));
        OnPropertyChanged(nameof(LblEnableOrUnlock));
        OnPropertyChanged(nameof(LblLockNow));
        OnPropertyChanged(nameof(LblLanguageSection));
        OnPropertyChanged(nameof(LblSave));
        OnPropertyChanged(nameof(LblCancel));
        OnPropertyChanged(nameof(LblRefresh));
        OnPropertyChanged(nameof(LblCloseSession));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var s in OpenSessions) s.Dispose();
        OpenSessions.Clear();
        _deckClient.Dispose();
    }
}
