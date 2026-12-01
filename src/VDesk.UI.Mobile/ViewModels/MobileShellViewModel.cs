using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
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
using VDesk.UI.Shared.Themes;

namespace VDesk.UI.Mobile.ViewModels;

public sealed partial class MobileDeckFolderViewModel : ObservableObject
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public ObservableCollection<RemoteNodeSummaryDto> Items { get; } = [];
    public ObservableCollection<MobileDeckFolderViewModel> SubFolders { get; } = [];

    [ObservableProperty] private bool _isExpanded = true;

    public string ExpandGlyph => IsExpanded ? "▾" : "▸";
    public bool HasItems => Items.Count > 0;
    public bool HasSubFolders => SubFolders.Count > 0;
    public string CountBadge => (Items.Count + SubFolders.Sum(s => s.Items.Count)).ToString(CultureInfo.InvariantCulture);

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ExpandGlyph));

    [RelayCommand]
    public void ToggleExpanded() => IsExpanded = !IsExpanded;
}

public sealed partial class MobileConnItemViewModel : ObservableObject
{
    public ConnectionNode Node { get; }
    private readonly LocalizationService _loc;

    public MobileConnItemViewModel(ConnectionNode node, LocalizationService loc)
    {
        Node = node;
        _loc = loc;
    }

    public string Id => Node.Id;
    public string Name => Node.Name;
    public bool IsPinned => Node.IsPinned;
    public string PinGlyph => Node.IsPinned ? "★" : "☆";
    public bool CanQuickOpenSftp => Node.Transport == TransportKind.Ssh;

    public string ProtocolBadge => Node.Transport switch
    {
        TransportKind.Ftp => "FTPS",
        TransportKind.HyperVConsole => "HV",
        _ => Node.Transport.ToString().ToUpperInvariant()
    };

    public string HostSummary =>
        string.IsNullOrWhiteSpace(Node.Username)
            ? $"{Node.Host}:{Node.Port}"
            : $"{Node.Username}@{Node.Host}:{Node.Port}";

    public string SecurityBadge => Node.SecurityPolicy.Preset switch
    {
        SecurityPreset.Isolated => _loc["Policy.IsolatedShort"],
        SecurityPreset.Work => _loc["Policy.WorkShort"],
        SecurityPreset.Custom => _loc["Policy.CustomShort"],
        _ => _loc["Policy.StandardShort"]
    };

    public string LblConnect => _loc["Action.Connect"];
    public string LblEdit => _loc["Mobile.EditBtn"];
    public string LblOpenSftp => _loc["Mobile.OpenSftpBtn"];
}

public sealed partial class MobileFolderGroupViewModel : ObservableObject
{
    public FolderNode Folder { get; }
    public string DisplayPath { get; }
    public ObservableCollection<MobileConnItemViewModel> Items { get; } = [];
    public ObservableCollection<MobileFolderGroupViewModel> SubFolders { get; } = [];

    [ObservableProperty] private bool _isExpanded;

    public MobileFolderGroupViewModel(FolderNode folder, string displayPath)
    {
        Folder = folder;
        DisplayPath = displayPath;
        _isExpanded = folder.IsExpanded;
    }

    public string Id => Folder.Id;
    public string Name => Folder.Name;
    public bool AllowBatchPowerOff => Folder.AllowBatchPowerOff;
    public string ExpandGlyph => IsExpanded ? "▾" : "▸";
    public bool HasItems => Items.Count > 0;
    public bool HasSubFolders => SubFolders.Count > 0;
    public string CountBadge => (Items.Count + SubFolders.Sum(s => s.Items.Count)).ToString(CultureInfo.InvariantCulture);

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ExpandGlyph));
}

public sealed record MobileFolderChoiceOption(string? FolderId, string DisplayText)
{
    public override string ToString() => DisplayText;
}

public sealed record MobileVaultBindOption(CredentialMetadata? Credential, string DisplayText)
{
    public override string ToString() => DisplayText;
}

public sealed class MobilePveResourceItemViewModel
{
    public ComputeResource Resource { get; }
    private readonly LocalizationService _loc;

    public MobilePveResourceItemViewModel(ComputeResource resource, LocalizationService loc)
    {
        Resource = resource;
        _loc = loc;
    }

    public string Name => Resource.Name;
    public bool IsRunning => Resource.State == ResourceState.Running;
    public bool CanQuickSsh => !string.IsNullOrWhiteSpace(Resource.IpAddress);

    public string StateText => Resource.State switch
    {
        ResourceState.Running => _loc["State.Running"],
        ResourceState.Saved => _loc["State.Saved"],
        ResourceState.Paused => _loc["State.Paused"],
        ResourceState.Starting => _loc["State.Starting"],
        ResourceState.Stopping => _loc["State.Stopping"],
        _ => _loc["State.Off"]
    };

    public string DetailText
    {
        get
        {
            var kind = Resource.Kind == ComputeKind.LxcContainer ? "LXC" : "QEMU";
            var ipPart = string.IsNullOrWhiteSpace(Resource.IpAddress) ? string.Empty : $" · {Resource.IpAddress}";
            return $"{kind} · {Resource.CpuCores} vCPU · {Resource.MemoryAssignedMB} MB{ipPart}";
        }
    }

    public string LblStart => _loc["Action.Start"];
    public string LblShutdown => _loc["Action.Shutdown"];
    public string LblRestart => _loc["Action.Restart"];
    public string LblSaveState => _loc["Action.SaveState"];
    public string LblForceOff => _loc["Action.ForceOff"];
    public string LblSnapshots => _loc["Inspector.Snapshots"];
}

public sealed partial class MobileSessionItem : ObservableObject, IDisposable
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public required string Title { get; init; }
    public required string Subtitle { get; init; }
    public required ISessionControlHandle Handle { get; init; }
    public ConnectionNode? SourceNode { get; init; }
    public string? DeckNodeId { get; init; }
    public bool IsDeckScreen { get; init; }

    [ObservableProperty] private bool _isActive;

    public IBrush PillBackground => IsActive ? ThemePalette.SegActiveCard : ThemePalette.SegTransparent;

    partial void OnIsActiveChanged(bool value) => OnPropertyChanged(nameof(PillBackground));

    public void Dispose() => Handle.Dispose();

    public override string ToString() => Title;
}

public sealed partial class MobileShellViewModel : ObservableObject, IDisposable
{
    private const string SavedDeckEndpointCredId = "mobile_saved_deck_endpoint";

    private readonly WorkspaceRepository _repo;
    private readonly IVaultService _vault;
    private readonly KnownHostsStore _knownHosts;
    private readonly TailscaleDeckClient _deckClient;

    private WorkspaceDocument _doc = WorkspaceRepository.CreateDefaultDocument();
    private RemoteHostStateDto? _lastDeckState;
    private ConnectionNode? _editingConnection;
    private ConnectionNode? _pendingOfferNode;
    private VerifiedInteractiveLogin? _pendingOfferLogin;
    private bool _syncingVaultDropdown;
    private bool _disposed;

    public LocalizationService Loc { get; }

    /// <summary>
    /// Callback wired by the Android / Mobile view to open an OS / SAF file picker and return UTF-8 text + filename.
    /// </summary>
    public Func<string, Task<(string FileName, string Content)?>>? PickTextFileCallback { get; set; }

    /// <summary>
    /// Callback wired by AndroidApp to switch Dark / Light / System ThemeVariant dynamically.
    /// </summary>
    public Action<AppThemePreference>? ThemePreferenceChanged { get; set; }

    // Collections — Tab 0: Tailscale Deck
    public ObservableCollection<MobileDeckFolderViewModel> DeckFolders { get; } = [];
    public ObservableCollection<RemoteNodeSummaryDto> DeckNodes { get; } = [];

    // Collections — Tab 1: Connections, Folders & Proxmox VE
    public ObservableCollection<ConnectionNode> DirectConnections { get; } = [];
    public ObservableCollection<MobileConnItemViewModel> QuickLaunchConnections { get; } = [];
    public ObservableCollection<MobileFolderGroupViewModel> FolderGroups { get; } = [];
    public ObservableCollection<MobileConnItemViewModel> UngroupedConnections { get; } = [];
    public ObservableCollection<MobileFolderChoiceOption> AssignableFolders { get; } = [];
    public ObservableCollection<MobileFolderChoiceOption> RootParentFolders { get; } = [];
    public ObservableCollection<MobileVaultBindOption> VaultBindOptions { get; } = [];
    public ObservableCollection<ProxmoxClusterConfig> ProxmoxClusters { get; } = [];
    public ObservableCollection<ComputeResource> ProxmoxResources { get; } = [];
    public ObservableCollection<MobilePveResourceItemViewModel> ProxmoxResourceItems { get; } = [];
    public ObservableCollection<ResourceSnapshot> ActiveProxmoxSnapshots { get; } = [];

    // Collections — Tab 2: Active Sessions & Split View
    public ObservableCollection<MobileSessionItem> OpenSessions { get; } = [];

    // Collections — Tab 3 & 4: Vault & Known Hosts
    public ObservableCollection<CredentialMetadata> Credentials { get; } = [];
    public ObservableCollection<PinnedHostKey> KnownHostItems { get; } = [];
    public ObservableCollection<string> CredentialKindLabels { get; } = [];

    public IReadOnlyList<string> TransportOptions { get; } = ["SSH", "SFTP", "FTPS", "VNC", "RDP"];
    public IReadOnlyList<string> LanguageCodes { get; } = ["auto", "ko", "en", "ja", "zh"];

    // Shell Navigation (0=Deck, 1=Connections, 2=Sessions, 3=Vault, 4=Settings)
    [ObservableProperty] private int _activeTabIndex = 1;
    [ObservableProperty] private string _statusMessage = "Kekodek";
    [ObservableProperty] private string _searchQuery = string.Empty;

    // Tab 0: Tailscale Companion Deck
    [ObservableProperty] private string _deckEndpoint = string.Empty;
    [ObservableProperty] private string _deckPin = string.Empty;
    [ObservableProperty] private bool _isDeckConnected;
    [ObservableProperty] private bool _deckOnlyRunning;
    [ObservableProperty] private bool _deckHasBatchStopTargets;
    [ObservableProperty] private string _deckHostName = "-";
    [ObservableProperty] private string _deckCpuSummary = "-";
    [ObservableProperty] private string _deckCpuHealth = string.Empty;
    [ObservableProperty] private string _deckRamSummary = "-";
    [ObservableProperty] private string _deckRamHealth = string.Empty;
    [ObservableProperty] private double _deckRamPercent;

    // Tab 1: Connection Create / Edit Inspector Modal
    [ObservableProperty] private bool _isNewConnModalOpen;
    [ObservableProperty] private bool _isEditingExistingConn;
    [ObservableProperty] private string _newConnName = string.Empty;
    [ObservableProperty] private int _newConnTransportIndex;
    [ObservableProperty] private string _newConnHost = string.Empty;
    [ObservableProperty] private string _newConnPort = "22";
    [ObservableProperty] private string _newConnUsername = "root";
    [ObservableProperty] private string _newConnPrivateKeyPath = string.Empty;
    [ObservableProperty] private bool _newConnIsPinned;
    [ObservableProperty] private CredentialMetadata? _selectedVaultCred;
    [ObservableProperty] private MobileVaultBindOption? _selectedVaultBindOption;
    [ObservableProperty] private MobileFolderChoiceOption? _selectedConnFolderOption;
    [ObservableProperty] private SecurityPreset _connSecurityPreset = SecurityPreset.Standard;
    [ObservableProperty] private bool _connAllowClipboard = true;
    [ObservableProperty] private bool _connVerifyIdentity = true;

    // Tab 1: Folder Management Modal
    [ObservableProperty] private bool _isFolderModalOpen;
    [ObservableProperty] private string _newFolderName = string.Empty;
    [ObservableProperty] private bool _newFolderAllowBatchStop;
    [ObservableProperty] private MobileFolderChoiceOption? _selectedParentFolderOption;

    // Tab 1: Proxmox VE Onboarding & Snapshot Modal
    [ObservableProperty] private bool _isPveAddFormOpen;
    [ObservableProperty] private string _newPveName = string.Empty;
    [ObservableProperty] private string _newPveUrl = string.Empty;
    [ObservableProperty] private string _newPveTokenId = string.Empty;
    [ObservableProperty] private string _newPveTokenSecret = string.Empty;
    [ObservableProperty] private bool _isSnapshotModalOpen;
    [ObservableProperty] private ComputeResource? _snapshotTargetResource;
    [ObservableProperty] private string _newSnapshotName = string.Empty;

    // Tab 2: Active Sessions, Multi-Session Split View & Interactive Vault Offer
    [ObservableProperty] private MobileSessionItem? _activeSession;
    [ObservableProperty] private MobileSessionItem? _secondarySession;
    [ObservableProperty] private bool _isSplitViewEnabled;
    [ObservableProperty] private bool _hasPendingVaultOffer;
    [ObservableProperty] private string _pendingVaultOfferText = string.Empty;

    // Tab 3: Vault & Master Password
    [ObservableProperty] private bool _isVaultLocked;
    [ObservableProperty] private bool _hasMasterPassword;
    [ObservableProperty] private string _masterPasswordInput = string.Empty;
    [ObservableProperty] private string _newCredLabel = string.Empty;
    [ObservableProperty] private int _newCredKindIndex;
    [ObservableProperty] private string _newCredUsername = string.Empty;
    [ObservableProperty] private string _newCredSecret = string.Empty;

    // Tab 4: Settings (Theme, Language, Terminal Cursor, Auto-Close, KnownHosts)
    [ObservableProperty] private AppThemePreference _themePreference = AppThemePreference.Dark;
    [ObservableProperty] private int _selectedLanguageIndex;
    [ObservableProperty] private bool _blinkTerminalCursor;
    [ObservableProperty] private bool _autoCloseTabOnCleanExit = true;

    // Tab Visibility & Highlight Computed Properties
    public bool IsTabDeck => ActiveTabIndex == 0;
    public bool IsTabDirect => ActiveTabIndex == 1;
    public bool IsTabSessions => ActiveTabIndex == 2;
    public bool IsTabVault => ActiveTabIndex == 3;
    public bool IsTabSettings => ActiveTabIndex == 4;

    public IBrush Tab0Bg => IsTabDeck ? ThemePalette.SegActiveCard : ThemePalette.SegTransparent;
    public IBrush Tab1Bg => IsTabDirect ? ThemePalette.SegActiveCard : ThemePalette.SegTransparent;
    public IBrush Tab2Bg => IsTabSessions ? ThemePalette.SegActiveCard : ThemePalette.SegTransparent;
    public IBrush Tab3Bg => IsTabVault ? ThemePalette.SegActiveCard : ThemePalette.SegTransparent;
    public IBrush Tab4Bg => IsTabSettings ? ThemePalette.SegActiveCard : ThemePalette.SegTransparent;

    public IBrush ThemeDarkBg => ThemePreference == AppThemePreference.Dark ? ThemePalette.SegActiveCard : ThemePalette.SegTransparent;
    public IBrush ThemeLightBg => ThemePreference == AppThemePreference.Light ? ThemePalette.SegActiveCard : ThemePalette.SegTransparent;
    public IBrush ThemeSystemBg => ThemePreference == AppThemePreference.System ? ThemePalette.SegActiveCard : ThemePalette.SegTransparent;

    public IBrush PolicyIsolatedBg => ConnSecurityPreset == SecurityPreset.Isolated ? ThemePalette.SegActiveCard : ThemePalette.SegTransparent;
    public IBrush PolicyWorkBg => ConnSecurityPreset == SecurityPreset.Work ? ThemePalette.SegActiveCard : ThemePalette.SegTransparent;
    public IBrush PolicyStandardBg => ConnSecurityPreset == SecurityPreset.Standard ? ThemePalette.SegActiveCard : ThemePalette.SegTransparent;
    public IBrush PolicyCustomBg => ConnSecurityPreset == SecurityPreset.Custom ? ThemePalette.SegActiveCard : ThemePalette.SegTransparent;

    public bool HasActiveSession => ActiveSession is not null;
    public bool HasNoSessions => OpenSessions.Count == 0;
    public bool ShowSingleSession => HasActiveSession && (!IsSplitViewEnabled || SecondarySession is null);
    public bool ShowSplitSessions => HasActiveSession && IsSplitViewEnabled && SecondarySession is not null && !ReferenceEquals(ActiveSession, SecondarySession);
    public object? EffectiveSecondaryView => ShowSplitSessions ? SecondarySession?.Handle.View : null;
    public bool HasNoConnections => DirectConnections.Count == 0;
    public bool HasQuickLaunch => QuickLaunchConnections.Count > 0;
    public bool HasFolderGroups => FolderGroups.Count > 0;
    public bool HasUngroupedConnections => UngroupedConnections.Count > 0;
    public bool HasProxmoxClusters => ProxmoxClusters.Count > 0;
    public bool HasNoSnapshots => ActiveProxmoxSnapshots.Count == 0;
    public bool HasNoKnownHosts => KnownHostItems.Count == 0;
    public bool IsConnSshOrSftp => NewConnTransportIndex is 0 or 1;
    public bool IsNewCredPemKind => NewCredKindIndex == 1;

    // ── Localized Labels (Zero Hardcoded English in XAML!) ─────────────────
    public string LblTabDeck => Loc["Mobile.TabDeck"];
    public string LblTabConnections => Loc["Nav.Connections"];
    public string LblTabSessions => $"{Loc["Mobile.TabSessions"]} ({OpenSessions.Count})";
    public string LblTabVault => Loc["Nav.Vault"];
    public string LblTabSettings => Loc["Nav.Settings"];

    public string LblDeckTitle => Loc["Mobile.DeckTitle"];
    public string LblDeckSubtitle => Loc["Mobile.DeckSubtitle"];
    public string LblDeckHostHint => Loc["Mobile.DeckHostHint"];
    public string LblDeckPinHint => Loc["Mobile.DeckPinHint"];
    public string LblDeckConnect => Loc["Mobile.DeckConnect"];
    public string LblDeckDisconnect => Loc["Mobile.DeckDisconnect"];
    public string LblDeckHostShell => Loc["Mobile.DeckHostShell"];
    public string LblDeckOpenTerm => Loc["Mobile.DeckOpenTerm"];
    public string LblDeckOpenScreen => Loc["Mobile.DeckOpenScreen"];
    public string LblBatchStop => Loc["Nav.BatchStop"];
    public string LblRunningOnly => Loc["Nav.RunningOnly"];
    public string LblHostCpu => Loc["Dash.HostCpuLive"];
    public string LblHostRam => Loc["Dash.PhysicalMemory"];

    public string LblStart => Loc["Action.Start"];
    public string LblShutdown => Loc["Action.Shutdown"];
    public string LblRestart => Loc["Action.Restart"];
    public string LblSaveState => Loc["Action.SaveState"];
    public string LblForceOff => Loc["Action.ForceOff"];
    public string LblSave => Loc["Action.Save"];
    public string LblCancel => Loc["Action.Cancel"];
    public string LblDelete => Loc["Action.Delete"];
    public string LblRefresh => Loc["Action.Refresh"];

    public string LblDirectTitle => Loc["Mobile.DirectTitle"];
    public string LblDirectSubtitle => Loc["Mobile.DirectSubtitle"];
    public string LblNewConnection => "+ " + Loc["App.NewConnection"];
    public string LblConnModalTitle => IsEditingExistingConn ? Loc["Mobile.EditConnTitle"] : Loc["App.NewConnection"];
    public string LblSearchHint => Loc["App.SearchPlaceholder"];
    public string LblQuickLaunch => Loc["Dash.QuickLaunch"];
    public string LblUngroupedSection => Loc["Mobile.UngroupedSection"];
    public string LblEmptyConnections => Loc["Mobile.EmptyConnections"];
    public string LblNewFolderBtn => "+ " + Loc["Tree.NewFolderInline"];
    public string LblImportSshConfig => Loc["Ssh.ImportConfig"];
    public string LblFolderModalTitle => Loc["Folder.ModalTitle"];
    public string LblFolderNameHint => Loc["Folder.NewPlaceholder"];
    public string LblParentFolderHint => Loc["Mobile.ParentFolderHint"];
    public string LblFolderBatchCheck => Loc["Folder.LabBatchCheck"];
    public string LblFolderAddBtn => Loc["Folder.AddBtn"];

    public string LblFieldDisplayName => Loc["Field.DisplayName"];
    public string LblFieldFolder => Loc["Field.Folder"];
    public string LblFieldProtocol => Loc["Field.Protocol"];
    public string LblFieldHost => Loc["Field.Host"];
    public string LblFieldPort => Loc["Field.Port"];
    public string LblFieldUsername => Loc["Field.Username"];
    public string LblFieldSshKey => Loc["Field.SshKeyPath"];
    public string LblFieldVault => Loc["Field.VaultCredential"];
    public string LblFieldSecurity => Loc["Inspector.SecuritySection"];
    public string LblConnNameHint => Loc["Modal.ConnNamePlaceholder"];
    public string LblHostHint => Loc["Modal.HostPlaceholder"];
    public string LblPortHint => Loc["Modal.PortPlaceholder"];
    public string LblUserHint => Loc["Modal.UserOptionalPlaceholder"];
    public string LblSshKeyHint => Loc["Ssh.KeyPathPlaceholder"];
    public string LblImportPemBtn => Loc["Vault.ImportPemBtn"];
    public string LblPinCheck => Loc["Tree.PinToggle"];
    public string LblPolicyIsolated => Loc["Policy.IsolatedShort"];
    public string LblPolicyWork => Loc["Policy.WorkShort"];
    public string LblPolicyStandard => Loc["Policy.StandardShort"];
    public string LblPolicyCustom => Loc["Policy.CustomShort"];
    public string LblAllowClipboard => Loc["Policy.AllowClipboard"];
    public string LblVerifyIdentity => Loc["Policy.VerifyIdentity"];

    public string LblPveSection => Loc["Pve.SectionTitle"];
    public string LblPveAliasHint => Loc["Pve.AliasHint"];
    public string LblPveUrlHint => Loc["Pve.UrlHint"];
    public string LblPveTokenIdHint => Loc["Pve.TokenIdHint"];
    public string LblPveTokenSecretHint => Loc["Pve.TokenSecretHint"];
    public string LblPveConnectBtn => Loc["Pve.ConnectAndPinBtn"];
    public string LblSnapshotsTitle => SnapshotTargetResource is null
        ? Loc["Inspector.Snapshots"]
        : $"{Loc["Inspector.Snapshots"]} · {SnapshotTargetResource.Name}";
    public string LblSnapshotNameHint => Loc["Inspector.CheckpointPlaceholder"];
    public string LblCreateSnapshot => Loc["Inspector.NewSnapshot"];
    public string LblRestoreSnapshot => Loc["Inspector.Restore"];
    public string LblNoSnapshots => Loc["Mobile.NoSnapshots"];

    public string LblEmptySessions => Loc["Mobile.EmptySessions"];
    public string LblCloseSession => Loc["Mobile.CloseSession"];
    public string LblSplitView => Loc["Action.Split"];
    public string LblDuplicateTab => Loc["Tab.Duplicate"];
    public string LblReconnect => Loc["Mobile.ReconnectBtn"];
    public string LblSplitSecondHint => Loc["Mobile.SplitSecondHint"];
    public string LblVaultOfferSave => Loc["Vault.OfferSaveBtn"];
    public string LblVaultOfferDismiss => Loc["Vault.OfferDismissBtn"];

    public string LblVaultTitle => Loc["Vault.Title"];
    public string LblVaultAddSection => Loc["Vault.AddSection"];
    public string LblMasterLock => Loc["Vault.MasterLock"];
    public string LblMasterHint => Loc["Vault.MasterPlaceholder"];
    public string LblEnableOrUnlock => Loc["Vault.EnableOrUnlock"];
    public string LblLockNow => Loc["Vault.LockNow"];
    public string LblDisableMaster => Loc["Mobile.DisableMasterBtn"];
    public string LblCredLabelHint => Loc["Vault.LabelPlaceholder"];
    public string LblCredUserHint => Loc["Vault.UserPlaceholder"];
    public string LblCredSecretHint => Loc["Vault.SecretPlaceholder"];

    public string LblThemeSection => Loc["Settings.ThemeSection"];
    public string LblThemeDark => Loc["Theme.Dark"];
    public string LblThemeLight => Loc["Theme.Light"];
    public string LblThemeSystem => Loc["Theme.System"];
    public string LblLanguageSection => Loc["Mobile.LanguageSection"];
    public string LblTerminalSection => Loc["Settings.TerminalSection"];
    public string LblBlinkCursor => Loc["Settings.BlinkCursorCheck"];
    public string LblAutoCloseExit => Loc["Engines.AutoCloseCleanExit"];
    public string LblKnownHostsSection => Loc["Mobile.KnownHostsSection"];
    public string LblKnownHostsEmpty => Loc["Mobile.KnownHostsEmpty"];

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
        RebuildCredentialKindLabels();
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

        ThemePreference = _doc.ThemePreference;
        ThemePreferenceChanged?.Invoke(ThemePreference);

        BlinkTerminalCursor = _doc.BlinkTerminalCursor;
        VtTerminalCanvas.GlobalBlinkCursor = _doc.BlinkTerminalCursor;
        AutoCloseTabOnCleanExit = _doc.AutoCloseTabOnCleanExit;

        Credentials.Clear();
        foreach (var c in _doc.Credentials) Credentials.Add(c);

        ProxmoxClusters.Clear();
        foreach (var p in _doc.ProxmoxClusters) ProxmoxClusters.Add(p);
        IsPveAddFormOpen = ProxmoxClusters.Count == 0;

        RefreshVaultLockState();
        RebuildCredentialKindLabels();
        RebuildVaultBindOptions();
        RebuildFolderChoices();
        RebuildConnectionTrees();
        RefreshKnownHosts();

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

            if (ProxmoxClusters.Count > 0)
            {
                await RefreshProxmoxAsync();
            }
        }

        StatusMessage = $"{AppBranding.DisplayName} · {Loc["Nav.Connections"]} ({_doc.Connections.Count})";
        RaiseLocalizedProperties();
    }

    partial void OnActiveTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsTabDeck));
        OnPropertyChanged(nameof(IsTabDirect));
        OnPropertyChanged(nameof(IsTabSessions));
        OnPropertyChanged(nameof(IsTabVault));
        OnPropertyChanged(nameof(IsTabSettings));
        OnPropertyChanged(nameof(Tab0Bg));
        OnPropertyChanged(nameof(Tab1Bg));
        OnPropertyChanged(nameof(Tab2Bg));
        OnPropertyChanged(nameof(Tab3Bg));
        OnPropertyChanged(nameof(Tab4Bg));

        if (value == 4)
        {
            RefreshKnownHosts();
        }
    }

    partial void OnActiveSessionChanged(MobileSessionItem? value)
    {
        foreach (var s in OpenSessions)
        {
            s.IsActive = ReferenceEquals(s, value);
        }

        if (IsSplitViewEnabled && ReferenceEquals(SecondarySession, value))
        {
            SecondarySession = OpenSessions.FirstOrDefault(s => !ReferenceEquals(s, value));
        }

        RaiseSessionLayoutProperties();
    }

    partial void OnSecondarySessionChanged(MobileSessionItem? value) => RaiseSessionLayoutProperties();

    partial void OnIsSplitViewEnabledChanged(bool value)
    {
        if (value && SecondarySession is null && OpenSessions.Count >= 2)
        {
            SecondarySession = OpenSessions.FirstOrDefault(s => !ReferenceEquals(s, ActiveSession));
        }
        RaiseSessionLayoutProperties();
    }

    private void RaiseSessionLayoutProperties()
    {
        OnPropertyChanged(nameof(HasActiveSession));
        OnPropertyChanged(nameof(HasNoSessions));
        OnPropertyChanged(nameof(ShowSingleSession));
        OnPropertyChanged(nameof(ShowSplitSessions));
        OnPropertyChanged(nameof(EffectiveSecondaryView));
        OnPropertyChanged(nameof(LblTabSessions));
    }

    partial void OnSearchQueryChanged(string value) => RebuildConnectionTrees();

    partial void OnDeckOnlyRunningChanged(bool value) => RebuildDeckProjection();

    partial void OnNewConnTransportIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsConnSshOrSftp));
        if (IsEditingExistingConn) return;

        NewConnPort = value switch
        {
            0 => "22",   // SSH
            1 => "22",   // SFTP
            2 => "990",  // FTPS
            3 => "5900", // VNC
            4 => "3389", // RDP
            _ => "22"
        };
    }

    partial void OnNewCredKindIndexChanged(int value) => OnPropertyChanged(nameof(IsNewCredPemKind));

    partial void OnSelectedVaultCredChanged(CredentialMetadata? value)
    {
        if (_syncingVaultDropdown) return;
        _syncingVaultDropdown = true;
        try
        {
            SelectedVaultBindOption = VaultBindOptions.FirstOrDefault(o => o.Credential?.Id == value?.Id)
                                      ?? VaultBindOptions.FirstOrDefault();
        }
        finally
        {
            _syncingVaultDropdown = false;
        }
    }

    partial void OnSelectedVaultBindOptionChanged(MobileVaultBindOption? value)
    {
        if (_syncingVaultDropdown) return;
        _syncingVaultDropdown = true;
        try
        {
            SelectedVaultCred = value?.Credential;
            if (value?.Credential is { Username.Length: > 0 } cred && string.IsNullOrWhiteSpace(NewConnUsername))
            {
                NewConnUsername = cred.Username;
            }
        }
        finally
        {
            _syncingVaultDropdown = false;
        }
    }

    partial void OnConnSecurityPresetChanged(SecurityPreset value)
    {
        OnPropertyChanged(nameof(PolicyIsolatedBg));
        OnPropertyChanged(nameof(PolicyWorkBg));
        OnPropertyChanged(nameof(PolicyStandardBg));
        OnPropertyChanged(nameof(PolicyCustomBg));

        if (value != SecurityPreset.Custom)
        {
            var preset = SessionSecurityPolicy.FromPreset(value);
            ConnAllowClipboard = preset.AllowClipboard;
            ConnVerifyIdentity = preset.VerifyServerIdentity;
        }
    }

    partial void OnSelectedLanguageIndexChanged(int value)
    {
        if (value < 0 || value >= LanguageCodes.Count) return;
        var code = LanguageCodes[value];
        if (string.Equals(_doc.Language, code, StringComparison.OrdinalIgnoreCase)) return;

        _doc.Language = code;
        Loc.SetLanguage(code);
        RebuildCredentialKindLabels();
        RebuildVaultBindOptions();
        RebuildFolderChoices();
        RebuildConnectionTrees();
        RebuildProxmoxResourceItems();
        RaiseLocalizedProperties();
        _ = _repo.SaveAsync(_doc);
    }

    partial void OnBlinkTerminalCursorChanged(bool value)
    {
        VtTerminalCanvas.GlobalBlinkCursor = value;
        foreach (var sess in OpenSessions)
        {
            if (sess.Handle is MobileSshSessionHost sshHost) sshHost.SetBlinkCursor(value);
            else if (sess.Handle is DeckTerminalSessionView deckTerm) deckTerm.SetBlinkCursor(value);
        }

        if (_doc.BlinkTerminalCursor != value)
        {
            _doc.BlinkTerminalCursor = value;
            _ = _repo.SaveAsync(_doc);
        }
    }

    partial void OnAutoCloseTabOnCleanExitChanged(bool value)
    {
        if (_doc.AutoCloseTabOnCleanExit != value)
        {
            _doc.AutoCloseTabOnCleanExit = value;
            _ = _repo.SaveAsync(_doc);
        }
    }

    [RelayCommand]
    public void SwitchTab(string indexStr)
    {
        if (int.TryParse(indexStr, out var idx) && idx is >= 0 and <= 4)
        {
            ActiveTabIndex = idx;
        }
    }

    [RelayCommand]
    public void SetThemePreference(string prefName)
    {
        var parsed = prefName switch
        {
            "Light" => AppThemePreference.Light,
            "System" => AppThemePreference.System,
            _ => AppThemePreference.Dark
        };

        ThemePreference = parsed;
        _doc.ThemePreference = parsed;
        ThemePreferenceChanged?.Invoke(parsed);
        OnPropertyChanged(nameof(ThemeDarkBg));
        OnPropertyChanged(nameof(ThemeLightBg));
        OnPropertyChanged(nameof(ThemeSystemBg));
        OnPropertyChanged(nameof(Tab0Bg));
        OnPropertyChanged(nameof(Tab1Bg));
        OnPropertyChanged(nameof(Tab2Bg));
        OnPropertyChanged(nameof(Tab3Bg));
        OnPropertyChanged(nameof(Tab4Bg));
        _ = _repo.SaveAsync(_doc);
    }

    [RelayCommand]
    public void SelectSecurityPreset(string presetName)
    {
        ConnSecurityPreset = presetName switch
        {
            "Isolated" => SecurityPreset.Isolated,
            "Work" => SecurityPreset.Work,
            "Custom" => SecurityPreset.Custom,
            _ => SecurityPreset.Standard
        };
    }

    /// <summary>
    /// Handles Android hardware/gesture back navigation cleanly before exiting the Activity.
    /// </summary>
    public bool TryHandleBackNavigation()
    {
        if (IsSnapshotModalOpen)
        {
            IsSnapshotModalOpen = false;
            return true;
        }

        if (IsFolderModalOpen)
        {
            IsFolderModalOpen = false;
            return true;
        }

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

    // ── Tab 0: Tailscale Desktop Companion Deck ────────────────────────────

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
            StatusMessage = string.Format(CultureInfo.InvariantCulture, Loc["Mobile.DeckConnectedFmt"], DeckHostName);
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
            _lastDeckState = await _deckClient.GetStateAsync();
            DeckHostName = _lastDeckState.HostName;
            DeckCpuSummary = _lastDeckState.CpuSummary;
            DeckCpuHealth = _lastDeckState.CpuHealthText;
            DeckRamSummary = _lastDeckState.RamSummary;
            DeckRamHealth = _lastDeckState.RamHealthText;
            DeckRamPercent = Math.Clamp(_lastDeckState.RamPercent, 0.0, 100.0);
            DeckHasBatchStopTargets = _lastDeckState.HasBatchStopTargets;
            RebuildDeckProjection();
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    private void RebuildDeckProjection()
    {
        DeckFolders.Clear();
        DeckNodes.Clear();
        if (_lastDeckState is null) return;

        var groupedIds = new HashSet<string>(StringComparer.Ordinal);

        MobileDeckFolderViewModel? MapFolder(RemoteFolderGroupDto dto)
        {
            var vm = new MobileDeckFolderViewModel { Id = dto.Id, Name = dto.Name };
            foreach (var item in dto.Items)
            {
                groupedIds.Add(item.Id);
                if (!DeckOnlyRunning || item.IsRunning)
                {
                    vm.Items.Add(item);
                }
            }
            foreach (var sub in dto.SubFolders)
            {
                var mappedSub = MapFolder(sub);
                if (mappedSub is not null)
                {
                    vm.SubFolders.Add(mappedSub);
                }
            }

            if (DeckOnlyRunning && vm.Items.Count == 0 && vm.SubFolders.Count == 0)
            {
                return null;
            }
            return vm;
        }

        foreach (var f in _lastDeckState.Folders)
        {
            var mapped = MapFolder(f);
            if (mapped is not null)
            {
                DeckFolders.Add(mapped);
            }
        }

        foreach (var n in _lastDeckState.Nodes)
        {
            if (groupedIds.Contains(n.Id)) continue;
            if (!DeckOnlyRunning || n.IsRunning)
            {
                DeckNodes.Add(n);
            }
        }
    }

    [RelayCommand]
    public async Task DisconnectDeckAsync()
    {
        await _deckClient.DisconnectAsync();
        IsDeckConnected = false;
        _lastDeckState = null;
        DeckFolders.Clear();
        DeckNodes.Clear();
        DeckHostName = "-";
        DeckCpuSummary = "-";
        DeckCpuHealth = string.Empty;
        DeckRamSummary = "-";
        DeckRamHealth = string.Empty;
        DeckRamPercent = 0;
        DeckHasBatchStopTargets = false;
        StatusMessage = Loc["Mobile.DeckDisconnect"];
    }

    [RelayCommand]
    public void OpenDeckHostShell()
    {
        if (!_deckClient.IsAuthenticated) return;
        var handle = new DeckTerminalSessionView(_deckClient, "__host_ps__", msg => StatusMessage = msg);
        handle.SetBlinkCursor(BlinkTerminalCursor);
        RegisterAndActivateSession(new MobileSessionItem
        {
            Title = $"{DeckHostName} · PS",
            Subtitle = "Tailscale Deck PTY",
            Handle = handle,
            DeckNodeId = "__host_ps__"
        });
    }

    [RelayCommand]
    public void OpenDeckNodeTerminal(RemoteNodeSummaryDto? node)
    {
        if (node is null || !_deckClient.IsAuthenticated) return;
        var handle = new DeckTerminalSessionView(_deckClient, node.Id, msg => StatusMessage = msg);
        handle.SetBlinkCursor(BlinkTerminalCursor);
        RegisterAndActivateSession(new MobileSessionItem
        {
            Title = node.Name,
            Subtitle = $"Deck · {node.Protocol}",
            Handle = handle,
            DeckNodeId = node.Id
        });
    }

    [RelayCommand]
    public void OpenDeckNodeScreen(RemoteNodeSummaryDto? node)
    {
        if (node is null || !_deckClient.IsAuthenticated) return;
        var handle = new DeckScreenSessionView(_deckClient, node.Id, msg => StatusMessage = msg);
        RegisterAndActivateSession(new MobileSessionItem
        {
            Title = $"{node.Name} ({Loc["Mobile.DeckOpenScreen"]})",
            Subtitle = $"Deck Live · {node.Protocol}",
            Handle = handle,
            DeckNodeId = node.Id,
            IsDeckScreen = true
        });
    }

    [RelayCommand]
    public Task DeckStartNodeAsync(RemoteNodeSummaryDto? node) =>
        node is null ? Task.CompletedTask : RunDeckPowerAsync(node.Id, "start");

    [RelayCommand]
    public Task DeckShutdownNodeAsync(RemoteNodeSummaryDto? node) =>
        node is null ? Task.CompletedTask : RunDeckPowerAsync(node.Id, "shutdown");

    [RelayCommand]
    public Task DeckRestartNodeAsync(RemoteNodeSummaryDto? node) =>
        node is null ? Task.CompletedTask : RunDeckPowerAsync(node.Id, "restart");

    [RelayCommand]
    public Task DeckSaveStateNodeAsync(RemoteNodeSummaryDto? node) =>
        node is null ? Task.CompletedTask : RunDeckPowerAsync(node.Id, "save");

    [RelayCommand]
    public Task DeckForceOffNodeAsync(RemoteNodeSummaryDto? node) =>
        node is null ? Task.CompletedTask : RunDeckPowerAsync(node.Id, "turnoff");

    [RelayCommand]
    public Task DeckBatchStopAsync() => RunDeckPowerAsync("__batch_stop__", "batch_stop");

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

    // ── Tab 1: Folders, Connections, SSH Config Import & Proxmox VE ────────

    [RelayCommand]
    public void OpenFolderModal()
    {
        NewFolderName = string.Empty;
        NewFolderAllowBatchStop = false;
        RebuildFolderChoices();
        SelectedParentFolderOption = RootParentFolders.FirstOrDefault();
        IsFolderModalOpen = true;
    }

    [RelayCommand]
    public void CancelFolderModal() => IsFolderModalOpen = false;

    [RelayCommand]
    public async Task SaveNewFolderAsync()
    {
        if (string.IsNullOrWhiteSpace(NewFolderName)) return;
        try
        {
            var safeName = SecurityValidator.ValidateSafeResourceName(NewFolderName.Trim(), nameof(NewFolderName));
            var parentId = SelectedParentFolderOption?.FolderId;
            var nextSort = _doc.Folders.Count == 0 ? 0 : _doc.Folders.Max(f => f.SortOrder) + 1;

            var folder = new FolderNode
            {
                Name = safeName,
                ParentId = parentId,
                IsExpanded = true,
                AllowBatchPowerOff = NewFolderAllowBatchStop,
                SortOrder = nextSort
            };

            _doc.Folders.Add(folder);
            await _repo.SaveAsync(_doc);

            IsFolderModalOpen = false;
            RebuildFolderChoices();
            RebuildConnectionTrees();
            StatusMessage = $"{Loc["Folder.AddBtn"]}: {folder.Name}";
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    public async Task ToggleFolderExpandedAsync(MobileFolderGroupViewModel? group)
    {
        if (group is null) return;
        group.IsExpanded = !group.IsExpanded;
        var idx = _doc.Folders.FindIndex(f => f.Id == group.Id);
        if (idx >= 0)
        {
            _doc.Folders[idx] = _doc.Folders[idx] with { IsExpanded = group.IsExpanded };
            await _repo.SaveAsync(_doc);
        }
    }

    [RelayCommand]
    public async Task DeleteFolderAsync(MobileFolderGroupViewModel? group)
    {
        if (group is null) return;
        var fallbackParentId = group.Folder.ParentId;

        // Re-parent child folders and connections safely so zero hosts are lost!
        for (var i = 0; i < _doc.Folders.Count; i++)
        {
            if (_doc.Folders[i].ParentId == group.Id)
            {
                _doc.Folders[i] = _doc.Folders[i] with { ParentId = fallbackParentId };
            }
        }
        for (var i = 0; i < _doc.Connections.Count; i++)
        {
            if (_doc.Connections[i].FolderId == group.Id)
            {
                _doc.Connections[i] = _doc.Connections[i] with { FolderId = fallbackParentId };
            }
        }

        _doc.Folders.RemoveAll(f => f.Id == group.Id);
        await _repo.SaveAsync(_doc);
        RebuildFolderChoices();
        RebuildConnectionTrees();
    }

    [RelayCommand]
    public async Task ImportSshConfigViaPickerAsync()
    {
        if (PickTextFileCallback is null) return;
        var picked = await PickTextFileCallback(Loc["Ssh.ImportConfig"]);
        if (picked is null || string.IsNullOrWhiteSpace(picked.Value.Content)) return;
        await ImportSshConfigTextAsync(picked.Value.Content);
    }

    public async Task<int> ImportSshConfigTextAsync(string configContent)
    {
        var parsed = SshConfigImporter.ParseConfigText(configContent);
        var added = 0;
        foreach (var h in parsed)
        {
            var exists = _doc.Connections.Any(c =>
                c.Transport == TransportKind.Ssh &&
                string.Equals(c.Host, h.HostName, StringComparison.OrdinalIgnoreCase) &&
                c.Port == h.Port &&
                string.Equals(c.Name, h.Alias, StringComparison.OrdinalIgnoreCase));
            if (exists) continue;

            _doc.Connections.Add(new ConnectionNode
            {
                Name = h.Alias,
                Transport = TransportKind.Ssh,
                Host = h.HostName,
                Port = h.Port,
                Username = h.User ?? "root",
                PrivateKeyPath = h.IdentityFile,
                SecurityPolicy = SessionSecurityPolicy.FromPreset(SecurityPreset.Standard),
                SortOrder = _doc.Connections.Count
            });
            added++;
        }

        if (added > 0)
        {
            await _repo.SaveAsync(_doc);
            RebuildConnectionTrees();
        }
        StatusMessage = string.Format(CultureInfo.InvariantCulture, Loc["Mobile.SshImportedFmt"], added);
        return added;
    }

    [RelayCommand]
    public void OpenNewConnectionModal()
    {
        _editingConnection = null;
        IsEditingExistingConn = false;
        NewConnName = string.Empty;
        NewConnHost = string.Empty;
        NewConnTransportIndex = 0;
        NewConnPort = "22";
        NewConnUsername = "root";
        NewConnPrivateKeyPath = string.Empty;
        NewConnIsPinned = false;
        ConnSecurityPreset = SecurityPreset.Standard;
        ConnAllowClipboard = true;
        ConnVerifyIdentity = true;

        RebuildVaultBindOptions();
        RebuildFolderChoices();
        SelectedVaultCred = null;
        SelectedVaultBindOption = VaultBindOptions.FirstOrDefault();
        SelectedConnFolderOption = AssignableFolders.FirstOrDefault();

        OnPropertyChanged(nameof(LblConnModalTitle));
        IsNewConnModalOpen = true;
    }

    [RelayCommand]
    public void OpenEditConnectionModal(ConnectionNode? node)
    {
        if (node is null) return;
        _editingConnection = node;
        IsEditingExistingConn = true;

        NewConnName = node.Name;
        NewConnTransportIndex = node.Transport switch
        {
            TransportKind.Sftp => 1,
            TransportKind.Ftp => 2,
            TransportKind.Vnc => 3,
            TransportKind.Rdp => 4,
            _ => 0
        };
        NewConnHost = node.Host;
        NewConnPort = node.Port.ToString(CultureInfo.InvariantCulture);
        NewConnUsername = node.Username ?? string.Empty;
        NewConnPrivateKeyPath = node.PrivateKeyPath ?? string.Empty;
        NewConnIsPinned = node.IsPinned;

        ConnSecurityPreset = node.SecurityPolicy.Preset;
        ConnAllowClipboard = node.SecurityPolicy.AllowClipboard;
        ConnVerifyIdentity = node.SecurityPolicy.VerifyServerIdentity;

        RebuildVaultBindOptions();
        RebuildFolderChoices();
        var cred = Credentials.FirstOrDefault(c => c.Id == node.CredentialId);
        SelectedVaultCred = cred;
        SelectedVaultBindOption = VaultBindOptions.FirstOrDefault(o => o.Credential?.Id == node.CredentialId)
                                  ?? VaultBindOptions.FirstOrDefault();
        SelectedConnFolderOption = AssignableFolders.FirstOrDefault(f => f.FolderId == node.FolderId)
                                   ?? AssignableFolders.FirstOrDefault();

        OnPropertyChanged(nameof(LblConnModalTitle));
        IsNewConnModalOpen = true;
    }

    [RelayCommand]
    public void OpenEditConnItem(MobileConnItemViewModel? item) => OpenEditConnectionModal(item?.Node);

    [RelayCommand]
    public void CancelNewConnectionModal()
    {
        IsNewConnModalOpen = false;
        _editingConnection = null;
        IsEditingExistingConn = false;
    }

    [RelayCommand]
    public async Task ImportKeyForConnectionModalAsync()
    {
        if (IsVaultLocked)
        {
            StatusMessage = Loc["Vault.ErrLockedEnterMaster"];
            return;
        }
        if (PickTextFileCallback is null) return;

        var picked = await PickTextFileCallback(Loc["Vault.ImportPemBtn"]);
        if (picked is null || string.IsNullOrWhiteSpace(picked.Value.Content)) return;
        if (picked.Value.Content.Length > 65536)
        {
            StatusMessage = Loc["Vault.ErrKeyFileTooLarge"];
            return;
        }

        try
        {
            var meta = new CredentialMetadata
            {
                Name = $"SSH Key · {picked.Value.FileName}",
                Kind = CredentialKind.SshPrivateKey,
                Username = string.IsNullOrWhiteSpace(NewConnUsername) ? null : NewConnUsername.Trim()
            };
            await _vault.SetSecretAsync(meta.Id, picked.Value.Content);
            _doc.Credentials.Add(meta);
            Credentials.Add(meta);
            await _repo.SaveAsync(_doc);

            RebuildVaultBindOptions();
            SelectedVaultCred = meta;
            StatusMessage = string.Format(CultureInfo.InvariantCulture, Loc["Vault.QuickKeySavedToastFmt"], meta.Name);
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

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
                4 => TransportKind.Rdp,
                _ => TransportKind.Ssh
            };

            var name = string.IsNullOrWhiteSpace(NewConnName)
                ? $"{transport.ToString().ToUpperInvariant()} {host}"
                : NewConnName.Trim();
            var user = string.IsNullOrWhiteSpace(NewConnUsername) ? SelectedVaultCred?.Username : NewConnUsername.Trim();
            var keyPath = string.IsNullOrWhiteSpace(NewConnPrivateKeyPath) ? null : NewConnPrivateKeyPath.Trim();
            var folderId = SelectedConnFolderOption?.FolderId;

            var basePolicy = ConnSecurityPreset == SecurityPreset.Custom
                ? SessionSecurityPolicy.FromPreset(SecurityPreset.Standard) with { Preset = SecurityPreset.Custom }
                : SessionSecurityPolicy.FromPreset(ConnSecurityPreset);

            var finalPolicy = basePolicy with
            {
                Preset = (ConnAllowClipboard != basePolicy.AllowClipboard || ConnVerifyIdentity != basePolicy.VerifyServerIdentity)
                    ? SecurityPreset.Custom
                    : ConnSecurityPreset,
                AllowClipboard = ConnAllowClipboard,
                VerifyServerIdentity = ConnVerifyIdentity
            };

            if (IsEditingExistingConn && _editingConnection is not null)
            {
                var updated = _editingConnection with
                {
                    Name = name,
                    FolderId = folderId,
                    Transport = transport,
                    Host = host,
                    Port = port,
                    Username = user,
                    PrivateKeyPath = keyPath,
                    CredentialId = SelectedVaultCred?.Id,
                    IsPinned = NewConnIsPinned,
                    SecurityPolicy = finalPolicy
                };

                var idx = _doc.Connections.FindIndex(c => c.Id == updated.Id);
                if (idx >= 0) _doc.Connections[idx] = updated;
                await _repo.SaveAsync(_doc);

                IsNewConnModalOpen = false;
                _editingConnection = null;
                IsEditingExistingConn = false;
                RebuildConnectionTrees();
                StatusMessage = string.Format(CultureInfo.InvariantCulture, Loc["Policy.SavedForReconnectFmt"], updated.Name);
                return;
            }

            var node = new ConnectionNode
            {
                Name = name,
                FolderId = folderId,
                Transport = transport,
                Host = host,
                Port = port,
                Username = user,
                PrivateKeyPath = keyPath,
                CredentialId = SelectedVaultCred?.Id,
                IsPinned = NewConnIsPinned,
                SecurityPolicy = finalPolicy,
                SortOrder = _doc.Connections.Count
            };

            _doc.Connections.Add(node);
            await _repo.SaveAsync(_doc);

            IsNewConnModalOpen = false;
            RebuildConnectionTrees();
            StatusMessage = $"{Loc["Action.Save"]}: {node.Name}";
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    public async Task TogglePinConnectionAsync(MobileConnItemViewModel? item)
    {
        if (item is null) return;
        var idx = _doc.Connections.FindIndex(c => c.Id == item.Node.Id);
        if (idx < 0) return;

        _doc.Connections[idx] = _doc.Connections[idx] with { IsPinned = !item.Node.IsPinned };
        await _repo.SaveAsync(_doc);
        RebuildConnectionTrees();
    }

    [RelayCommand]
    public async Task DeleteConnectionAsync(ConnectionNode? node)
    {
        if (node is null) return;
        _doc.Connections.RemoveAll(c => c.Id == node.Id);
        await _repo.SaveAsync(_doc);
        RebuildConnectionTrees();
    }

    [RelayCommand]
    public Task DeleteConnItemAsync(MobileConnItemViewModel? item) => DeleteConnectionAsync(item?.Node);

    [RelayCommand]
    public Task ConnectConnItemAsync(MobileConnItemViewModel? item) => ConnectDirectNodeAsync(item?.Node);

    [RelayCommand]
    public async Task OpenSftpForConnItemAsync(MobileConnItemViewModel? item)
    {
        if (item?.Node is not { } sshNode) return;
        var sftpNode = sshNode with
        {
            Name = $"{sshNode.Name} · SFTP",
            Transport = TransportKind.Sftp,
            Port = sshNode.Port > 0 ? sshNode.Port : 22
        };
        await ConnectDirectNodeAsync(sftpNode);
    }

    [RelayCommand]
    public async Task ConnectDirectNodeAsync(ConnectionNode? node)
    {
        if (node is null) return;

        if (node.Transport is TransportKind.Rdp or TransportKind.HyperVConsole)
        {
            if (_deckClient.IsAuthenticated && _lastDeckState is not null)
            {
                var match = _lastDeckState.Nodes.FirstOrDefault(n =>
                    n.CanOpenScreen &&
                    (string.Equals(n.Id, node.Id, StringComparison.Ordinal) ||
                     string.Equals(n.Name, node.Name, StringComparison.OrdinalIgnoreCase)));
                if (match is not null)
                {
                    OpenDeckNodeScreen(match);
                    return;
                }
            }

            StatusMessage = Loc["Mobile.RdpDeckNotice"];
            ActiveTabIndex = 0;
            return;
        }

        // Update LastConnectedAt
        var docIdx = _doc.Connections.FindIndex(c => c.Id == node.Id);
        if (docIdx >= 0)
        {
            node = _doc.Connections[docIdx] with { LastConnectedAt = DateTimeOffset.UtcNow };
            _doc.Connections[docIdx] = node;
            _ = _repo.SaveAsync(_doc);
        }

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

        ISessionControlHandle handle;
        if (node.Transport is TransportKind.Sftp or TransportKind.Ftp)
        {
            handle = new MobileFileExplorerView(node, secret, _knownHosts, msg => StatusMessage = msg);
        }
        else if (node.Transport == TransportKind.Vnc)
        {
            var vncHost = new MobileVncSessionHost(node, secret, msg => StatusMessage = msg);
            vncHost.InteractiveLoginSucceeded += login => OfferSaveInteractiveLogin(node, login);
            handle = vncHost;
        }
        else
        {
            var sshHost = new MobileSshSessionHost(node, secret, _knownHosts, msg => StatusMessage = msg);
            sshHost.SetBlinkCursor(BlinkTerminalCursor);
            sshHost.InteractiveLoginSucceeded += login => OfferSaveInteractiveLogin(node, login);
            handle = sshHost;
        }

        RegisterAndActivateSession(new MobileSessionItem
        {
            Title = node.Name,
            Subtitle = $"{(node.Transport == TransportKind.Ftp ? "FTPS" : node.Transport.ToString().ToUpperInvariant())} · {node.Host}:{node.Port}",
            Handle = handle,
            SourceNode = node
        });
    }

    private void OfferSaveInteractiveLogin(ConnectionNode node, VerifiedInteractiveLogin login)
    {
        if (IsVaultLocked || string.IsNullOrEmpty(login.Secret)) return;
        _pendingOfferNode = node;
        _pendingOfferLogin = login;
        PendingVaultOfferText = $"{node.Name} — {Loc["Vault.OfferPrompt"]}";
        HasPendingVaultOffer = true;
    }

    [RelayCommand]
    public async Task AcceptVaultOfferAsync()
    {
        if (_pendingOfferNode is null || _pendingOfferLogin is null || IsVaultLocked)
        {
            DismissVaultOffer();
            return;
        }

        try
        {
            var isPem = _pendingOfferLogin.Secret.TrimStart().StartsWith("-----BEGIN ", StringComparison.Ordinal);
            var meta = new CredentialMetadata
            {
                Name = $"{_pendingOfferNode.Name} ({_pendingOfferLogin.Username ?? "auth"})",
                Kind = isPem ? CredentialKind.SshPrivateKey : CredentialKind.Password,
                Username = _pendingOfferLogin.Username,
                KeyFilePath = _pendingOfferLogin.PrivateKeyPath
            };

            await _vault.SetSecretAsync(meta.Id, _pendingOfferLogin.Secret);
            _doc.Credentials.Add(meta);
            Credentials.Add(meta);

            var idx = _doc.Connections.FindIndex(c => c.Id == _pendingOfferNode.Id);
            if (idx >= 0)
            {
                _doc.Connections[idx] = _doc.Connections[idx] with
                {
                    CredentialId = meta.Id,
                    Username = string.IsNullOrWhiteSpace(_doc.Connections[idx].Username)
                        ? _pendingOfferLogin.Username
                        : _doc.Connections[idx].Username
                };
            }

            await _repo.SaveAsync(_doc);
            RebuildVaultBindOptions();
            RebuildConnectionTrees();
            StatusMessage = Loc["Vault.OfferSavedToast"];
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
        finally
        {
            DismissVaultOffer();
        }
    }

    [RelayCommand]
    public void DismissVaultOffer()
    {
        HasPendingVaultOffer = false;
        PendingVaultOfferText = string.Empty;
        _pendingOfferNode = null;
        _pendingOfferLogin = null;
    }

    // ── Proxmox VE Cluster, Power & Snapshots ──────────────────────────────

    [RelayCommand]
    public void TogglePveAddForm() => IsPveAddFormOpen = !IsPveAddFormOpen;

    [RelayCommand]
    public async Task AddProxmoxClusterAsync()
    {
        if (IsVaultLocked)
        {
            StatusMessage = Loc["Vault.ErrLockedEnterMaster"];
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
            ProxmoxClusters.Add(cfg);
            OnPropertyChanged(nameof(HasProxmoxClusters));
            IsPveAddFormOpen = false;
            await _repo.SaveAsync(_doc);
            await RefreshProxmoxAsync();
            StatusMessage = $"Proxmox TLS SHA-256 ({pinSha256[..12]}...)";
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    public async Task DeleteProxmoxClusterAsync(ProxmoxClusterConfig? cfg)
    {
        if (cfg is null) return;
        try
        {
            await _vault.DeleteSecretAsync(cfg.VaultCredentialId);
        }
        catch { }

        _doc.ProxmoxClusters.RemoveAll(c => c.Id == cfg.Id);
        ProxmoxClusters.Remove(cfg);
        OnPropertyChanged(nameof(HasProxmoxClusters));
        await _repo.SaveAsync(_doc);
        await RefreshProxmoxAsync();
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
        RebuildProxmoxResourceItems();
    }

    private void RebuildProxmoxResourceItems()
    {
        ProxmoxResourceItems.Clear();
        foreach (var r in ProxmoxResources)
        {
            ProxmoxResourceItems.Add(new MobilePveResourceItemViewModel(r, Loc));
        }
    }

    [RelayCommand]
    public Task StartProxmoxResourceAsync(ComputeResource? res) =>
        res is null ? Task.CompletedTask : RunProxmoxPowerAsync(res, (eng, id) => eng.StartAsync(id));

    [RelayCommand]
    public Task ShutdownProxmoxResourceAsync(ComputeResource? res) =>
        res is null ? Task.CompletedTask : RunProxmoxPowerAsync(res, (eng, id) => eng.ShutdownAsync(id));

    [RelayCommand]
    public Task RestartProxmoxResourceAsync(ComputeResource? res) =>
        res is null ? Task.CompletedTask : RunProxmoxPowerAsync(res, (eng, id) => eng.RestartAsync(id));

    [RelayCommand]
    public Task SaveStateProxmoxResourceAsync(ComputeResource? res) =>
        res is null ? Task.CompletedTask : RunProxmoxPowerAsync(res, (eng, id) => eng.SaveStateAsync(id));

    [RelayCommand]
    public Task ForceOffProxmoxResourceAsync(ComputeResource? res) =>
        res is null ? Task.CompletedTask : RunProxmoxPowerAsync(res, (eng, id) => eng.TurnOffAsync(id));

    [RelayCommand]
    public async Task ConnectProxmoxGuestSshAsync(ComputeResource? res)
    {
        if (res is null || string.IsNullOrWhiteSpace(res.IpAddress)) return;
        var tempNode = new ConnectionNode
        {
            Name = $"{res.Name} (SSH)",
            Transport = TransportKind.Ssh,
            Host = res.IpAddress,
            Port = 22,
            Username = "root",
            SecurityPolicy = SessionSecurityPolicy.FromPreset(SecurityPreset.Standard)
        };
        await ConnectDirectNodeAsync(tempNode);
    }

    [RelayCommand]
    public async Task OpenProxmoxSnapshotsAsync(ComputeResource? res)
    {
        if (res is null) return;
        SnapshotTargetResource = res;
        NewSnapshotName = string.Empty;
        OnPropertyChanged(nameof(LblSnapshotsTitle));
        IsSnapshotModalOpen = true;
        await ReloadProxmoxSnapshotsAsync();
    }

    [RelayCommand]
    public void CloseSnapshotModal()
    {
        IsSnapshotModalOpen = false;
        SnapshotTargetResource = null;
        ActiveProxmoxSnapshots.Clear();
    }

    private async Task ReloadProxmoxSnapshotsAsync()
    {
        ActiveProxmoxSnapshots.Clear();
        if (SnapshotTargetResource is not { } res) return;
        var cfg = _doc.ProxmoxClusters.FirstOrDefault(c => $"proxmox:{c.Id}" == res.EngineId);
        if (cfg is null) return;

        try
        {
            var eng = new ProxmoxRuntimeEngine(cfg, _vault);
            var snaps = await eng.ListSnapshotsAsync(res.ResourceId);
            foreach (var s in snaps) ActiveProxmoxSnapshots.Add(s);
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
        OnPropertyChanged(nameof(HasNoSnapshots));
    }

    [RelayCommand]
    public async Task CreateProxmoxSnapshotAsync()
    {
        if (SnapshotTargetResource is not { } res || string.IsNullOrWhiteSpace(NewSnapshotName)) return;
        var cfg = _doc.ProxmoxClusters.FirstOrDefault(c => $"proxmox:{c.Id}" == res.EngineId);
        if (cfg is null) return;

        try
        {
            var eng = new ProxmoxRuntimeEngine(cfg, _vault);
            await eng.CreateSnapshotAsync(res.ResourceId, NewSnapshotName.Trim());
            NewSnapshotName = string.Empty;
            await ReloadProxmoxSnapshotsAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    public async Task RestoreProxmoxSnapshotAsync(ResourceSnapshot? snap)
    {
        if (snap is null || SnapshotTargetResource is not { } res) return;
        var cfg = _doc.ProxmoxClusters.FirstOrDefault(c => $"proxmox:{c.Id}" == res.EngineId);
        if (cfg is null) return;

        try
        {
            var eng = new ProxmoxRuntimeEngine(cfg, _vault);
            await eng.ApplySnapshotAsync(res.ResourceId, snap.Id);
            StatusMessage = $"{Loc["Inspector.Restore"]}: {snap.Name}";
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    public async Task DeleteProxmoxSnapshotAsync(ResourceSnapshot? snap)
    {
        if (snap is null || SnapshotTargetResource is not { } res) return;
        var cfg = _doc.ProxmoxClusters.FirstOrDefault(c => $"proxmox:{c.Id}" == res.EngineId);
        if (cfg is null) return;

        try
        {
            var eng = new ProxmoxRuntimeEngine(cfg, _vault);
            await eng.DeleteSnapshotAsync(res.ResourceId, snap.Id);
            await ReloadProxmoxSnapshotsAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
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

    // ── Tab 2: Session Management & Multi-Session Split View ───────────────

    private void RegisterAndActivateSession(MobileSessionItem item)
    {
        item.Handle.ExitedCleanly += () =>
        {
            if (AutoCloseTabOnCleanExit)
            {
                CloseSession(item);
            }
        };

        OpenSessions.Add(item);
        ActiveSession = item;
        if (IsSplitViewEnabled && SecondarySession is null && OpenSessions.Count >= 2)
        {
            SecondarySession = OpenSessions.FirstOrDefault(s => !ReferenceEquals(s, item));
        }

        ActiveTabIndex = 2;
        RaiseSessionLayoutProperties();
    }

    [RelayCommand]
    public void SelectSession(MobileSessionItem? item)
    {
        if (item is not null) ActiveSession = item;
    }

    [RelayCommand]
    public void ReconnectActiveSession() => ActiveSession?.Handle.Reconnect();

    [RelayCommand]
    public async Task DuplicateActiveSessionAsync()
    {
        if (ActiveSession is null) return;
        if (ActiveSession.SourceNode is { } node)
        {
            await ConnectDirectNodeAsync(node);
            return;
        }
        if (!string.IsNullOrEmpty(ActiveSession.DeckNodeId) && _deckClient.IsAuthenticated)
        {
            if (ActiveSession.DeckNodeId == "__host_ps__")
            {
                OpenDeckHostShell();
            }
            else if (ActiveSession.IsDeckScreen)
            {
                var handle = new DeckScreenSessionView(_deckClient, ActiveSession.DeckNodeId, msg => StatusMessage = msg);
                RegisterAndActivateSession(new MobileSessionItem
                {
                    Title = ActiveSession.Title,
                    Subtitle = ActiveSession.Subtitle,
                    Handle = handle,
                    DeckNodeId = ActiveSession.DeckNodeId,
                    IsDeckScreen = true
                });
            }
            else
            {
                var handle = new DeckTerminalSessionView(_deckClient, ActiveSession.DeckNodeId, msg => StatusMessage = msg);
                handle.SetBlinkCursor(BlinkTerminalCursor);
                RegisterAndActivateSession(new MobileSessionItem
                {
                    Title = ActiveSession.Title,
                    Subtitle = ActiveSession.Subtitle,
                    Handle = handle,
                    DeckNodeId = ActiveSession.DeckNodeId
                });
            }
        }
    }

    [RelayCommand]
    public async Task ToggleSplitViewAsync()
    {
        if (IsSplitViewEnabled)
        {
            IsSplitViewEnabled = false;
            return;
        }

        if (OpenSessions.Count == 1)
        {
            var primary = ActiveSession;
            await DuplicateActiveSessionAsync();
            if (primary is not null && OpenSessions.Count >= 2)
            {
                SecondarySession = ActiveSession;
                ActiveSession = primary;
            }
        }
        else if (OpenSessions.Count >= 2)
        {
            SecondarySession = OpenSessions.FirstOrDefault(s => !ReferenceEquals(s, ActiveSession));
        }

        IsSplitViewEnabled = SecondarySession is not null;
    }

    [RelayCommand]
    public void CloseActiveSession()
    {
        if (ActiveSession is not null)
        {
            CloseSession(ActiveSession);
        }
    }

    [RelayCommand]
    public void CloseSessionItem(MobileSessionItem? item)
    {
        if (item is not null)
        {
            CloseSession(item);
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

        if (ReferenceEquals(SecondarySession, item))
        {
            SecondarySession = OpenSessions.FirstOrDefault(s => !ReferenceEquals(s, ActiveSession));
            if (SecondarySession is null) IsSplitViewEnabled = false;
        }

        if (OpenSessions.Count < 2)
        {
            IsSplitViewEnabled = false;
        }

        RaiseSessionLayoutProperties();
    }

    // ── Tab 3: Vault & Master Password ─────────────────────────────────────

    [RelayCommand]
    public async Task ImportVaultPemFileAsync()
    {
        if (PickTextFileCallback is null) return;
        var picked = await PickTextFileCallback(Loc["Vault.ImportPemBtn"]);
        if (picked is null || string.IsNullOrWhiteSpace(picked.Value.Content)) return;
        if (picked.Value.Content.Length > 65536)
        {
            StatusMessage = Loc["Vault.ErrKeyFileTooLarge"];
            return;
        }

        NewCredKindIndex = 1; // SSH Private Key (PEM)
        if (string.IsNullOrWhiteSpace(NewCredLabel))
        {
            NewCredLabel = picked.Value.FileName;
        }
        NewCredSecret = picked.Value.Content;
        StatusMessage = picked.Value.FileName;
    }

    [RelayCommand]
    public async Task AddVaultCredentialAsync()
    {
        if (IsVaultLocked)
        {
            StatusMessage = Loc["Vault.ErrLockedEnterMaster"];
            return;
        }
        if (string.IsNullOrWhiteSpace(NewCredLabel) || string.IsNullOrEmpty(NewCredSecret))
        {
            StatusMessage = Loc["Vault.ErrAliasAndSecretReq"];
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
            RebuildVaultBindOptions();
            await _repo.SaveAsync(_doc);
            StatusMessage = string.Format(CultureInfo.InvariantCulture, Loc["Vault.QuickSavedToastFmt"], meta.Name);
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
            RebuildVaultBindOptions();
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
                StatusMessage = ok ? "Vault Unlocked" : Loc["Vault.ErrLockedEnterMaster"];
                if (ok && ProxmoxClusters.Count > 0)
                {
                    await RefreshProxmoxAsync();
                }
            }
            else
            {
                await _vault.EnableMasterPasswordAsync(pwd);
                StatusMessage = Loc["Vault.MasterLock"];
            }
            RefreshVaultLockState();
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    public async Task DisableMasterPasswordAsync()
    {
        if (string.IsNullOrEmpty(MasterPasswordInput) || !_vault.HasMasterPassword) return;
        try
        {
            var pwd = MasterPasswordInput;
            MasterPasswordInput = string.Empty;
            await _vault.DisableMasterPasswordAsync(pwd);
            RefreshVaultLockState();
            StatusMessage = Loc["Mobile.DisableMasterBtn"];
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
        StatusMessage = Loc["Vault.LockNow"];
    }

    // ── Tab 4: Known Hosts Management ──────────────────────────────────────

    [RelayCommand]
    public void RefreshKnownHosts()
    {
        KnownHostItems.Clear();
        try
        {
            foreach (var item in _knownHosts.ListAll())
            {
                KnownHostItems.Add(item);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = SecurityValidator.RedactSensitiveText(ex.Message);
        }
        OnPropertyChanged(nameof(HasNoKnownHosts));
    }

    [RelayCommand]
    public void RemoveKnownHost(PinnedHostKey? key)
    {
        if (key is null) return;
        if (_knownHosts.Remove(key.EndpointKey))
        {
            RefreshKnownHosts();
        }
    }

    // ── Internal Tree & Dropdown Rebuilders ────────────────────────────────

    private void RefreshVaultLockState()
    {
        HasMasterPassword = _vault.HasMasterPassword;
        IsVaultLocked = _vault.IsLocked;
    }

    private void RebuildCredentialKindLabels()
    {
        var savedIdx = Math.Clamp(NewCredKindIndex, 0, 2);
        CredentialKindLabels.Clear();
        CredentialKindLabels.Add(Loc["Mobile.CredPassword"]);
        CredentialKindLabels.Add(Loc["Mobile.CredSshKey"]);
        CredentialKindLabels.Add(Loc["Mobile.CredApiToken"]);
        NewCredKindIndex = savedIdx;
    }

    private void RebuildVaultBindOptions()
    {
        var currentId = SelectedVaultCred?.Id;
        _syncingVaultDropdown = true;
        try
        {
            VaultBindOptions.Clear();
            VaultBindOptions.Add(new MobileVaultBindOption(null, Loc["Mobile.NoVaultBindOption"]));
            foreach (var c in Credentials)
            {
                VaultBindOptions.Add(new MobileVaultBindOption(c, $"{c.Name} ({c.Kind})"));
            }
            SelectedVaultBindOption = VaultBindOptions.FirstOrDefault(o => o.Credential?.Id == currentId)
                                      ?? VaultBindOptions[0];
        }
        finally
        {
            _syncingVaultDropdown = false;
        }
    }

    private void RebuildFolderChoices()
    {
        var prevConnFolder = SelectedConnFolderOption?.FolderId;
        var prevParentFolder = SelectedParentFolderOption?.FolderId;

        AssignableFolders.Clear();
        RootParentFolders.Clear();

        var topOption = new MobileFolderChoiceOption(null, Loc["Mobile.TopLevelFolderOption"]);
        AssignableFolders.Add(topOption);
        RootParentFolders.Add(topOption);

        var roots = _doc.Folders
            .Where(f => string.IsNullOrEmpty(f.ParentId))
            .OrderBy(f => f.SortOrder)
            .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var root in roots)
        {
            RootParentFolders.Add(new MobileFolderChoiceOption(root.Id, root.Name));
            AssignableFolders.Add(new MobileFolderChoiceOption(root.Id, root.Name));

            var subs = _doc.Folders
                .Where(s => s.ParentId == root.Id)
                .OrderBy(s => s.SortOrder)
                .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase);

            foreach (var sub in subs)
            {
                AssignableFolders.Add(new MobileFolderChoiceOption(sub.Id, $"{root.Name} / {sub.Name}"));
            }
        }

        SelectedConnFolderOption = AssignableFolders.FirstOrDefault(f => f.FolderId == prevConnFolder) ?? topOption;
        SelectedParentFolderOption = RootParentFolders.FirstOrDefault(f => f.FolderId == prevParentFolder) ?? topOption;
    }

    private void RebuildConnectionTrees()
    {
        var q = SearchQuery.Trim();
        bool Matches(ConnectionNode c) =>
            string.IsNullOrEmpty(q) ||
            c.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            c.Host.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (c.Username?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
            c.Transport.ToString().Contains(q, StringComparison.OrdinalIgnoreCase);

        var matching = _doc.Connections
            .Where(c => c.Transport is TransportKind.Ssh or TransportKind.Sftp or TransportKind.Ftp or TransportKind.Vnc or TransportKind.Rdp)
            .Where(Matches)
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        DirectConnections.Clear();
        foreach (var c in matching) DirectConnections.Add(c);

        QuickLaunchConnections.Clear();
        foreach (var fav in _doc.Connections
                     .Where(c => c.IsPinned || c.LastConnectedAt is not null)
                     .OrderByDescending(c => c.IsPinned)
                     .ThenByDescending(c => c.LastConnectedAt ?? DateTimeOffset.MinValue)
                     .Take(6))
        {
            if (Matches(fav))
            {
                QuickLaunchConnections.Add(new MobileConnItemViewModel(fav, Loc));
            }
        }

        FolderGroups.Clear();
        UngroupedConnections.Clear();

        var validFolderIds = _doc.Folders.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var byFolder = matching
            .Where(c => !string.IsNullOrEmpty(c.FolderId) && validFolderIds.Contains(c.FolderId!))
            .GroupBy(c => c.FolderId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var roots = _doc.Folders
            .Where(f => string.IsNullOrEmpty(f.ParentId) || !validFolderIds.Contains(f.ParentId!))
            .OrderBy(f => f.SortOrder)
            .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var root in roots)
        {
            var rootVm = new MobileFolderGroupViewModel(root, root.Name);
            if (byFolder.TryGetValue(root.Id, out var rootConns))
            {
                foreach (var c in rootConns) rootVm.Items.Add(new MobileConnItemViewModel(c, Loc));
            }

            var subs = _doc.Folders
                .Where(s => s.ParentId == root.Id)
                .OrderBy(s => s.SortOrder)
                .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase);

            foreach (var sub in subs)
            {
                var subVm = new MobileFolderGroupViewModel(sub, $"{root.Name} / {sub.Name}");
                if (byFolder.TryGetValue(sub.Id, out var subConns))
                {
                    foreach (var c in subConns) subVm.Items.Add(new MobileConnItemViewModel(c, Loc));
                }

                if (string.IsNullOrEmpty(q) || subVm.Items.Count > 0)
                {
                    rootVm.SubFolders.Add(subVm);
                }
            }

            if (string.IsNullOrEmpty(q) || rootVm.Items.Count > 0 || rootVm.SubFolders.Count > 0)
            {
                FolderGroups.Add(rootVm);
            }
        }

        foreach (var c in matching.Where(c => string.IsNullOrEmpty(c.FolderId) || !validFolderIds.Contains(c.FolderId!)))
        {
            UngroupedConnections.Add(new MobileConnItemViewModel(c, Loc));
        }

        OnPropertyChanged(nameof(HasNoConnections));
        OnPropertyChanged(nameof(HasQuickLaunch));
        OnPropertyChanged(nameof(HasFolderGroups));
        OnPropertyChanged(nameof(HasUngroupedConnections));
    }

    public void NotifyThemeChanged()
    {
        OnPropertyChanged(string.Empty);
        foreach (var s in OpenSessions)
        {
            s.IsActive = ReferenceEquals(s, ActiveSession);
        }
    }

    private void RaiseLocalizedProperties()
    {
        OnPropertyChanged(string.Empty);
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
