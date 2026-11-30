using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VDesk.Application.Abstractions;
using VDesk.Application.Localization;
using VDesk.Application.Workspace;
using VDesk.Domain;
using VDesk.UI.Shared.Abstractions;
using VDesk.UI.Shared.Controls;
using VDesk.UI.Shared.Remote;
using VDesk.UI.Shared.Themes;

namespace VDesk.UI.Shared.ViewModels;

public enum ActiveRailSection
{
    Connections,
    Vault,
    Engines,
    Settings
}

public enum InspectorTab
{
    Summary,
    Hardware,
    Snapshots
}

public enum QuickVaultTarget
{
    None,
    Inspector,
    NewConnection,
    SessionTabOffer
}

public enum ConfirmDialogTone
{
    Primary,
    Warning,
    Danger
}

public sealed partial class MainWorkbenchViewModel : ObservableObject, IDisposable
{
    private readonly WorkspaceRepository _workspaceRepo;
    private readonly List<IRuntimeEngine> _engines;
    private readonly IReadOnlyList<ISessionViewFactory> _sessionFactories;
    private readonly IVaultService _vault;
    private readonly IHostMonitor _hostMonitor;
    private readonly IElevationService? _elevation;

    private WorkspaceDocument _doc = WorkspaceRepository.CreateDefaultDocument();
    private readonly List<double> _cpuHistory = new(capacity: 32);
    private CancellationTokenSource? _pollCts;

    public LocalizationService Loc { get; }
    public string AppTitle => AppBranding.DisplayName;
    public string HostMachineName => Environment.MachineName;

    // Layout & Shell State
    [ObservableProperty] private bool _isLeftPaneOpen = true;
    [ObservableProperty] private bool _isRightInspectorOpen = true;
    [ObservableProperty] private bool _isSplitViewEnabled;
    [ObservableProperty] private ThemeLayoutMode _themeMode = ThemeLayoutMode.ArcFloating;
    [ObservableProperty] private ActiveRailSection _currentRail = ActiveRailSection.Connections;
    [ObservableProperty] private InspectorTab _currentInspectorTab = InspectorTab.Summary;
    [ObservableProperty] private bool _isDashboardSelected = true;
    [ObservableProperty] private bool _onlyRunningFilter;
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _statusBanner = "Ready";

    // Host Telemetry
    [ObservableProperty] private string _cpuSummaryText = "CPU 0%";
    [ObservableProperty] private double _cpuRatioPercent;
    [ObservableProperty] private string _ramSummaryText = "RAM -- / -- GB";
    [ObservableProperty] private string _ramDetailSubtext = string.Empty;
    [ObservableProperty] private double _ramRatioPercent;
    [ObservableProperty] private IReadOnlyList<double> _cpuHistoryValues = [8, 10, 9, 12, 11];
    [ObservableProperty] private IReadOnlyList<MemorySegmentItem> _memorySegments = [];
    public ObservableCollection<MemorySegmentItem> MemoryLegendItems { get; } = [];
    public ObservableCollection<MemorySegmentItem> CpuLegendItems { get; } = [];
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isInitialLoading;
    [ObservableProperty] private string _busyText = string.Empty;
    [ObservableProperty] private string _labStatusSummary = "0 running";
    [ObservableProperty] private bool _hasRunningBatchStopTargets;

    // Collections
    public ObservableCollection<FolderGroupViewModel> FolderGroups { get; } = [];
    public ObservableCollection<FolderGroupViewModel> AssignableFolders { get; } = [];
    public ObservableCollection<NodeItemViewModel> FilteredNodes { get; } = [];
    public ObservableCollection<NodeItemViewModel> QuickLaunchNodes { get; } = [];
    public ObservableCollection<NodeItemViewModel> ActiveControlNodes { get; } = [];
    public ObservableCollection<SessionTabViewModel> OpenTabs { get; } = [];

    /// <summary>
    /// User-reorderable tab strip order. Kept separate from <see cref="OpenTabs"/> on purpose:
    /// moving items inside the session viewport ItemsControl would re-create NativeControlHost containers
    /// and tear down live RDP / Hyper-V HWND sessions, so drag-reordering only ever touches this list.
    /// </summary>
    public ObservableCollection<SessionTabViewModel> TabStrip { get; } = [];
    public ObservableCollection<ResourceSnapshot> SelectedSnapshots { get; } = [];
    public ObservableCollection<VirtualSwitchSummary> VirtualSwitches { get; } = [];
    public ObservableCollection<DiagnosticCheck> Diagnostics { get; } = [];
    public ObservableCollection<CredentialMetadata> Credentials { get; } = [];
    public ObservableCollection<VaultDropdownOption> VaultDropdownOptions { get; } = [];
    public ObservableCollection<ProxmoxClusterConfig> ProxmoxClusters { get; } = [];

    // Selection & Active Tab + Side-by-Side Split View (Multi-View)
    [ObservableProperty] private NodeItemViewModel? _selectedNode;
    [ObservableProperty] private SessionTabViewModel? _activeSessionTab;
    [ObservableProperty] private SessionTabViewModel? _secondarySplitTab;
    [ObservableProperty] private SessionTabViewModel? _leftSplitTab;
    [ObservableProperty] private SessionTabViewModel? _rightSplitTab;
    [ObservableProperty] private double _splitRatio = 0.5;

    // Inspector Edit Buffers
    [ObservableProperty] private int _editCpuCores = 4;
    [ObservableProperty] private long _editMemoryMb = 4096;
    [ObservableProperty] private string _newSnapshotName = string.Empty;

    // Inspector Node Tree, Endpoint & Vault Quick-Edit Buffers
    [ObservableProperty] private string _editNodeName = string.Empty;
    [ObservableProperty] private FolderGroupViewModel? _editNodeFolder;
    [ObservableProperty] private TransportKind _editNodeTransport = TransportKind.Ssh;
    [ObservableProperty] private string _editNodeHost = string.Empty;
    [ObservableProperty] private int _editNodePort = 22;
    [ObservableProperty] private string _editNodeUsername = string.Empty;
    [ObservableProperty] private string _editNodePrivateKeyPath = string.Empty;
    [ObservableProperty] private CredentialMetadata? _editNodeCredential;
    [ObservableProperty] private VaultDropdownOption? _inspectorVaultOption;
    [ObservableProperty] private GuestOsKind _editNodeOsOverride = GuestOsKind.Auto;
    [ObservableProperty] private bool _editNodePreferDirect;

    // Folder Management Modal Buffers
    [ObservableProperty] private bool _isFolderModalOpen;
    [ObservableProperty] private string _newFolderNameInput = string.Empty;
    [ObservableProperty] private bool _newFolderAllowBatchStop;

    // Proxmox Cluster Onboarding Inputs
    [ObservableProperty] private string _pveAliasInput = string.Empty;
    [ObservableProperty] private string _pveUrlInput = "https://192.168.0.42:8006";
    [ObservableProperty] private string _pveTokenIdInput = "root@pam!kekodek";
    [ObservableProperty] private string _pveTokenSecretInput = string.Empty;
    public Func<ProxmoxClusterConfig, IRuntimeEngine>? ProxmoxEngineFactory { get; set; }
    public Func<string, string, string, Task<string>>? ProxmoxProbeTlsCallback { get; set; }

    // Vault UI State
    [ObservableProperty] private bool _vaultHasMasterPassword;
    [ObservableProperty] private bool _vaultIsLocked;
    [ObservableProperty] private string _masterPasswordInput = string.Empty;
    [ObservableProperty] private string _newCredName = string.Empty;
    [ObservableProperty] private string _newCredUsername = string.Empty;
    [ObservableProperty] private string _newCredSecret = string.Empty;

    // Inline Modal States (New Connection / New VM / Elevated UAC Script Preview)
    [ObservableProperty] private bool _isNewConnectionModalOpen;
    [ObservableProperty] private string _connNameInput = string.Empty;
    [ObservableProperty] private TransportKind _connTransportInput = TransportKind.Rdp;
    [ObservableProperty] private string _connHostInput = "192.168.0.10";
    [ObservableProperty] private int _connPortInput = 3389;
    [ObservableProperty] private string _connUserInput = string.Empty;
    [ObservableProperty] private string _connPrivateKeyPathInput = string.Empty;
    [ObservableProperty] private SecurityPreset _connPresetInput = SecurityPreset.Standard;
    [ObservableProperty] private CredentialMetadata? _connSelectedCredential;
    [ObservableProperty] private VaultDropdownOption? _modalVaultOption;
    [ObservableProperty] private FolderGroupViewModel? _connSelectedFolder;
    private bool _syncingVaultOption;

    // Milestone 3 Engines Admin Inputs (Switch / Extended ACL Rule Builder / VHDX Resize)
    [ObservableProperty] private string _newSwitchNameInput = string.Empty;
    [ObservableProperty] private string _newSwitchTypeInput = "Internal";
    [ObservableProperty] private string _aclDirectionInput = "Outbound";
    [ObservableProperty] private string _aclActionInput = "Deny";
    [ObservableProperty] private string _aclProtocolInput = "TCP";
    [ObservableProperty] private string _aclRemoteIpInput = string.Empty;
    [ObservableProperty] private int _aclRemotePortInput = 445;
    [ObservableProperty] private int _aclWeightInput = 200;
    [ObservableProperty] private string _vhdxPathInput = string.Empty;
    [ObservableProperty] private int _vhdxNewSizeGbInput = 120;

    public IReadOnlyList<string> SwitchTypes { get; } = ["Internal", "Private"];
    public IReadOnlyList<string> AclDirections { get; } = ["Outbound", "Inbound"];
    public IReadOnlyList<string> AclActions { get; } = ["Deny", "Allow"];
    public IReadOnlyList<string> AclProtocols { get; } = ["TCP", "UDP", "ANY"];

    [ObservableProperty] private bool _isNewVmModalOpen;
    [ObservableProperty] private string _vmNameInput = string.Empty;
    [ObservableProperty] private GuestOsKind _vmGuestOsInput = GuestOsKind.Windows;
    [ObservableProperty] private int _vmCpuInput = 4;
    [ObservableProperty] private long _vmMemoryMbInput = 6144;
    [ObservableProperty] private int _vmDiskGbInput = 80;
    [ObservableProperty] private bool _vmApplyIsolationAcl;
    [ObservableProperty] private string _vmAllowedSmbIpInput = string.Empty;

    [ObservableProperty] private ElevatedScriptPreview? _pendingElevationPreview;
    [ObservableProperty] private bool _isExitConfirmModalOpen;
    [ObservableProperty] private bool _dontAskExitConfirmAgain;
    [ObservableProperty] private bool _confirmCloseWithActiveSessions = true;
    [ObservableProperty] private bool _confirmCloseSingleTab = true;
    [ObservableProperty] private bool _autoCloseTabOnCleanExit = true;
    [ObservableProperty] private bool _blinkTerminalCursor;

    // Quick-Add Vault Credential Modal (inline from Inspector / New Connection Vault dropdown)
    [ObservableProperty] private bool _isQuickVaultModalOpen;
    [ObservableProperty] private QuickVaultTarget _quickVaultTarget = QuickVaultTarget.None;
    [ObservableProperty] private string _quickCredName = string.Empty;
    [ObservableProperty] private string _quickCredUsername = string.Empty;
    [ObservableProperty] private string _quickCredSecret = string.Empty;
    [ObservableProperty] private string _quickVaultUnlockPassword = string.Empty;
    [ObservableProperty] private string _quickVaultError = string.Empty;
    private SessionTabViewModel? _pendingOfferSessionTab;

    // Tailscale Mobile Remote Web Console State
    public TailscaleRemoteWebGateway RemoteGateway { get; } = new();
    public Func<ConnectionNode, string?, CancellationToken, Task<IRemoteTerminalBridge>>? RemoteNodeTerminalFactory { get; set; }
    public Action? EnsureHostWindowRestoredCallback { get; set; }
    public event Action? SplitLayoutInvalidated;
    [ObservableProperty] private bool _isRemoteConsoleRunning;
    [ObservableProperty] private bool _enableTailscaleConsoleOnLaunch;
    [ObservableProperty] private int _remoteConsolePort = 9470;
    [ObservableProperty] private string _remoteConsoleUrl = string.Empty;
    [ObservableProperty] private string _remoteConsolePin = string.Empty;
    [ObservableProperty] private string _remoteTailscaleStatusText = string.Empty;

    // Unified Refined Confirmation Modal
    [ObservableProperty] private bool _isConfirmModalOpen;
    [ObservableProperty] private string _confirmModalTitle = string.Empty;
    [ObservableProperty] private string _confirmModalMessage = string.Empty;
    [ObservableProperty] private string _confirmModalDetail = string.Empty;
    [ObservableProperty] private string _confirmModalAcceptText = string.Empty;
    [ObservableProperty] private ConfirmDialogTone _confirmModalTone = ConfirmDialogTone.Warning;
    [ObservableProperty] private bool _confirmModalShowDontAsk;
    [ObservableProperty] private string _confirmModalDontAskText = string.Empty;
    [ObservableProperty] private bool _confirmModalDontAskChecked;
    private Func<bool, Task>? _confirmModalAction;

    // Detailed Connection & Runtime Error Diagnostic Log Modal
    [ObservableProperty] private SessionErrorDiagnostic? _lastDiagnosticError;
    [ObservableProperty] private bool _isErrorLogModalOpen;
    public Func<string, Task>? CopyTextToClipboardCallback { get; set; }

    public static readonly Geometry GeoConfirmShield = PathGeometry.Parse("F0 M12,2.5 L20,5.8 V11.2 C20,16.3 16.6,20.2 12,21.7 C7.4,20.2 4,16.3 4,11.2 V5.8 Z M12,4.5 L5.8,7 V11.2 C5.8,15.3 8.5,18.6 12,19.8 C15.5,18.6 18.2,15.3 18.2,11.2 V7 Z");
    public static readonly Geometry GeoConfirmDanger = PathGeometry.Parse("F0 M12,2.8 L21.4,19.2 A1.4,1.4 0 0,1 20.2,21.2 H3.8 A1.4,1.4 0 0,1 2.6,19.2 Z M12,6.3 L5.4,19.2 H18.6 Z M11.1,9.8 H12.9 V14.6 H11.1 Z M11.1,15.9 H12.9 V17.7 H11.1 Z");

    public event Action? ConfirmedWindowExitRequested;
    public Action<bool>? TerminalCursorBlinkChanged { get; set; }
    public Func<Task<string?>>? PickSshKeyFileCallback { get; set; }
    public Func<IReadOnlyList<(string Alias, string HostName, int Port, string? User, string? IdentityFile)>>? SshConfigReader { get; set; }
    public Func<Task<bool>>? WslReclaimMemoryCallback { get; set; }
    public Func<Task>? WslShutdownAllCallback { get; set; }
    public Func<Task<bool>>? ContainerPruneCallback { get; set; }
    public bool ShouldInterceptWindowClose => OpenTabs.Count > 0 && ConfirmCloseWithActiveSessions;

    public IReadOnlyList<TransportKind> AvailableTransports { get; } =
        [TransportKind.Rdp, TransportKind.Ssh, TransportKind.Vnc, TransportKind.Sftp, TransportKind.Ftp];

    public IReadOnlyList<SecurityPreset> AvailableSecurityPresets { get; } =
        [SecurityPreset.Isolated, SecurityPreset.Work, SecurityPreset.Standard];

    public IReadOnlyList<LocaleOption> AvailableLocales => LocalizationService.SupportedLocales;

    // Computed Layout & Dynamic Theme Helpers
    private static IBrush SegActiveCardBrush => ThemePalette.SegActiveCard;
    private static IBrush SegSelectedAccentBrush => ThemePalette.SegSelectedAccent;
    private static IBrush SegTransparentBrush => ThemePalette.SegTransparent;

    [ObservableProperty] private AppThemePreference _themePreference = AppThemePreference.Dark;
    [ObservableProperty] private bool _isImmersiveFullScreen;
    public event Action<bool>? ImmersiveFullScreenChanged;
    public event Action? VdiOverlayStateChanged;
    public Action<AppThemePreference>? ThemePreferenceChanged { get; set; }

    public IBrush ThemeDarkBg => ThemePreference == AppThemePreference.Dark ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush ThemeLightBg => ThemePreference == AppThemePreference.Light ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush ThemeSystemBg => ThemePreference == AppThemePreference.System ? SegActiveCardBrush : SegTransparentBrush;

    public IBrush OsOverrideAutoBg => EditNodeOsOverride == GuestOsKind.Auto ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush OsOverrideWindowsBg => EditNodeOsOverride == GuestOsKind.Windows ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush OsOverrideLinuxBg => EditNodeOsOverride == GuestOsKind.Linux ? SegActiveCardBrush : SegTransparentBrush;

    public IBrush VmGuestOsWindowsBg => VmGuestOsInput == GuestOsKind.Windows ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush VmGuestOsLinuxBg => VmGuestOsInput == GuestOsKind.Linux ? SegActiveCardBrush : SegTransparentBrush;

    partial void OnEditNodeOsOverrideChanged(GuestOsKind value)
    {
        OnPropertyChanged(nameof(OsOverrideAutoBg));
        OnPropertyChanged(nameof(OsOverrideWindowsBg));
        OnPropertyChanged(nameof(OsOverrideLinuxBg));
    }

    partial void OnVmGuestOsInputChanged(GuestOsKind value)
    {
        OnPropertyChanged(nameof(VmGuestOsWindowsBg));
        OnPropertyChanged(nameof(VmGuestOsLinuxBg));
    }

    partial void OnVmNameInputChanged(string value)
    {
        var guessed = OsClassifier.ClassifyFromText(value);
        if (guessed is GuestOsKind.Linux or GuestOsKind.Windows)
        {
            VmGuestOsInput = guessed;
        }
    }

    [RelayCommand]
    private void ChooseVmGuestOs(GuestOsKind os) => VmGuestOsInput = os;

    [RelayCommand]
    private async Task SetSelectedOsOverrideAsync(GuestOsKind os)
    {
        EditNodeOsOverride = os;
        if (SelectedNode is null) return;
        var idx = _doc.Connections.FindIndex(c => c.Id == SelectedNode.Id);
        if (idx < 0) return;

        var updated = _doc.Connections[idx] with { OsOverride = os };
        _doc.Connections[idx] = updated;
        await _workspaceRepo.SaveAsync(_doc);
        SelectedNode.UpdateFrom(updated, SelectedNode.LiveResource);
        NotifyDirectConnectUi();
    }

    [RelayCommand]
    private async Task ChooseThemePreferenceAsync(AppThemePreference pref)
    {
        ThemePreference = pref;
        ThemePreferenceChanged?.Invoke(pref);
        if (_doc.ThemePreference != pref)
        {
            _doc.ThemePreference = pref;
            await _workspaceRepo.SaveAsync(_doc);
        }
        NotifyAllThemeBrushes();
    }

    public void NotifyAllThemeBrushes()
    {
        OnPropertyChanged(nameof(ThemeDarkBg));
        OnPropertyChanged(nameof(ThemeLightBg));
        OnPropertyChanged(nameof(ThemeSystemBg));
        OnPropertyChanged(nameof(OsOverrideAutoBg));
        OnPropertyChanged(nameof(OsOverrideWindowsBg));
        OnPropertyChanged(nameof(OsOverrideLinuxBg));
        OnPropertyChanged(nameof(VmGuestOsWindowsBg));
        OnPropertyChanged(nameof(VmGuestOsLinuxBg));
        OnPropertyChanged(nameof(ConnectConsoleBg));
        OnPropertyChanged(nameof(ConnectDirectBg));
        OnPropertyChanged(nameof(RailConnectionsBg));
        OnPropertyChanged(nameof(RailDashboardBg));
        OnPropertyChanged(nameof(RailVaultBg));
        OnPropertyChanged(nameof(RailEnginesBg));
        OnPropertyChanged(nameof(RailSettingsBg));
        OnPropertyChanged(nameof(DashboardTabBg));
        OnPropertyChanged(nameof(OnlyRunningBtnBg));
        OnPropertyChanged(nameof(InsSummaryBg));
        OnPropertyChanged(nameof(InsHardwareBg));
        OnPropertyChanged(nameof(InsSnapshotsBg));
        OnPropertyChanged(nameof(ModalRdpBg));
        OnPropertyChanged(nameof(ModalSshBg));
        OnPropertyChanged(nameof(ModalVncBg));
        OnPropertyChanged(nameof(ModalSftpBg));
        OnPropertyChanged(nameof(ModalFtpBg));
        OnPropertyChanged(nameof(ModalPresetIsolatedBg));
        OnPropertyChanged(nameof(ModalPresetWorkBg));
        OnPropertyChanged(nameof(ModalPresetStandardBg));
        OnPropertyChanged(nameof(ConfirmBadgeBg));
        OnPropertyChanged(nameof(ConfirmBadgeFg));
        OnPropertyChanged(nameof(SplitBtnBg));
        OnPropertyChanged(nameof(CpuHealthBg));
        OnPropertyChanged(nameof(CpuHealthFg));
        OnPropertyChanged(nameof(RamHealthBg));
        OnPropertyChanged(nameof(RamHealthFg));
        NotifyPresetBrushesChanged();

        foreach (var n in FilteredNodes) n.RefreshThemeBrushes();
        foreach (var t in OpenTabs) t.RefreshThemeBrushes();
        RebuildVaultDropdownOptions();
    }

    public IBrush SplitBtnBg => IsSplitViewEnabled ? SegSelectedAccentBrush : SegTransparentBrush;

    public string CpuHealthText =>
        CpuRatioPercent >= 85 ? Loc["Health.High"]
        : CpuRatioPercent >= 55 ? Loc["Health.Moderate"]
        : Loc["Health.Good"];

    public IBrush CpuHealthBg =>
        CpuRatioPercent >= 85 ? ThemePalette.PillDangerBg
        : CpuRatioPercent >= 55 ? ThemePalette.PillWarnBg
        : ThemePalette.PillOkBg;

    public IBrush CpuHealthFg =>
        CpuRatioPercent >= 85 ? ThemePalette.PillDangerFg
        : CpuRatioPercent >= 55 ? ThemePalette.PillWarnFg
        : ThemePalette.PillOkFg;

    public string RamHealthText =>
        RamRatioPercent >= 88 ? Loc["Health.High"]
        : RamRatioPercent >= 70 ? Loc["Health.Moderate"]
        : Loc["Health.Good"];

    public IBrush RamHealthBg =>
        RamRatioPercent >= 88 ? ThemePalette.PillDangerBg
        : RamRatioPercent >= 70 ? ThemePalette.PillWarnBg
        : ThemePalette.PillOkBg;

    public IBrush RamHealthFg =>
        RamRatioPercent >= 88 ? ThemePalette.PillDangerFg
        : RamRatioPercent >= 70 ? ThemePalette.PillWarnFg
        : ThemePalette.PillOkFg;

    partial void OnCpuRatioPercentChanged(double value)
    {
        OnPropertyChanged(nameof(CpuHealthText));
        OnPropertyChanged(nameof(CpuHealthBg));
        OnPropertyChanged(nameof(CpuHealthFg));
    }

    partial void OnRamRatioPercentChanged(double value)
    {
        OnPropertyChanged(nameof(RamHealthText));
        OnPropertyChanged(nameof(RamHealthBg));
        OnPropertyChanged(nameof(RamHealthFg));
    }

    partial void OnIsSplitViewEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(SplitBtnBg));
        SyncActiveTabHighlights();
    }

    partial void OnSplitRatioChanged(double value) => SplitLayoutInvalidated?.Invoke();

    public IBrush RailConnectionsBg => CurrentRail == ActiveRailSection.Connections ? SegSelectedAccentBrush : SegTransparentBrush;
    public IBrush RailDashboardBg => CurrentRail == ActiveRailSection.Connections && IsDashboardSelected ? SegSelectedAccentBrush : SegTransparentBrush;
    public IBrush RailVaultBg => CurrentRail == ActiveRailSection.Vault ? SegSelectedAccentBrush : SegTransparentBrush;
    public IBrush RailEnginesBg => CurrentRail == ActiveRailSection.Engines ? SegSelectedAccentBrush : SegTransparentBrush;
    public IBrush RailSettingsBg => CurrentRail == ActiveRailSection.Settings ? SegSelectedAccentBrush : SegTransparentBrush;

    public IBrush LangKoBg => Loc.CurrentCode.StartsWith("ko", StringComparison.OrdinalIgnoreCase) ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush LangEnBg => Loc.CurrentCode.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush LangJaBg => Loc.CurrentCode.StartsWith("ja", StringComparison.OrdinalIgnoreCase) ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush LangZhBg => Loc.CurrentCode.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? SegActiveCardBrush : SegTransparentBrush;

    public IBrush DashboardTabBg => CurrentRail == ActiveRailSection.Connections && IsDashboardSelected ? SegSelectedAccentBrush : SegTransparentBrush;
    public IBrush OnlyRunningBtnBg => OnlyRunningFilter ? SegSelectedAccentBrush : SegTransparentBrush;

    public IBrush InsSummaryBg => CurrentInspectorTab == InspectorTab.Summary ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush InsHardwareBg => CurrentInspectorTab == InspectorTab.Hardware ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush InsSnapshotsBg => CurrentInspectorTab == InspectorTab.Snapshots ? SegActiveCardBrush : SegTransparentBrush;

    public IBrush PresetIsolatedBg => SelectedNode?.Node.SecurityPolicy.Preset == SecurityPreset.Isolated ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush PresetWorkBg => SelectedNode?.Node.SecurityPolicy.Preset == SecurityPreset.Work ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush PresetStandardBg => SelectedNode?.Node.SecurityPolicy.Preset == SecurityPreset.Standard ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush PresetCustomBg => SelectedNode?.Node.SecurityPolicy.Preset == SecurityPreset.Custom ? SegActiveCardBrush : SegTransparentBrush;

    private bool _isSyncingSecurityToggles;
    [ObservableProperty] private LocaleOption? _selectedLocaleOption;
    [ObservableProperty] private bool _isSecurityDetailsOpen;
    [ObservableProperty] private bool _secAllowClipboard = true;
    [ObservableProperty] private bool _secAllowDrives;
    [ObservableProperty] private bool _secAllowUsbDevices;
    [ObservableProperty] private bool _secAllowAudio = true;
    [ObservableProperty] private bool _secAllowMic;
    [ObservableProperty] private bool _secAllowSmartCards;
    [ObservableProperty] private bool _secAllowPrinters;
    [ObservableProperty] private bool _secVerifyIdentity = true;

    public string SecurityDetailsChevron => IsSecurityDetailsOpen ? "▾" : "▸";

    partial void OnIsSecurityDetailsOpenChanged(bool value) =>
        OnPropertyChanged(nameof(SecurityDetailsChevron));

    [RelayCommand]
    private void ToggleSecurityDetails() => IsSecurityDetailsOpen = !IsSecurityDetailsOpen;

    async partial void OnSelectedLocaleOptionChanged(LocaleOption? value)
    {
        if (value is null || string.Equals(Loc.CurrentCode, value.Code, StringComparison.OrdinalIgnoreCase)) return;
        await ChangeLanguageAsync(value.Code);
    }

    partial void OnSecAllowClipboardChanged(bool value) => _ = ApplyCustomSecurityToggleAsync();
    partial void OnSecAllowDrivesChanged(bool value) => _ = ApplyCustomSecurityToggleAsync();
    partial void OnSecAllowUsbDevicesChanged(bool value) => _ = ApplyCustomSecurityToggleAsync();
    partial void OnSecAllowAudioChanged(bool value) => _ = ApplyCustomSecurityToggleAsync();
    partial void OnSecAllowMicChanged(bool value) => _ = ApplyCustomSecurityToggleAsync();
    partial void OnSecAllowSmartCardsChanged(bool value) => _ = ApplyCustomSecurityToggleAsync();
    partial void OnSecAllowPrintersChanged(bool value) => _ = ApplyCustomSecurityToggleAsync();
    partial void OnSecVerifyIdentityChanged(bool value) => _ = ApplyCustomSecurityToggleAsync();

    private void SyncSecurityTogglesFromPolicy(SessionSecurityPolicy p)
    {
        _isSyncingSecurityToggles = true;
        try
        {
            SecAllowClipboard = p.AllowClipboard;
            SecAllowDrives = p.AllowDrives;
            SecAllowUsbDevices = p.AllowUsbDevices;
            SecAllowAudio = p.AllowAudio;
            SecAllowMic = p.AllowAudioRecording;
            SecAllowSmartCards = p.AllowSmartCards;
            SecAllowPrinters = p.AllowPrinters;
            SecVerifyIdentity = p.VerifyServerIdentity;
        }
        finally
        {
            _isSyncingSecurityToggles = false;
        }
    }

    private async Task ApplyCustomSecurityToggleAsync()
    {
        if (_isSyncingSecurityToggles || SelectedNode is null) return;
        var idx = _doc.Connections.FindIndex(c => c.Id == SelectedNode.Id);
        if (idx < 0) return;

        var customPolicy = _doc.Connections[idx].SecurityPolicy with
        {
            Preset = SecurityPreset.Custom,
            AllowClipboard = SecAllowClipboard,
            AllowDrives = SecAllowDrives,
            AllowUsbDevices = SecAllowUsbDevices,
            AllowAudio = SecAllowAudio,
            AllowAudioRecording = SecAllowMic,
            AllowSmartCards = SecAllowSmartCards,
            AllowPrinters = SecAllowPrinters,
            VerifyServerIdentity = SecVerifyIdentity
        };

        var updated = _doc.Connections[idx] with { SecurityPolicy = customPolicy };
        _doc.Connections[idx] = updated;
        await _workspaceRepo.SaveAsync(_doc);
        SelectedNode.UpdateFrom(updated, SelectedNode.LiveResource);
        foreach (var openTab in OpenTabs.Where(t => t.Node.Id == updated.Id))
        {
            openTab.ApplyUpdatedNode(openTab.Node with { SecurityPolicy = customPolicy }, reconnectNow: false);
        }
        NotifyPresetBrushesChanged();
        VdiOverlayStateChanged?.Invoke();
        StatusBanner = $"Updated custom security rules for '{updated.Name}'.";
    }

    private void NotifyPresetBrushesChanged()
    {
        OnPropertyChanged(nameof(PresetIsolatedBg));
        OnPropertyChanged(nameof(PresetWorkBg));
        OnPropertyChanged(nameof(PresetStandardBg));
        OnPropertyChanged(nameof(PresetCustomBg));
    }

    public IBrush ModalPresetIsolatedBg => ConnPresetInput == SecurityPreset.Isolated ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush ModalPresetWorkBg => ConnPresetInput == SecurityPreset.Work ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush ModalPresetStandardBg => ConnPresetInput == SecurityPreset.Standard ? SegActiveCardBrush : SegTransparentBrush;

    public IBrush ModalRdpBg => ConnTransportInput == TransportKind.Rdp ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush ModalSshBg => ConnTransportInput == TransportKind.Ssh ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush ModalVncBg => ConnTransportInput == TransportKind.Vnc ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush ModalSftpBg => ConnTransportInput == TransportKind.Sftp ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush ModalFtpBg => ConnTransportInput == TransportKind.Ftp ? SegActiveCardBrush : SegTransparentBrush;

    public string SelectedLoadSummary => SelectedNode?.LiveResource is { } lr
        ? (lr.State == ResourceState.Running
            ? (lr.Kind == ComputeKind.WslDistro
                ? $"WSL2 · {lr.MemoryAssignedMB / 1024.0:0.1} GB"
                : $"CPU {lr.CpuUsagePercent:0}% · {lr.MemoryAssignedMB / 1024.0:0.1} GB")
            : $"{SelectedNode.StatePillText} · {lr.MemoryAssignedMB / 1024.0:0.1} GB")
        : SelectedNode?.RemoteTelemetry is { } rt
            ? (rt.TotalMemoryGb > 0
                ? $"CPU {rt.CpuPercent:0}% · {rt.UsedMemoryGb:0.1} / {rt.TotalMemoryGb:0.1} GB"
                : $"CPU {rt.CpuPercent:0}%")
            : SelectedNode is not null ? $"{SelectedNode.Node.Host}:{SelectedNode.Node.Port}" : "—";

    public string SelectedSwitchSummary => SelectedNode?.LiveResource?.SwitchOrNetwork ?? SelectedNode?.ProtocolBadge ?? "—";

    public string SelectedUptimeSummary => SelectedNode?.LiveResource is { State: ResourceState.Running } lr && lr.Uptime > TimeSpan.Zero
        ? $"{(int)lr.Uptime.TotalHours:00}:{lr.Uptime.Minutes:00}:{lr.Uptime.Seconds:00}"
        : SelectedNode?.StatePillText ?? "—";

    [RelayCommand]
    private void ChooseModalTransport(TransportKind kind)
    {
        ConnTransportInput = kind;
        ConnPortInput = kind switch
        {
            TransportKind.Rdp => 3389,
            TransportKind.Ssh or TransportKind.Sftp => 22,
            TransportKind.Vnc => 5900,
            TransportKind.Ftp => 21,
            _ => ConnPortInput
        };
    }

    [RelayCommand]
    private void ChooseModalPreset(SecurityPreset preset) => ConnPresetInput = preset;

    partial void OnConnPresetInputChanged(SecurityPreset value)
    {
        OnPropertyChanged(nameof(ModalPresetIsolatedBg));
        OnPropertyChanged(nameof(ModalPresetWorkBg));
        OnPropertyChanged(nameof(ModalPresetStandardBg));
    }

    partial void OnConnTransportInputChanged(TransportKind value)
    {
        OnPropertyChanged(nameof(ModalRdpBg));
        OnPropertyChanged(nameof(ModalSshBg));
        OnPropertyChanged(nameof(ModalVncBg));
        OnPropertyChanged(nameof(ModalSftpBg));
        OnPropertyChanged(nameof(ModalFtpBg));
        OnPropertyChanged(nameof(IsModalSshOrSftp));
    }

    partial void OnEditNodeTransportChanged(TransportKind value) =>
        OnPropertyChanged(nameof(IsSelectedSshOrSftp));

    partial void OnIsInitialLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowInitialLoadingOverlay));
        OnPropertyChanged(nameof(ShowWarmStartupSyncBanner));
    }

    partial void OnIsImmersiveFullScreenChanged(bool value)
    {
        OnPropertyChanged(nameof(IsShellChromeVisible));
        OnPropertyChanged(nameof(IsLeftTreeVisible));
        OnPropertyChanged(nameof(IsRightPaneVisible));
        OnPropertyChanged(nameof(CenterIslandMargin));
        OnPropertyChanged(nameof(IslandCornerRadius));
        OnPropertyChanged(nameof(IslandInnerCornerRadius));
        OnPropertyChanged(nameof(IslandBorderThickness));
        OnPropertyChanged(nameof(BodyMargin));
        OnPropertyChanged(nameof(ShowWarmStartupSyncBanner));
        OnPropertyChanged(nameof(IsSessionTabBarVisible));
        // Transition MainWindow to/from WindowState.FullScreen FIRST so physical monitor bounds are settled before session handles sync!
        ImmersiveFullScreenChanged?.Invoke(value);
        SyncActiveTabHighlights();
        foreach (var tab in OpenTabs)
        {
            tab.Handle?.SetContainerFullScreen(value && ReferenceEquals(tab, ActiveSessionTab));
        }
    }

    partial void OnIsLeftPaneOpenChanged(bool value) => OnPropertyChanged(nameof(IsLeftTreeVisible));
    partial void OnIsRightInspectorOpenChanged(bool value) => OnPropertyChanged(nameof(IsRightPaneVisible));

    [RelayCommand]
    public void EnterSessionFullScreen()
    {
        if (IsImmersiveFullScreen)
        {
            IsImmersiveFullScreen = false;
            return;
        }

        if (ActiveSessionTab is null || IsDashboardSelected) return;

        // Prefer true native monitor fullscreen (with automatic resolution, aspect ratio & DPI sync) on Windows RDP / Hyper-V!
        if (ActiveSessionTab.Handle?.TryEnterNativeFullScreen() == true)
        {
            return;
        }

        // Seamless edge-to-edge immersive fullscreen for VNC, SSH, WSL, SFTP, or Basic-mode fallback
        IsImmersiveFullScreen = true;
    }

    [RelayCommand]
    public void ExitImmersiveFullScreen() => IsImmersiveFullScreen = false;

    private IDisposable BeginBusyScope(string message)
    {
        BusyText = message;
        IsBusy = true;
        StatusBanner = message;
        return new BusyScopeToken(() => IsBusy = false);
    }

    private sealed class BusyScopeToken(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    public bool IsShellChromeVisible => !IsImmersiveFullScreen;
    public bool IsSessionTabBarVisible => IsShellChromeVisible && OpenTabs.Count > 0;
    public bool IsLeftTreeVisible => IsLeftPaneOpen && !IsImmersiveFullScreen;
    public bool IsRightPaneVisible => IsRightInspectorOpen && !IsImmersiveFullScreen;
    public Thickness BodyMargin => IsImmersiveFullScreen ? new Thickness(0) : new Thickness(0, 7, 0, 0);
    public Thickness CenterIslandMargin => !IsImmersiveFullScreen ? new Thickness(0, 0, 8, 8) : new Thickness(0);
    public CornerRadius IslandCornerRadius => !IsImmersiveFullScreen ? new CornerRadius(12) : new CornerRadius(0);
    public CornerRadius IslandInnerCornerRadius => !IsImmersiveFullScreen ? new CornerRadius(11) : new CornerRadius(0);
    public Thickness IslandBorderThickness => !IsImmersiveFullScreen ? new Thickness(1) : new Thickness(0);
    public bool IsConnectionsViewVisible => CurrentRail == ActiveRailSection.Connections;
    public bool IsVaultViewVisible => CurrentRail == ActiveRailSection.Vault;
    public bool IsEnginesViewVisible => CurrentRail == ActiveRailSection.Engines;
    public bool IsSettingsViewVisible => CurrentRail == ActiveRailSection.Settings;
    public bool ShowDashboardCanvas => CurrentRail == ActiveRailSection.Connections && IsDashboardSelected;
    public bool ShowInitialLoadingOverlay => ShowDashboardCanvas && IsInitialLoading && FilteredNodes.Count == 0;
    public bool ShowWarmStartupSyncBanner => IsInitialLoading && FilteredNodes.Count > 0 && IsShellChromeVisible;
    public bool IsAnyModalOpen => IsNewConnectionModalOpen || IsNewVmModalOpen || IsFolderModalOpen || IsExitConfirmModalOpen || IsConfirmModalOpen || IsQuickVaultModalOpen || IsErrorLogModalOpen || PendingElevationPreview is not null;
    public bool ShowSessionCanvas => CurrentRail == ActiveRailSection.Connections && !IsDashboardSelected && ActiveSessionTab is not null && !IsAnyModalOpen;
    public bool ShowSplitRightEmptyState => IsSplitViewEnabled && !IsImmersiveFullScreen && ShowSessionCanvas && RightSplitTab is null;
    public bool HasRecentError => LastDiagnosticError is not null;
    public bool HasNoActiveControlNodes => ActiveControlNodes.Count == 0;
    public string RemoteConsoleToggleLabel => IsRemoteConsoleRunning ? Loc["Action.ForceOff"] : Loc["Remote.EnableToggle"];
    public bool IsInspectorViewingDifferentFromActiveTab =>
        CurrentRail == ActiveRailSection.Connections &&
        !IsDashboardSelected &&
        ActiveSessionTab is not null &&
        SelectedNode is not null &&
        !string.Equals(SelectedNode.Id, ActiveSessionTab.Node.Id, StringComparison.OrdinalIgnoreCase);
    public string InspectorTabMismatchText =>
        ActiveSessionTab is null ? string.Empty : string.Format(Loc["Inspector.DiffFromTab"], ActiveSessionTab.Title);
    public bool HasSelectedVaultCredential => EditNodeCredential is not null;
    public bool HasModalVaultCredential => ConnSelectedCredential is not null;
    public bool HasQuickVaultError => !string.IsNullOrWhiteSpace(QuickVaultError);
    public bool HasConfirmModalDetail => !string.IsNullOrWhiteSpace(ConfirmModalDetail);
    public bool IsConfirmDanger => ConfirmModalTone == ConfirmDialogTone.Danger;
    public Geometry ConfirmModalIcon => ConfirmModalTone == ConfirmDialogTone.Danger ? GeoConfirmDanger : GeoConfirmShield;
    public IBrush ConfirmBadgeBg => ConfirmModalTone switch
    {
        ConfirmDialogTone.Danger => ThemePalette.PillDangerBg,
        ConfirmDialogTone.Primary => ThemePalette.PillPrimaryBg,
        _ => ThemePalette.PillWarnBg
    };
    public IBrush ConfirmBadgeFg => ConfirmModalTone switch
    {
        ConfirmDialogTone.Danger => ThemePalette.PillDangerFg,
        ConfirmDialogTone.Primary => ThemePalette.PillPrimaryFg,
        _ => ThemePalette.PillWarnFg
    };
    public bool IsSummaryTabVisible => CurrentInspectorTab == InspectorTab.Summary;
    public bool IsHardwareTabVisible => CurrentInspectorTab == InspectorTab.Hardware;
    public bool IsSnapshotsTabVisible => CurrentInspectorTab == InspectorTab.Snapshots;
    public bool HasElevationPreview => PendingElevationPreview is not null;
    public bool CanEditSelectedNodeTree => SelectedNode is not null;
    public bool CanEditSelectedVaultAuth => SelectedNode is not null && SelectedNode.Node.Transport != TransportKind.LocalPty;
    public bool CanEditSelectedEndpoint => SelectedNode is not null && SelectedNode.Node.Transport != TransportKind.HyperVConsole && SelectedNode.Node.Transport != TransportKind.LocalPty;
    public bool IsModalSshOrSftp => ConnTransportInput is TransportKind.Ssh or TransportKind.Sftp;
    public bool IsSelectedLinuxVm => SelectedNode is { Node.Transport: TransportKind.HyperVConsole } sel && sel.EffectiveOs == GuestOsKind.Linux;
    public bool IsSelectedHyperVVm => SelectedNode is { Node.Transport: TransportKind.HyperVConsole };
    public bool IsSelectedSshOrSftp =>
        (CanEditSelectedEndpoint && EditNodeTransport is TransportKind.Ssh or TransportKind.Sftp) ||
        (IsSelectedLinuxVm && EditNodePreferDirect);
    public string SelectedGuestIpText => SelectedNode?.LiveResource?.IpAddress ?? Loc["Shell.IpUnknown"];
    public string DirectModeLabel => IsSelectedLinuxVm ? Loc["Shell.Ssh"] : Loc["Shell.RdpDirect"];
    public string DirectModeHint => IsSelectedLinuxVm ? Loc["Shell.SshHint"] : Loc["Shell.RdpHint"];
    public bool ShowConsoleAutoLogonNotice => IsSelectedHyperVVm && !IsSelectedLinuxVm && !EditNodePreferDirect;
    public IBrush ConnectConsoleBg => !EditNodePreferDirect ? SegActiveCardBrush : SegTransparentBrush;
    public IBrush ConnectDirectBg => EditNodePreferDirect ? SegActiveCardBrush : SegTransparentBrush;

    /// <summary>TCP reachability probe for direct VM connections (injectable for tests).</summary>
    public Func<string, int, Task<bool>> PortProbe { get; set; } = IsTcpPortOpenAsync;

    private static async Task<bool> IsTcpPortOpenAsync(string host, int port)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            await client.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void NotifyDirectConnectUi()
    {
        OnPropertyChanged(nameof(IsSelectedLinuxVm));
        OnPropertyChanged(nameof(IsSelectedHyperVVm));
        OnPropertyChanged(nameof(IsSelectedSshOrSftp));
        OnPropertyChanged(nameof(SelectedGuestIpText));
        OnPropertyChanged(nameof(DirectModeLabel));
        OnPropertyChanged(nameof(DirectModeHint));
        OnPropertyChanged(nameof(ShowConsoleAutoLogonNotice));
        OnPropertyChanged(nameof(ConnectConsoleBg));
        OnPropertyChanged(nameof(ConnectDirectBg));
    }

    partial void OnEditNodePreferDirectChanged(bool value) => NotifyDirectConnectUi();

    [RelayCommand]
    private async Task SetSelectedConnectModeAsync(bool preferDirect)
    {
        EditNodePreferDirect = preferDirect;
        if (SelectedNode is null) return;
        var idx = _doc.Connections.FindIndex(c => c.Id == SelectedNode.Id);
        if (idx < 0) return;

        var updated = _doc.Connections[idx] with { PreferDirectConnect = preferDirect };
        _doc.Connections[idx] = updated;
        await _workspaceRepo.SaveAsync(_doc);
        SelectedNode.UpdateFrom(updated, SelectedNode.LiveResource);
    }

    // ==================== Drag & Drop Reordering (Tree Nodes · Folders · Session Tabs) ====================
    private string? EffectiveFolderIdOf(ConnectionNode c)
    {
        if (c.FolderId is not null && _doc.Folders.Any(f => string.Equals(f.Id, c.FolderId, StringComparison.OrdinalIgnoreCase)))
        {
            return c.FolderId;
        }
        return _doc.Folders.OrderBy(f => f.SortOrder).FirstOrDefault()?.Id;
    }

    /// <summary>Moves a tree node into <paramref name="targetFolder"/>, placed before <paramref name="beforeItem"/> (or appended when null).</summary>
    public async Task MoveNodeAsync(NodeItemViewModel item, FolderGroupViewModel targetFolder, NodeItemViewModel? beforeItem)
    {
        if (ReferenceEquals(item, beforeItem)) return;
        var idx = _doc.Connections.FindIndex(c => c.Id == item.Id);
        if (idx < 0) return;

        var moved = _doc.Connections[idx] with { FolderId = targetFolder.Id };
        var siblings = _doc.Connections
            .Where(c => c.Id != item.Id && string.Equals(EffectiveFolderIdOf(c), targetFolder.Id, StringComparison.OrdinalIgnoreCase))
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var insertAt = beforeItem is null ? siblings.Count : siblings.FindIndex(c => c.Id == beforeItem.Id);
        if (insertAt < 0) insertAt = siblings.Count;
        siblings.Insert(insertAt, moved);

        for (var i = 0; i < siblings.Count; i++)
        {
            var connIdx = _doc.Connections.FindIndex(c => c.Id == siblings[i].Id);
            if (connIdx >= 0) _doc.Connections[connIdx] = siblings[i] with { SortOrder = (i + 1) * 10 };
        }

        await _workspaceRepo.SaveAsync(_doc);
        targetFolder.IsExpanded = true;
        RebuildTreeAndFilteredList();
        if (ReferenceEquals(SelectedNode, item)) EditNodeFolder = targetFolder;
        StatusBanner = $"Moved '{item.Name}' to '{targetFolder.Name}'.";
    }

    /// <summary>Finds the folder (1st-level root or 2nd-level subfolder) currently holding <paramref name="item"/>.</summary>
    public FolderGroupViewModel? FindContainingFolder(NodeItemViewModel item)
    {
        foreach (var root in FolderGroups)
        {
            if (root.Items.Contains(item)) return root;
            foreach (var sub in root.SubFolders)
            {
                if (sub.Items.Contains(item)) return sub;
            }
        }
        return null;
    }

    /// <summary>Reorders a folder (and adjusts 1st/2nd-level parent to match <paramref name="beforeFolder"/>'s level, capped at 2 levels).</summary>
    public async Task MoveFolderAsync(FolderGroupViewModel folder, FolderGroupViewModel? beforeFolder)
    {
        if (ReferenceEquals(folder, beforeFolder) || folder.IsPendingCreation) return;
        var self = _doc.Folders.FirstOrDefault(f => f.Id == folder.Id);
        if (self is null) return;

        // Enforce max 2-level hierarchy: a root folder that already contains subfolders stays at root level
        var desiredParentId = folder.SubFolders.Count > 0 ? null : beforeFolder?.Folder.ParentId;
        if (string.Equals(desiredParentId, folder.Id, StringComparison.OrdinalIgnoreCase)) return;

        self = self with { ParentId = desiredParentId };
        var siblings = _doc.Folders
            .Where(f => f.Id != folder.Id && string.Equals(f.ParentId, desiredParentId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.SortOrder)
            .ToList();

        var insertAt = beforeFolder is null ? siblings.Count : siblings.FindIndex(f => f.Id == beforeFolder.Id);
        if (insertAt < 0) insertAt = siblings.Count;
        siblings.Insert(insertAt, self);

        for (var i = 0; i < siblings.Count; i++)
        {
            var fIdx = _doc.Folders.FindIndex(f => f.Id == siblings[i].Id);
            if (fIdx >= 0) _doc.Folders[fIdx] = siblings[i] with { SortOrder = i };
        }

        await _workspaceRepo.SaveAsync(_doc);
        RebuildTreeAndFilteredList();
    }

    /// <summary>Nests a childless folder as a 2nd-level subfolder inside <paramref name="targetRoot"/>.</summary>
    public async Task NestFolderIntoRootAsync(FolderGroupViewModel folder, FolderGroupViewModel targetRoot)
    {
        if (ReferenceEquals(folder, targetRoot) || folder.IsPendingCreation || targetRoot.IsSubFolder || folder.SubFolders.Count > 0)
        {
            return;
        }

        var idx = _doc.Folders.FindIndex(f => f.Id == folder.Id);
        if (idx < 0) return;

        var existingSubs = _doc.Folders.Where(f => string.Equals(f.ParentId, targetRoot.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        var nextOrder = existingSubs.Count > 0 ? existingSubs.Max(f => f.SortOrder) + 1 : 0;
        _doc.Folders[idx] = _doc.Folders[idx] with { ParentId = targetRoot.Id, SortOrder = nextOrder };

        await _workspaceRepo.SaveAsync(_doc);
        targetRoot.IsExpanded = true;
        RebuildTreeAndFilteredList();
    }

    [RelayCommand]
    public async Task PromoteSubFolderToRootAsync(FolderGroupViewModel? sub)
    {
        if (sub is null || !sub.IsSubFolder || sub.IsPendingCreation) return;
        var idx = _doc.Folders.FindIndex(f => f.Id == sub.Id);
        if (idx < 0) return;

        var roots = _doc.Folders.Where(f => string.IsNullOrWhiteSpace(f.ParentId)).ToList();
        var nextOrder = roots.Count > 0 ? roots.Max(f => f.SortOrder) + 1 : 0;
        _doc.Folders[idx] = _doc.Folders[idx] with { ParentId = null, SortOrder = nextOrder };

        await _workspaceRepo.SaveAsync(_doc);
        RebuildTreeAndFilteredList();
    }

    /// <summary>Reorders the visual tab strip only (never touches live session hosts).</summary>
    public void MoveSessionTab(SessionTabViewModel tab, SessionTabViewModel? beforeTab)
    {
        if (ReferenceEquals(tab, beforeTab)) return;
        var from = TabStrip.IndexOf(tab);
        if (from < 0) return;

        var to = beforeTab is null ? TabStrip.Count - 1 : TabStrip.IndexOf(beforeTab);
        if (to < 0) return;
        if (beforeTab is not null && from < to) to--;
        if (to == from) return;

        TabStrip.Move(from, to);
        VdiOverlayStateChanged?.Invoke();
    }

    private void SyncTabStripWithOpenTabs()
    {
        for (var i = TabStrip.Count - 1; i >= 0; i--)
        {
            if (!OpenTabs.Contains(TabStrip[i])) TabStrip.RemoveAt(i);
        }
        foreach (var t in OpenTabs)
        {
            if (!TabStrip.Contains(t)) TabStrip.Add(t);
        }
        OnPropertyChanged(nameof(IsSessionTabBarVisible));
    }

    public MainWorkbenchViewModel(
        WorkspaceRepository workspaceRepo,
        LocalizationService loc,
        IEnumerable<IRuntimeEngine> engines,
        IEnumerable<ISessionViewFactory> sessionFactories,
        IVaultService vault,
        IHostMonitor hostMonitor,
        IElevationService? elevation = null)
    {
        _workspaceRepo = workspaceRepo;
        Loc = loc;
        _engines = engines.ToList();
        _sessionFactories = sessionFactories.ToList();
        _vault = vault;
        _hostMonitor = hostMonitor;
        _elevation = elevation;

        Loc.PropertyChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(Loc));
            NotifyDirectConnectUi();
            RebuildVaultDropdownOptions();
            OnPropertyChanged(nameof(InspectorTabMismatchText));
            OnPropertyChanged(nameof(CpuHealthText));
            OnPropertyChanged(nameof(RamHealthText));
        };
        OpenTabs.CollectionChanged += (_, _) =>
        {
            SyncTabStripWithOpenTabs();
            RefreshDashboardOperationalBoards();
        };
        RebuildVaultDropdownOptions();
        ConfigureRemoteGatewayCallbacks();
    }

    private async Task<ConnectionNode> TryResolveDirectVmNodeAsync(NodeItemViewModel item, ConnectionNode sessionNode, bool isLinux)
    {
        if (isLinux && string.IsNullOrWhiteSpace(sessionNode.Username))
        {
            StatusBanner = $"'{item.Name}': SSH username is not set (Inspector › Vault) — opening Hyper-V console instead.";
            return sessionNode;
        }

        var ip = item.LiveResource?.IpAddress;
        if (string.IsNullOrEmpty(ip))
        {
            // Quick retry for freshly booted guests without stalling UI when KVP is absent
            using var _ = BeginBusyScope($"Waiting for guest IP of '{item.Name}'...");
            int[] retryDelaysMs = [400, 900, 1200];
            foreach (var delayMs in retryDelaysMs)
            {
                await Task.Delay(delayMs);
                await RefreshEnginesAndWorkspaceAsync();
                ip = item.LiveResource?.IpAddress;
                if (!string.IsNullOrEmpty(ip)) break;
            }
        }

        if (string.IsNullOrEmpty(ip))
        {
            StatusBanner = isLinux
                ? $"'{item.Name}': guest IP not found (install hyperv-daemons / hv_kvp_daemon in the guest) — opening Hyper-V console instead."
                : $"'{item.Name}': guest IP not found (VM has no network or integration services are off) — opening Hyper-V console instead.";
            return sessionNode;
        }

        var port = isLinux ? 22 : 3389;
        if (!await PortProbe(ip, port))
        {
            StatusBanner = isLinux
                ? $"'{item.Name}': SSH ({ip}:22) is not reachable — opening Hyper-V console instead."
                : $"'{item.Name}': Remote Desktop is off in the VM ({ip}:3389 closed) — opening Hyper-V console instead (no auto-logon).";
            return sessionNode;
        }

        return sessionNode with
        {
            Transport = isLinux ? TransportKind.Ssh : TransportKind.Rdp,
            Host = ip,
            Port = port
        };
    }

    partial void OnThemeModeChanged(ThemeLayoutMode value)
    {
        OnPropertyChanged(nameof(CenterIslandMargin));
        OnPropertyChanged(nameof(IslandCornerRadius));
    }

    private void SyncActiveTabHighlights()
    {
        var showSession = CurrentRail == ActiveRailSection.Connections && !IsDashboardSelected;
        foreach (var tab in OpenTabs)
        {
            var wasHidden = tab.ViewportSlot == SessionViewportSlot.Hidden;
            var isAct = showSession && ReferenceEquals(tab, ActiveSessionTab);
            tab.IsActive = isAct;

            if (!showSession)
            {
                tab.ViewportSlot = SessionViewportSlot.Hidden;
            }
            else if (!IsSplitViewEnabled || IsImmersiveFullScreen)
            {
                tab.ViewportSlot = isAct ? SessionViewportSlot.Full : SessionViewportSlot.Hidden;
            }
            else
            {
                if (ReferenceEquals(tab, LeftSplitTab))
                {
                    tab.ViewportSlot = SessionViewportSlot.SplitLeft;
                }
                else if (ReferenceEquals(tab, RightSplitTab))
                {
                    tab.ViewportSlot = SessionViewportSlot.SplitRight;
                }
                else
                {
                    tab.ViewportSlot = SessionViewportSlot.Hidden;
                }
            }

            if (IsImmersiveFullScreen)
            {
                tab.Handle?.SetContainerFullScreen(isAct);
            }
            else if (wasHidden && tab.ViewportSlot != SessionViewportSlot.Hidden && tab.AutoSyncResolution && Avalonia.Application.Current is not null)
            {
                var unhiddenTab = tab;
                Dispatcher.UIThread.Post(() =>
                {
                    if (unhiddenTab.ViewportSlot != SessionViewportSlot.Hidden && unhiddenTab.AutoSyncResolution)
                    {
                        unhiddenTab.Handle?.FitResolution();
                    }
                }, DispatcherPriority.Loaded);
            }
        }

        OnPropertyChanged(nameof(ShowSplitRightEmptyState));
        SplitLayoutInvalidated?.Invoke();
    }

    partial void OnCurrentRailChanged(ActiveRailSection value)
    {
        SyncActiveTabHighlights();
        OnPropertyChanged(nameof(IsConnectionsViewVisible));
        OnPropertyChanged(nameof(IsVaultViewVisible));
        OnPropertyChanged(nameof(IsEnginesViewVisible));
        OnPropertyChanged(nameof(IsSettingsViewVisible));
        OnPropertyChanged(nameof(ShowDashboardCanvas));
        OnPropertyChanged(nameof(ShowInitialLoadingOverlay));
        OnPropertyChanged(nameof(ShowSessionCanvas));
        OnPropertyChanged(nameof(RailConnectionsBg));
        OnPropertyChanged(nameof(RailDashboardBg));
        OnPropertyChanged(nameof(RailVaultBg));
        OnPropertyChanged(nameof(RailEnginesBg));
        OnPropertyChanged(nameof(RailSettingsBg));
        OnPropertyChanged(nameof(DashboardTabBg));
        OnPropertyChanged(nameof(IsInspectorViewingDifferentFromActiveTab));
        OnPropertyChanged(nameof(InspectorTabMismatchText));
    }

    partial void OnIsDashboardSelectedChanged(bool value)
    {
        SyncActiveTabHighlights();
        OnPropertyChanged(nameof(RailDashboardBg));
        OnPropertyChanged(nameof(DashboardTabBg));
        OnPropertyChanged(nameof(ShowDashboardCanvas));
        OnPropertyChanged(nameof(ShowSessionCanvas));
        OnPropertyChanged(nameof(IsInspectorViewingDifferentFromActiveTab));
        OnPropertyChanged(nameof(InspectorTabMismatchText));
    }

    partial void OnActiveSessionTabChanged(SessionTabViewModel? value)
    {
        SyncActiveTabHighlights();
        OnPropertyChanged(nameof(ShowSessionCanvas));
        OnPropertyChanged(nameof(IsInspectorViewingDifferentFromActiveTab));
        OnPropertyChanged(nameof(InspectorTabMismatchText));
        VdiOverlayStateChanged?.Invoke();
    }

    partial void OnCurrentInspectorTabChanged(InspectorTab value)
    {
        OnPropertyChanged(nameof(IsSummaryTabVisible));
        OnPropertyChanged(nameof(IsHardwareTabVisible));
        OnPropertyChanged(nameof(IsSnapshotsTabVisible));
        OnPropertyChanged(nameof(InsSummaryBg));
        OnPropertyChanged(nameof(InsHardwareBg));
        OnPropertyChanged(nameof(InsSnapshotsBg));
        if (value == InspectorTab.Snapshots && SelectedNode is not null)
        {
            _ = LoadSnapshotsForSelectedAsync(SelectedNode);
        }
    }

    partial void OnIsNewConnectionModalOpenChanged(bool value)
    {
        if (value && IsImmersiveFullScreen) IsImmersiveFullScreen = false;
        OnPropertyChanged(nameof(IsAnyModalOpen));
        OnPropertyChanged(nameof(ShowSessionCanvas));
    }

    partial void OnIsNewVmModalOpenChanged(bool value)
    {
        if (value && IsImmersiveFullScreen) IsImmersiveFullScreen = false;
        OnPropertyChanged(nameof(IsAnyModalOpen));
        OnPropertyChanged(nameof(ShowSessionCanvas));
    }

    partial void OnIsFolderModalOpenChanged(bool value)
    {
        if (value && IsImmersiveFullScreen) IsImmersiveFullScreen = false;
        OnPropertyChanged(nameof(IsAnyModalOpen));
        OnPropertyChanged(nameof(ShowSessionCanvas));
    }

    partial void OnIsExitConfirmModalOpenChanged(bool value)
    {
        if (value && IsImmersiveFullScreen) IsImmersiveFullScreen = false;
        OnPropertyChanged(nameof(IsAnyModalOpen));
        OnPropertyChanged(nameof(ShowSessionCanvas));
    }

    partial void OnIsConfirmModalOpenChanged(bool value)
    {
        if (value && IsImmersiveFullScreen) IsImmersiveFullScreen = false;
        OnPropertyChanged(nameof(IsAnyModalOpen));
        OnPropertyChanged(nameof(ShowSessionCanvas));
    }

    partial void OnIsQuickVaultModalOpenChanged(bool value)
    {
        if (value && IsImmersiveFullScreen) IsImmersiveFullScreen = false;
        OnPropertyChanged(nameof(IsAnyModalOpen));
        OnPropertyChanged(nameof(ShowSessionCanvas));
    }

    partial void OnIsErrorLogModalOpenChanged(bool value)
    {
        if (value && IsImmersiveFullScreen) IsImmersiveFullScreen = false;
        OnPropertyChanged(nameof(IsAnyModalOpen));
        OnPropertyChanged(nameof(ShowSessionCanvas));
    }

    partial void OnLastDiagnosticErrorChanged(SessionErrorDiagnostic? value) =>
        OnPropertyChanged(nameof(HasRecentError));

    partial void OnConfirmModalDetailChanged(string value) =>
        OnPropertyChanged(nameof(HasConfirmModalDetail));

    partial void OnConfirmModalToneChanged(ConfirmDialogTone value)
    {
        OnPropertyChanged(nameof(IsConfirmDanger));
        OnPropertyChanged(nameof(ConfirmModalIcon));
        OnPropertyChanged(nameof(ConfirmBadgeBg));
        OnPropertyChanged(nameof(ConfirmBadgeFg));
    }

    partial void OnEditNodeCredentialChanged(CredentialMetadata? value)
    {
        OnPropertyChanged(nameof(HasSelectedVaultCredential));
        if (_syncingVaultOption) return;
        _syncingVaultOption = true;
        try
        {
            InspectorVaultOption = FindVaultOptionFor(value);
        }
        finally
        {
            _syncingVaultOption = false;
        }
    }

    partial void OnConnSelectedCredentialChanged(CredentialMetadata? value)
    {
        OnPropertyChanged(nameof(HasModalVaultCredential));
        if (_syncingVaultOption) return;
        _syncingVaultOption = true;
        try
        {
            ModalVaultOption = FindVaultOptionFor(value);
        }
        finally
        {
            _syncingVaultOption = false;
        }
    }

    partial void OnInspectorVaultOptionChanged(VaultDropdownOption? value)
    {
        if (_syncingVaultOption) return;
        if (value is { IsAddNewAction: true })
        {
            RestoreDropdownSelectionAndOpenQuickVault(isModal: false);
            return;
        }

        _syncingVaultOption = true;
        try
        {
            EditNodeCredential = value?.Credential;
        }
        finally
        {
            _syncingVaultOption = false;
        }
    }

    partial void OnModalVaultOptionChanged(VaultDropdownOption? value)
    {
        if (_syncingVaultOption) return;
        if (value is { IsAddNewAction: true })
        {
            RestoreDropdownSelectionAndOpenQuickVault(isModal: true);
            return;
        }

        _syncingVaultOption = true;
        try
        {
            ConnSelectedCredential = value?.Credential;
        }
        finally
        {
            _syncingVaultOption = false;
        }
    }

    private VaultDropdownOption? FindVaultOptionFor(CredentialMetadata? cred) =>
        cred is null ? null : VaultDropdownOptions.FirstOrDefault(o => !o.IsAddNewAction && o.Credential?.Id == cred.Id);

    private void RestoreDropdownSelectionAndOpenQuickVault(bool isModal)
    {
        _syncingVaultOption = true;
        try
        {
            if (isModal) ModalVaultOption = FindVaultOptionFor(ConnSelectedCredential);
            else InspectorVaultOption = FindVaultOptionFor(EditNodeCredential);
        }
        finally
        {
            _syncingVaultOption = false;
        }

        // Also re-notify on next UI turn in case ComboBox selection state was mid-commit when clicked
        Dispatcher.UIThread.Post(() =>
        {
            _syncingVaultOption = true;
            try
            {
                if (isModal)
                {
                    ModalVaultOption = FindVaultOptionFor(ConnSelectedCredential);
                    OnPropertyChanged(nameof(ModalVaultOption));
                }
                else
                {
                    InspectorVaultOption = FindVaultOptionFor(EditNodeCredential);
                    OnPropertyChanged(nameof(InspectorVaultOption));
                }
            }
            finally
            {
                _syncingVaultOption = false;
            }
        }, DispatcherPriority.Input);

        if (isModal) OpenQuickVaultForModal();
        else OpenQuickVaultForInspector();
    }

    partial void OnQuickVaultErrorChanged(string value) =>
        OnPropertyChanged(nameof(HasQuickVaultError));

    async partial void OnConfirmCloseSingleTabChanged(bool value)
    {
        if (_doc.ConfirmCloseSingleTab != value)
        {
            _doc.ConfirmCloseSingleTab = value;
            await _workspaceRepo.SaveAsync(_doc);
        }
    }

    async partial void OnAutoCloseTabOnCleanExitChanged(bool value)
    {
        if (_doc.AutoCloseTabOnCleanExit != value)
        {
            _doc.AutoCloseTabOnCleanExit = value;
            await _workspaceRepo.SaveAsync(_doc);
        }
    }

    async partial void OnConfirmCloseWithActiveSessionsChanged(bool value)
    {
        if (_doc.ConfirmCloseWithActiveSessions != value)
        {
            _doc.ConfirmCloseWithActiveSessions = value;
            await _workspaceRepo.SaveAsync(_doc);
        }
    }

    async partial void OnBlinkTerminalCursorChanged(bool value)
    {
        TerminalCursorBlinkChanged?.Invoke(value);
        if (_doc.BlinkTerminalCursor != value)
        {
            _doc.BlinkTerminalCursor = value;
            await _workspaceRepo.SaveAsync(_doc);
        }
    }

    async partial void OnEnableTailscaleConsoleOnLaunchChanged(bool value)
    {
        if (_doc.EnableTailscaleConsoleOnLaunch != value)
        {
            _doc.EnableTailscaleConsoleOnLaunch = value;
            await _workspaceRepo.SaveAsync(_doc);
        }
    }

    partial void OnIsRemoteConsoleRunningChanged(bool value) =>
        OnPropertyChanged(nameof(RemoteConsoleToggleLabel));

    public void RequestExitConfirmation()
    {
        DontAskExitConfirmAgain = false;
        IsExitConfirmModalOpen = true;
    }

    [RelayCommand]
    private void CancelExitConfirmation() => IsExitConfirmModalOpen = false;

    [RelayCommand]
    private async Task ConfirmCloseAllTabsAndExitAsync()
    {
        IsExitConfirmModalOpen = false;
        if (DontAskExitConfirmAgain)
        {
            ConfirmCloseWithActiveSessions = false;
            _doc.ConfirmCloseWithActiveSessions = false;
            await _workspaceRepo.SaveAsync(_doc);
        }

        foreach (var tab in OpenTabs.ToList())
        {
            tab.Dispose();
        }
        OpenTabs.Clear();
        ConfirmedWindowExitRequested?.Invoke();
    }

    [RelayCommand]
    private async Task ImportUserSshConfigAsync()
    {
        if (SshConfigReader is null) return;
        try
        {
            var entries = SshConfigReader();
            if (entries.Count == 0)
            {
                StatusBanner = "No importable hosts found in ~/.ssh/config.";
                return;
            }

            var folderId = _doc.Folders.FirstOrDefault(f => f.Id == "fld-servers")?.Id ?? _doc.Folders.FirstOrDefault()?.Id;
            var added = 0;
            foreach (var e in entries)
            {
                var exists = _doc.Connections.Any(c =>
                    c.Transport == TransportKind.Ssh &&
                    string.Equals(c.Name, e.Alias, StringComparison.OrdinalIgnoreCase));
                if (exists) continue;

                _doc.Connections.Add(new ConnectionNode
                {
                    Name = e.Alias,
                    FolderId = folderId,
                    Transport = TransportKind.Ssh,
                    Host = e.HostName,
                    Port = e.Port,
                    Username = e.User,
                    PrivateKeyPath = e.IdentityFile,
                    SecurityPolicy = SessionSecurityPolicy.FromPreset(SecurityPreset.Standard)
                });
                added++;
            }

            if (added > 0)
            {
                await _workspaceRepo.SaveAsync(_doc);
                await RefreshEnginesAndWorkspaceAsync();
            }

            StatusBanner = $"Imported {added} SSH host(s) from ~/.ssh/config.";
        }
        catch (Exception ex)
        {
            StatusBanner = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    partial void OnPendingElevationPreviewChanged(ElevatedScriptPreview? value)
    {
        OnPropertyChanged(nameof(HasElevationPreview));
        OnPropertyChanged(nameof(IsAnyModalOpen));
        OnPropertyChanged(nameof(ShowSessionCanvas));
    }

    partial void OnSearchQueryChanged(string value) => RebuildTreeAndFilteredList();
    partial void OnOnlyRunningFilterChanged(bool value) { OnPropertyChanged(nameof(OnlyRunningBtnBg)); RebuildTreeAndFilteredList(); }

    partial void OnSelectedNodeChanged(NodeItemViewModel? oldValue, NodeItemViewModel? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null)
        {
            newValue.IsSelected = true;
            EditCpuCores = newValue.LiveResource?.CpuCores > 0 ? newValue.LiveResource.CpuCores : 4;
            EditMemoryMb = newValue.LiveResource?.MemoryAssignedMB > 0 ? newValue.LiveResource.MemoryAssignedMB : 4096;
            EditNodeName = newValue.Node.Name;
            EditNodeFolder = AssignableFolders.FirstOrDefault(g => g.Id == newValue.Node.FolderId) ?? AssignableFolders.FirstOrDefault();
            EditNodeTransport = newValue.Node.Transport;
            EditNodeHost = newValue.Node.Host;
            EditNodePort = newValue.Node.Port;
            EditNodeUsername = newValue.Node.Username ?? string.Empty;
            EditNodePrivateKeyPath = newValue.Node.PrivateKeyPath ?? string.Empty;
            EditNodeCredential = Credentials.FirstOrDefault(c => c.Id == newValue.Node.CredentialId);
            EditNodeOsOverride = newValue.Node.OsOverride;
            EditNodePreferDirect = newValue.Node.PreferDirectConnect;
            NotifyDirectConnectUi();
            SyncSecurityTogglesFromPolicy(newValue.Node.SecurityPolicy);
            OnPropertyChanged(nameof(CanEditSelectedNodeTree));
            OnPropertyChanged(nameof(CanEditSelectedVaultAuth));
            OnPropertyChanged(nameof(CanEditSelectedEndpoint));
            OnPropertyChanged(nameof(IsSelectedSshOrSftp));
            NotifyPresetBrushesChanged();
            OnPropertyChanged(nameof(SelectedLoadSummary));
            OnPropertyChanged(nameof(SelectedSwitchSummary));
            OnPropertyChanged(nameof(SelectedUptimeSummary));
            if (CurrentInspectorTab == InspectorTab.Snapshots)
            {
                _ = LoadSnapshotsForSelectedAsync(newValue);
            }
        }
        else
        {
            SelectedSnapshots.Clear();
        }
        OnPropertyChanged(nameof(IsInspectorViewingDifferentFromActiveTab));
        OnPropertyChanged(nameof(InspectorTabMismatchText));
    }

    public async Task InitializeAsync(bool startBackgroundLoops = true, CancellationToken ct = default)
    {
        IsInitialLoading = true;
        var trackedInitialSync = false;
        try
        {
            _doc = await _workspaceRepo.LoadAsync(ct);
            if (!string.Equals(_doc.Language, "auto", StringComparison.OrdinalIgnoreCase) || Loc.IsAutoMode)
            {
                Loc.SetLanguage(_doc.Language);
            }
            SelectedLocaleOption = AvailableLocales.FirstOrDefault(l => string.Equals(l.Code, Loc.CurrentCode, StringComparison.OrdinalIgnoreCase))
                                   ?? AvailableLocales.FirstOrDefault();
            ThemeMode = ThemeLayoutMode.ArcFloating;
            ThemePreference = _doc.ThemePreference;
            ThemePreferenceChanged?.Invoke(ThemePreference);
            NotifyAllThemeBrushes();
            ConfirmCloseWithActiveSessions = _doc.ConfirmCloseWithActiveSessions;
            ConfirmCloseSingleTab = _doc.ConfirmCloseSingleTab;
            AutoCloseTabOnCleanExit = _doc.AutoCloseTabOnCleanExit;
            BlinkTerminalCursor = _doc.BlinkTerminalCursor;
            TerminalCursorBlinkChanged?.Invoke(BlinkTerminalCursor);
            RemoteConsolePort = Math.Clamp(_doc.RemoteConsolePort, 1024, 65535);
            EnableTailscaleConsoleOnLaunch = _doc.EnableTailscaleConsoleOnLaunch;
            SyncRemoteGatewayStatusFields();
            if (EnableTailscaleConsoleOnLaunch && !IsRemoteConsoleRunning)
            {
                StartRemoteConsoleInternal();
            }

            SyncVaultFlags();
            SyncCredentialsList();
            SyncProxmoxClustersFromDoc();

            // 1. Render saved workspace folders & hosts IMMEDIATELY (< 25ms, zero engine wait!)
            if (_engines.Count > 0)
            {
                NodeItemViewModel.BeginInitialEngineSync();
                trackedInitialSync = true;
            }
            RebuildTreeAndFilteredList();
            OnPropertyChanged(nameof(ShowInitialLoadingOverlay));
            OnPropertyChanged(nameof(ShowWarmStartupSyncBanner));

            // 2. Discover all runtime engines & sample host telemetry IN PARALLEL off the UI thread!
            using var syncScope = BeginBusyScope(Loc["Boot.LoadingTitle"]);
            await Task.WhenAll(
                RefreshEnginesAndWorkspaceAsync(ct),
                SampleTelemetryOnceAsync(ct));
            StatusBanner = "Ready";
        }
        finally
        {
            if (trackedInitialSync)
            {
                NodeItemViewModel.EndInitialEngineSync();
            }
            IsInitialLoading = false;
            foreach (var n in _nodeVmById.Values)
            {
                n.NotifySyncStateChanged();
            }
        }

        if (startBackgroundLoops) { StartBackgroundTelemetryLoop(); }
    }

    [RelayCommand]
    private void ToggleLeftPane() => IsLeftPaneOpen = !IsLeftPaneOpen;

    [RelayCommand]
    private void ToggleRightInspector() => IsRightInspectorOpen = !IsRightInspectorOpen;

    [RelayCommand]
    private void ToggleSplitView()
    {
        if (IsSplitViewEnabled)
        {
            ExitSplitView();
            return;
        }

        if (ActiveSessionTab is null && TabStrip.Count > 0)
        {
            SelectSessionTab(TabStrip[0]);
        }
        if (ActiveSessionTab is null) return;

        CurrentRail = ActiveRailSection.Connections;
        IsDashboardSelected = false;
        LeftSplitTab = ActiveSessionTab;
        RightSplitTab = TabStrip.FirstOrDefault(t => !ReferenceEquals(t, LeftSplitTab));
        SecondarySplitTab = RightSplitTab;
        IsSplitViewEnabled = true;
        SyncActiveTabHighlights();
    }

    [RelayCommand]
    public void ExitSplitView()
    {
        if (!IsSplitViewEnabled) return;
        var keepActive = ActiveSessionTab ?? LeftSplitTab ?? RightSplitTab;
        LeftSplitTab = null;
        RightSplitTab = null;
        SecondarySplitTab = null;
        IsSplitViewEnabled = false;
        if (keepActive is not null && OpenTabs.Contains(keepActive))
        {
            SelectSessionTab(keepActive);
        }
        SyncActiveTabHighlights();
    }

    [RelayCommand]
    public void SwapSplitPanes()
    {
        if (!IsSplitViewEnabled) return;
        (LeftSplitTab, RightSplitTab) = (RightSplitTab, LeftSplitTab);
        if (LeftSplitTab is null && RightSplitTab is not null)
        {
            LeftSplitTab = RightSplitTab;
            RightSplitTab = null;
        }
        SecondarySplitTab = RightSplitTab;
        SyncActiveTabHighlights();
    }

    public void PlaceTabInSplitSlot(SessionTabViewModel tab, bool rightSide)
    {
        if (!OpenTabs.Contains(tab)) return;
        CurrentRail = ActiveRailSection.Connections;
        IsDashboardSelected = false;

        if (!IsSplitViewEnabled)
        {
            var other = ActiveSessionTab is not null && !ReferenceEquals(ActiveSessionTab, tab)
                ? ActiveSessionTab
                : TabStrip.FirstOrDefault(t => !ReferenceEquals(t, tab));

            if (other is null)
            {
                // Single tab open: place existing tab on Left and expose Right split picker!
                LeftSplitTab = tab;
                RightSplitTab = null;
            }
            else if (rightSide)
            {
                LeftSplitTab = other;
                RightSplitTab = tab;
            }
            else
            {
                LeftSplitTab = tab;
                RightSplitTab = other;
            }
            IsSplitViewEnabled = true;
        }
        else
        {
            if (rightSide)
            {
                if (ReferenceEquals(LeftSplitTab, tab))
                {
                    var alt = RightSplitTab ?? TabStrip.FirstOrDefault(t => !ReferenceEquals(t, tab));
                    if (alt is not null)
                    {
                        LeftSplitTab = alt;
                        RightSplitTab = tab;
                    }
                }
                else
                {
                    RightSplitTab = tab;
                }
            }
            else
            {
                if (ReferenceEquals(RightSplitTab, tab))
                {
                    var alt = LeftSplitTab ?? TabStrip.FirstOrDefault(t => !ReferenceEquals(t, tab));
                    LeftSplitTab = tab;
                    RightSplitTab = ReferenceEquals(alt, tab) ? null : alt;
                }
                else
                {
                    LeftSplitTab = tab;
                }
            }
        }

        SecondarySplitTab = RightSplitTab;
        SelectSessionTab(tab);
        SyncActiveTabHighlights();
    }

    public async Task OpenNodeInSplitSlotAsync(NodeItemViewModel node, bool rightSide)
    {
        var created = await ConnectNodeCoreAsync(node, forceNewTab: true, autoSelectCreated: false);
        if (created is not null)
        {
            PlaceTabInSplitSlot(created, rightSide);
        }
    }

    [RelayCommand]
    public async Task DuplicateSessionTabAsync(SessionTabViewModel? sourceTab)
    {
        var target = sourceTab ?? ActiveSessionTab;
        if (target is null) return;
        var nodeVm = GetNodeVmForTab(target) ?? new NodeItemViewModel(target.Node);
        await ConnectNodeCoreAsync(nodeVm, forceNewTab: true, autoSelectCreated: true);
    }

    [RelayCommand]
    public async Task DuplicateActiveTabToRightSplitAsync()
    {
        var baseTab = LeftSplitTab ?? ActiveSessionTab;
        if (baseTab is null) return;
        var nodeVm = GetNodeVmForTab(baseTab) ?? new NodeItemViewModel(baseTab.Node);
        var created = await ConnectNodeCoreAsync(nodeVm, forceNewTab: true, autoSelectCreated: false);
        if (created is not null)
        {
            PlaceTabInSplitSlot(created, rightSide: true);
        }
    }

    [RelayCommand]
    public async Task OpenPowerShellInRightSplitAsync()
    {
        var localNode = new ConnectionNode
        {
            Id = $"local-ps-{Guid.NewGuid():N}",
            Name = $"PowerShell ({HostMachineName})",
            Transport = TransportKind.LocalPty,
            Host = "localhost",
            Port = 0,
            SecurityPolicy = SessionSecurityPolicy.FromPreset(SecurityPreset.Standard)
        };
        var created = await ConnectNodeCoreAsync(new NodeItemViewModel(localNode), forceNewTab: true, autoSelectCreated: false);
        if (created is not null)
        {
            PlaceTabInSplitSlot(created, rightSide: true);
        }
    }

    [RelayCommand]
    private async Task SwitchThemeModeAsync()
    {
        ThemeMode = ThemeMode == ThemeLayoutMode.ArcFloating
            ? ThemeLayoutMode.LinearFlat
            : ThemeLayoutMode.ArcFloating;
        _doc.ThemeMode = ThemeMode;
        await _workspaceRepo.SaveAsync(_doc);
    }

    [RelayCommand]
    private async Task ChangeLanguageAsync(string langCode)
    {
        Loc.SetLanguage(langCode);
        _doc.Language = langCode;
        var matched = AvailableLocales.FirstOrDefault(l => string.Equals(l.Code, Loc.CurrentCode, StringComparison.OrdinalIgnoreCase));
        if (matched is not null && !ReferenceEquals(SelectedLocaleOption, matched))
        {
            SelectedLocaleOption = matched;
        }
        OnPropertyChanged(nameof(LangKoBg));
        OnPropertyChanged(nameof(LangEnBg));
        OnPropertyChanged(nameof(LangJaBg));
        OnPropertyChanged(nameof(LangZhBg));
        OnPropertyChanged(nameof(CpuHealthText));
        OnPropertyChanged(nameof(RamHealthText));
        OnPropertyChanged(nameof(RemoteConsoleToggleLabel));
        OnPropertyChanged(nameof(InspectorTabMismatchText));
        OnPropertyChanged(nameof(SelectedLoadSummary));
        OnPropertyChanged(nameof(SelectedUptimeSummary));
        foreach (var n in _nodeVmById.Values) n.RefreshLocalizedTexts();
        foreach (var t in OpenTabs) t.RefreshLocalizedTexts();
        RebuildVaultDropdownOptions();
        SyncRemoteGatewayStatusFields();
        VdiOverlayStateChanged?.Invoke();
        await _workspaceRepo.SaveAsync(_doc);
    }

    [RelayCommand]
    private void ShowConnectionsRail() => CurrentRail = ActiveRailSection.Connections;

    [RelayCommand]
    private void ShowVaultRail()
    {
        SyncVaultFlags();
        CurrentRail = ActiveRailSection.Vault;
    }

    [RelayCommand]
    private async Task ShowEnginesRailAsync()
    {
        CurrentRail = ActiveRailSection.Engines;
        await RefreshDiagnosticsAndSwitchesAsync();
    }

    [RelayCommand]
    private void ShowSettingsRail() => CurrentRail = ActiveRailSection.Settings;

    [RelayCommand]
    private void SelectDashboard()
    {
        IsImmersiveFullScreen = false;
        CurrentRail = ActiveRailSection.Connections;
        IsDashboardSelected = true;
        foreach (var t in OpenTabs) t.IsActive = false;
    }

    [RelayCommand]
    private void SelectSessionTab(SessionTabViewModel? tab)
    {
        if (tab is null) return;
        CurrentRail = ActiveRailSection.Connections;
        IsDashboardSelected = false;

        if (IsSplitViewEnabled && !ReferenceEquals(tab, LeftSplitTab) && !ReferenceEquals(tab, RightSplitTab))
        {
            if (LeftSplitTab is null)
            {
                LeftSplitTab = tab;
            }
            else if (RightSplitTab is null || ReferenceEquals(ActiveSessionTab, RightSplitTab))
            {
                RightSplitTab = tab;
            }
            else
            {
                LeftSplitTab = tab;
            }
            SecondarySplitTab = RightSplitTab;
        }

        ActiveSessionTab = tab;
        SyncActiveTabHighlights();

        // Automatically keep Right Inspector synced to the newly selected session tab!
        if (_nodeVmById.TryGetValue(tab.Node.Id, out var matchedNodeVm))
        {
            SelectedNode = matchedNodeVm;
        }
    }

    [RelayCommand]
    private void SyncInspectorToActiveTab()
    {
        if (ActiveSessionTab is not null && _nodeVmById.TryGetValue(ActiveSessionTab.Node.Id, out var matchedNodeVm))
        {
            SelectedNode = matchedNodeVm;
        }
    }

    [RelayCommand]
    private void CloseSessionTab(SessionTabViewModel? tab)
    {
        if (tab is null) return;
        var wasActive = ReferenceEquals(ActiveSessionTab, tab);
        var stripIndex = TabStrip.IndexOf(tab);

        OpenTabs.Remove(tab);
        tab.Dispose();

        if (IsSplitViewEnabled)
        {
            if (ReferenceEquals(LeftSplitTab, tab))
            {
                var replacement = TabStrip.FirstOrDefault(t => !ReferenceEquals(t, RightSplitTab));
                if (replacement is not null)
                {
                    LeftSplitTab = replacement;
                }
                else if (RightSplitTab is not null)
                {
                    LeftSplitTab = RightSplitTab;
                    RightSplitTab = null;
                    IsSplitViewEnabled = false;
                }
                else
                {
                    LeftSplitTab = null;
                    IsSplitViewEnabled = false;
                }
            }
            else if (ReferenceEquals(RightSplitTab, tab))
            {
                var replacement = TabStrip.FirstOrDefault(t => !ReferenceEquals(t, LeftSplitTab));
                if (replacement is not null)
                {
                    RightSplitTab = replacement;
                }
                else
                {
                    RightSplitTab = null;
                    IsSplitViewEnabled = false;
                }
            }
            SecondarySplitTab = RightSplitTab;
        }
        else if (ReferenceEquals(SecondarySplitTab, tab))
        {
            SecondarySplitTab = null;
        }

        if (wasActive)
        {
            var next = IsSplitViewEnabled
                ? (LeftSplitTab ?? RightSplitTab)
                : (TabStrip.Count > 0 ? TabStrip[Math.Clamp(stripIndex, 0, TabStrip.Count - 1)] : null);

            if (next is not null)
            {
                SelectSessionTab(next);
            }
            else
            {
                if (IsImmersiveFullScreen)
                {
                    IsImmersiveFullScreen = false;
                }
                SelectDashboard();
            }
        }
        else
        {
            SyncActiveTabHighlights();
            if (OpenTabs.Count == 0 && IsImmersiveFullScreen)
            {
                IsImmersiveFullScreen = false;
            }
        }

        VdiOverlayStateChanged?.Invoke();
    }

    [RelayCommand]
    private void SelectNode(NodeItemViewModel? item)
    {
        if (item is not null) SelectedNode = item;
    }

    [RelayCommand]
    private void ToggleRunningOnly() => OnlyRunningFilter = !OnlyRunningFilter;

    [RelayCommand]
    private void ShowSummaryInspector() => CurrentInspectorTab = InspectorTab.Summary;

    [RelayCommand]
    private void ShowHardwareInspector() => CurrentInspectorTab = InspectorTab.Hardware;

    [RelayCommand]
    private void ShowSnapshotsInspector() => CurrentInspectorTab = InspectorTab.Snapshots;

    [RelayCommand]
    public async Task RefreshAllAsync()
    {
        using var _ = BeginBusyScope("Refreshing workspace...");
        await RefreshEnginesAndWorkspaceAsync();
        if (CurrentRail == ActiveRailSection.Engines)
        {
            await RefreshDiagnosticsAndSwitchesAsync();
        }
        StatusBanner = "Workspace refreshed.";
    }

    [RelayCommand]
    public Task ConnectNodeAsync(NodeItemViewModel? target) =>
        ConnectNodeCoreAsync(target, forceNewTab: false, autoSelectCreated: true);

    [RelayCommand]
    public Task ConnectNodeNewTabAsync(NodeItemViewModel? target) =>
        ConnectNodeCoreAsync(target, forceNewTab: true, autoSelectCreated: true);

    private async Task<SessionTabViewModel?> ConnectNodeCoreAsync(
        NodeItemViewModel? target,
        bool forceNewTab,
        bool autoSelectCreated)
    {
        var item = target ?? SelectedNode;
        if (item is null) return null;
        SelectedNode = item;

        // Hyper-V VMBus Console (2179 without PreferDirectConnect) is strictly single-seat in vmms.exe
        // (connecting a 2nd 2179 socket drops the 1st). All network/shell protocols (SSH, RDP, SFTP, FTP, VNC, LocalPty, Direct VM)
        // support opening multiple numbered session tabs (#2, #3...) concurrently!
        var isRawSingleSeatConsole = item.Node.Transport == TransportKind.HyperVConsole && !item.Node.PreferDirectConnect;
        if (isRawSingleSeatConsole && !forceNewTab)
        {
            var existingConsole = OpenTabs.FirstOrDefault(t => t.Node.Id == item.Node.Id);
            if (existingConsole is not null)
            {
                if (autoSelectCreated) SelectSessionTab(existingConsole);
                return existingConsole;
            }
        }

        try
        {
            // Wake-on-Connect for managed VMs/containers
            if (item.Node.Runtime is { AutoStartOnConnect: true } rt &&
                item.LiveResource is { State: ResourceState.Off or ResourceState.Saved or ResourceState.Paused })
            {
                var eng = FindEngine(rt.EngineId);
                if (eng is not null)
                {
                    using var actScope = item.BeginActivity(Loc["State.Starting"]);
                    using var bootScope = BeginBusyScope($"{Loc["State.Starting"]}: {item.Name}...");
                    await eng.StartAsync(rt.ResourceId);
                    await Task.Delay(1200);
                    await RefreshEnginesAndWorkspaceAsync();
                }
            }

            // Record recent launch timestamp for Quick Launch board
            var connIdx = _doc.Connections.FindIndex(c => c.Id == item.Node.Id);
            if (connIdx >= 0)
            {
                var stamped = _doc.Connections[connIdx] with { LastConnectedAt = DateTimeOffset.UtcNow };
                _doc.Connections[connIdx] = stamped;
                item.UpdateFrom(stamped, item.LiveResource);
                _ = _workspaceRepo.SaveAsync(_doc);
                RefreshDashboardOperationalBoards();
            }

            string? secret = null;
            if (!string.IsNullOrWhiteSpace(item.Node.CredentialId))
            {
                secret = await _vault.GetSecretAsync(item.Node.CredentialId);
            }

            // Session-time node: carry the Vault credential's username when the node itself has none,
            // so RDP / Hyper-V Enhanced auto-logon and SSH always receive a complete username + secret pair.
            var sessionNode = item.Node;
            if (string.IsNullOrWhiteSpace(sessionNode.Username) &&
                _doc.Credentials.FirstOrDefault(c => c.Id == sessionNode.CredentialId)?.Username is { Length: > 0 } credUser)
            {
                sessionNode = sessionNode with { Username = credUser };
            }

            // Hyper-V VM 'direct connect': Linux → VDesk SSH terminal (22), Windows → direct RDP (3389) with real Vault auto-logon.
            // Falls back to the 2179 console whenever the guest IP is unknown or the guest port is closed.
            string? directFallbackNote = null;
            if (sessionNode.Transport == TransportKind.HyperVConsole && sessionNode.PreferDirectConnect)
            {
                sessionNode = await TryResolveDirectVmNodeAsync(item, sessionNode, isLinux: item.EffectiveOs == GuestOsKind.Linux);
                if (sessionNode.Transport == TransportKind.HyperVConsole)
                {
                    directFallbackNote = StatusBanner; // keep the "why it fell back to console" reason visible
                    if (!forceNewTab)
                    {
                        var existingFallback = OpenTabs.FirstOrDefault(t => t.Node.Id == item.Node.Id);
                        if (existingFallback is not null)
                        {
                            if (autoSelectCreated) SelectSessionTab(existingFallback);
                            return existingFallback;
                        }
                    }
                }
            }

            var usedInstances = OpenTabs
                .Where(t => string.Equals(t.Node.Id, item.Node.Id, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.InstanceNumber)
                .ToHashSet();
            var nextInstanceNumber = 1;
            while (usedInstances.Contains(nextInstanceNumber)) nextInstanceNumber++;

            var factory = _sessionFactories.FirstOrDefault(f => f.CanHandle(sessionNode.Transport));
            ISessionControlHandle? handle = null;
            var initialStatus = item.Node.Transport == TransportKind.HyperVConsole && sessionNode.Transport != TransportKind.HyperVConsole
                ? $"{(sessionNode.Transport == TransportKind.Ssh ? "SSH" : "RDP")} · {sessionNode.Host}:{sessionNode.Port}"
                : $"{item.ProtocolBadge} · {sessionNode.Host}:{sessionNode.Port}";

            SessionTabViewModel? createdTab = null;
            if (factory is not null)
            {
                handle = factory.CreateSession(sessionNode, secret, msg =>
                {
                    if (createdTab is not null)
                    {
                        Dispatcher.UIThread.Post(() => createdTab.StatusText = msg);
                    }
                });

                // Linux Hyper-V VMs do not run Windows RDP Enhanced Session out of the box —
                // start directly in Hyper-V Basic Console mode so connection succeeds immediately with zero 0x904 error!
                if (handle is not null &&
                    sessionNode.Transport == TransportKind.HyperVConsole &&
                    item.EffectiveOs == GuestOsKind.Linux)
                {
                    handle.UseEnhancedMode = false;
                }
            }
            else
            {
                initialStatus = $"{item.ProtocolBadge} transport module will attach in the next step ({sessionNode.Host}:{sessionNode.Port}).";
            }

            createdTab = new SessionTabViewModel(sessionNode, handle, initialStatus)
            {
                InstanceNumber = nextInstanceNumber,
                OnRemoteTelemetry = tel =>
                {
                    if (_nodeVmById.TryGetValue(item.Node.Id, out var targetVm))
                    {
                        targetVm.RemoteTelemetry = tel;
                        if (ReferenceEquals(SelectedNode, targetVm))
                        {
                            OnPropertyChanged(nameof(SelectedLoadSummary));
                        }
                    }
                },
                OnErrorReported = diag => LastDiagnosticError = diag,
                OnStatusUpdated = () => VdiOverlayStateChanged?.Invoke(),
                OnTabDisposed = () =>
                {
                    if (_nodeVmById.TryGetValue(item.Node.Id, out var targetVm) &&
                        !OpenTabs.Any(t => t.Node.Id == item.Node.Id))
                    {
                        targetVm.RemoteTelemetry = null;
                        if (ReferenceEquals(SelectedNode, targetVm))
                        {
                            OnPropertyChanged(nameof(SelectedLoadSummary));
                        }
                    }
                }
            };
            if (handle is not null)
            {
                var boundTab = createdTab;
                handle.ExitedCleanly += () =>
                {
                    if (!AutoCloseTabOnCleanExit) return;
                    void CloseAndRefresh()
                    {
                        if (OpenTabs.Contains(boundTab))
                        {
                            CloseSessionTab(boundTab);
                            StatusBanner = $"Closed '{boundTab.Title}' (session ended).";
                            _ = RefreshEnginesAndWorkspaceAsync();
                        }
                    }

                    if (_pollCts is null || Dispatcher.UIThread.CheckAccess()) CloseAndRefresh();
                    else Dispatcher.UIThread.Post(CloseAndRefresh);
                };
            }
            OpenTabs.Add(createdTab);
            if (autoSelectCreated)
            {
                SelectSessionTab(createdTab);
            }
            StatusBanner = directFallbackNote ?? $"Opened session tab: {createdTab.Title}";
            return createdTab;
        }
        catch (VaultLockedException)
        {
            StatusBanner = "Vault is locked. Unlock with your Master Password in the Vault tab first.";
            ShowVaultRail();
            return null;
        }
        catch (Exception ex)
        {
            var safe = SecurityValidator.RedactSensitiveText(ex.Message);
            StatusBanner = $"Connection error: {safe}";
            LastDiagnosticError = SessionErrorDiagnostic.FromException(Loc["Error.ConnectFailedTitle"], item.Node, ex);
            return null;
        }
    }

    [RelayCommand]
    private async Task SetSelectedSecurityPresetAsync(SecurityPreset preset)
    {
        if (SelectedNode is null) return;
        var idx = _doc.Connections.FindIndex(c => c.Id == SelectedNode.Id);
        if (idx < 0) return;

        SessionSecurityPolicy nextPolicy;
        if (preset == SecurityPreset.Custom)
        {
            IsSecurityDetailsOpen = true;
            nextPolicy = _doc.Connections[idx].SecurityPolicy with { Preset = SecurityPreset.Custom };
        }
        else
        {
            nextPolicy = SessionSecurityPolicy.FromPreset(preset);
            SyncSecurityTogglesFromPolicy(nextPolicy);
        }

        var updated = _doc.Connections[idx] with { SecurityPolicy = nextPolicy };
        _doc.Connections[idx] = updated;
        await _workspaceRepo.SaveAsync(_doc);
        SelectedNode.UpdateFrom(updated, SelectedNode.LiveResource);
        foreach (var openTab in OpenTabs.Where(t => t.Node.Id == updated.Id))
        {
            openTab.ApplyUpdatedNode(openTab.Node with { SecurityPolicy = nextPolicy }, reconnectNow: false);
        }
        NotifyPresetBrushesChanged();
        VdiOverlayStateChanged?.Invoke();
        StatusBanner = $"Updated security policy for '{updated.Name}' to {preset}.";
    }

    /// <summary>
    /// Updates the active fullscreen/tab session's security &amp; device redirection policy in-place and optionally reconnects immediately.
    /// </summary>
    public async Task ApplyActiveSessionSecurityPolicyAsync(SessionSecurityPolicy nextPolicy, bool reconnectNow)
    {
        ArgumentNullException.ThrowIfNull(nextPolicy);
        var activeTab = ActiveSessionTab;
        if (activeTab is null) return;

        var idx = _doc.Connections.FindIndex(c => c.Id == activeTab.Node.Id);
        if (idx >= 0)
        {
            var updatedDocNode = _doc.Connections[idx] with { SecurityPolicy = nextPolicy };
            _doc.Connections[idx] = updatedDocNode;
            await _workspaceRepo.SaveAsync(_doc);

            if (_nodeVmById.TryGetValue(updatedDocNode.Id, out var nodeVm))
            {
                nodeVm.UpdateFrom(updatedDocNode, nodeVm.LiveResource);
                if (ReferenceEquals(SelectedNode, nodeVm))
                {
                    SyncSecurityTogglesFromPolicy(nextPolicy);
                    NotifyPresetBrushesChanged();
                }
            }
        }

        activeTab.ApplyUpdatedNode(activeTab.Node with { SecurityPolicy = nextPolicy }, reconnectNow);
        VdiOverlayStateChanged?.Invoke();
        StatusBanner = reconnectNow
            ? string.Format(Loc["Policy.AppliedReconnectedFmt"], activeTab.Title)
            : string.Format(Loc["Policy.SavedForReconnectFmt"], activeTab.Title);
    }

    public NodeItemViewModel? GetNodeVmForTab(SessionTabViewModel? tab) =>
        tab is not null && _nodeVmById.TryGetValue(tab.Node.Id, out var nvm) ? nvm : null;

    // Power Lifecycle Commands (With explicit per-host spinner state labels!)
    [RelayCommand]
    private Task StartSelectedVmAsync() => RunSelectedEngineOpAsync("Starting", Loc["State.Starting"], (e, id) => e.StartAsync(id));

    [RelayCommand]
    private Task ShutdownSelectedVmAsync() => RunSelectedEngineOpAsync("Shutting down", Loc["State.Stopping"], (e, id) => e.ShutdownAsync(id));

    [RelayCommand]
    private Task SaveSelectedVmAsync() => RunSelectedEngineOpAsync("Saving state", Loc["State.Saving"], (e, id) => e.SaveStateAsync(id));

    [RelayCommand]
    private Task RestartSelectedVmAsync() => RunSelectedEngineOpAsync("Restarting", Loc["State.Restarting"], (e, id) => e.RestartAsync(id));

    [RelayCommand]
    private Task TurnOffSelectedVmAsync() => RunSelectedEngineOpAsync("Turning off", Loc["State.TurningOff"], (e, id) => e.TurnOffAsync(id));

    [RelayCommand]
    private Task StartNodeDirectAsync(NodeItemViewModel? item)
    {
        if (item is null) return Task.CompletedTask;
        SelectedNode = item;
        return StartSelectedVmAsync();
    }

    [RelayCommand]
    private Task SaveNodeStateDirectAsync(NodeItemViewModel? item) => item is null ? Task.CompletedTask : SaveNodeStateAsync(item);

    [RelayCommand]
    private void RequestRestartNodeDirect(NodeItemViewModel? item) => RequestRestartNode(item);

    [RelayCommand]
    private void RequestShutdownNodeDirect(NodeItemViewModel? item) => RequestShutdownNode(item);

    public Task ShutdownNodeAsync(NodeItemViewModel item)
    {
        SelectedNode = item;
        return ShutdownSelectedVmAsync();
    }

    public Task RestartNodeAsync(NodeItemViewModel item)
    {
        SelectedNode = item;
        return RestartSelectedVmAsync();
    }

    public Task TurnOffNodeAsync(NodeItemViewModel item)
    {
        SelectedNode = item;
        return TurnOffSelectedVmAsync();
    }

    public Task SaveNodeStateAsync(NodeItemViewModel item)
    {
        SelectedNode = item;
        return SaveSelectedVmAsync();
    }

    // ==================== Unified Sleek Confirmation Orchestration ====================
    public void ShowConfirmationDialog(
        string title,
        string message,
        string detail,
        string acceptText,
        ConfirmDialogTone tone,
        Func<bool, Task> onConfirm,
        bool showDontAsk = false,
        string dontAskText = "")
    {
        if (IsImmersiveFullScreen) IsImmersiveFullScreen = false;
        ConfirmModalTitle = title;
        ConfirmModalMessage = message;
        ConfirmModalDetail = detail;
        ConfirmModalAcceptText = acceptText;
        ConfirmModalTone = tone;
        ConfirmModalShowDontAsk = showDontAsk;
        ConfirmModalDontAskText = dontAskText;
        ConfirmModalDontAskChecked = false;
        _confirmModalAction = onConfirm;
        IsConfirmModalOpen = true;
    }

    [RelayCommand]
    private async Task AcceptConfirmModalAsync()
    {
        var action = _confirmModalAction;
        var dontAsk = ConfirmModalDontAskChecked;
        _confirmModalAction = null;
        IsConfirmModalOpen = false;
        if (action is not null)
        {
            await action(dontAsk);
        }
    }

    [RelayCommand]
    private void CancelConfirmModal()
    {
        _confirmModalAction = null;
        IsConfirmModalOpen = false;
    }

    public bool DismissTopmostModal()
    {
        if (IsErrorLogModalOpen) { CloseErrorLogModal(); return true; }
        if (IsQuickVaultModalOpen) { CloseQuickVaultModal(); return true; }
        if (IsConfirmModalOpen) { CancelConfirmModal(); return true; }
        if (IsExitConfirmModalOpen) { CancelExitConfirmation(); return true; }
        if (PendingElevationPreview is not null) { CancelElevationPreview(); return true; }
        if (IsNewConnectionModalOpen) { CloseNewConnectionModal(); return true; }
        if (IsNewVmModalOpen) { CloseNewVmModal(); return true; }
        if (IsFolderModalOpen) { CloseFolderModal(); return true; }
        return false;
    }

    [RelayCommand]
    public void OpenErrorLogModal(SessionErrorDiagnostic? specific = null)
    {
        if (specific is not null) LastDiagnosticError = specific;
        if (LastDiagnosticError is not null) IsErrorLogModalOpen = true;
    }

    [RelayCommand]
    private void CloseErrorLogModal() => IsErrorLogModalOpen = false;

    [RelayCommand]
    private void ClearErrorLog()
    {
        IsErrorLogModalOpen = false;
        LastDiagnosticError = null;
    }

    [RelayCommand]
    public async Task CopyErrorLogAsync(SessionErrorDiagnostic? specific = null)
    {
        var target = specific ?? LastDiagnosticError;
        if (target is null) return;
        if (CopyTextToClipboardCallback is not null)
        {
            await CopyTextToClipboardCallback(target.DetailedLog);
        }
        StatusBanner = Loc["Error.CopiedToast"];
    }

    [RelayCommand]
    private void RequestCloseSessionTab(SessionTabViewModel? tab)
    {
        if (tab is null) return;
        if (!ConfirmCloseSingleTab || !tab.IsSessionLive)
        {
            CloseSessionTab(tab);
            return;
        }

        ShowConfirmationDialog(
            Loc["Confirm.CloseTabTitle"],
            Loc["Confirm.CloseTabBody"],
            $"{tab.Title} · {tab.StatusText}",
            Loc["Vdi.Disconnect"],
            ConfirmDialogTone.Warning,
            onConfirm: async dontAsk =>
            {
                if (dontAsk)
                {
                    ConfirmCloseSingleTab = false;
                    _doc.ConfirmCloseSingleTab = false;
                    await _workspaceRepo.SaveAsync(_doc);
                }
                CloseSessionTab(tab);
            },
            showDontAsk: true,
            dontAskText: Loc["Confirm.DontAskSingleTab"]);
    }

    public void CloseOtherSessionTabs(SessionTabViewModel? keepTab)
    {
        if (keepTab is null) return;
        var others = OpenTabs.Where(t => !ReferenceEquals(t, keepTab)).ToList();
        if (others.Count == 0) return;

        void ExecuteCloseOthers()
        {
            foreach (var t in others) CloseSessionTab(t);
            if (OpenTabs.Contains(keepTab)) SelectSessionTab(keepTab);
        }

        if (!ConfirmCloseSingleTab || !others.Any(t => t.IsSessionLive))
        {
            ExecuteCloseOthers();
            return;
        }

        ShowConfirmationDialog(
            Loc["Tab.CloseOthers"],
            Loc["Confirm.CloseTabBody"],
            string.Format(Loc["Confirm.CloseOthersDetailFmt"], others.Count, keepTab.Title),
            Loc["Vdi.Disconnect"],
            ConfirmDialogTone.Warning,
            onConfirm: async dontAsk =>
            {
                if (dontAsk)
                {
                    ConfirmCloseSingleTab = false;
                    _doc.ConfirmCloseSingleTab = false;
                    await _workspaceRepo.SaveAsync(_doc);
                }
                ExecuteCloseOthers();
            },
            showDontAsk: true,
            dontAskText: Loc["Confirm.DontAskSingleTab"]);
    }

    [RelayCommand]
    private void RequestShutdownVm() => RequestShutdownNode(SelectedNode);

    [RelayCommand]
    private void RequestRestartVm() => RequestRestartNode(SelectedNode);

    [RelayCommand]
    private void RequestTurnOffVm() => RequestTurnOffNode(SelectedNode);

    public void RequestShutdownNode(NodeItemViewModel? item)
    {
        var target = item ?? SelectedNode;
        if (target?.Node.Runtime is null) return;
        ShowConfirmationDialog(
            Loc["Confirm.ShutdownTitle"],
            Loc["Confirm.ShutdownBody"],
            target.Name,
            Loc["Action.Shutdown"],
            ConfirmDialogTone.Warning,
            _ => ShutdownNodeAsync(target));
    }

    public void RequestRestartNode(NodeItemViewModel? item)
    {
        var target = item ?? SelectedNode;
        if (target?.Node.Runtime is null) return;
        ShowConfirmationDialog(
            Loc["Confirm.RestartTitle"],
            Loc["Confirm.RestartBody"],
            target.Name,
            Loc["Action.Restart"],
            ConfirmDialogTone.Warning,
            _ => RestartNodeAsync(target));
    }

    public void RequestTurnOffNode(NodeItemViewModel? item)
    {
        var target = item ?? SelectedNode;
        if (target?.Node.Runtime is null) return;
        ShowConfirmationDialog(
            Loc["Confirm.ForceOffTitle"],
            Loc["Confirm.ForceOffBody"],
            target.Name,
            Loc["Action.ForceOff"],
            ConfirmDialogTone.Danger,
            _ => TurnOffNodeAsync(target));
    }

    private static List<NodeItemViewModel> CollectRunningManagedInFolderTree(FolderGroupViewModel group)
    {
        var all = group.Items.Concat(group.SubFolders.SelectMany(s => s.Items));
        return all.Where(n => n.IsManagedRuntime && n.IsRunning && n.Node.Runtime is not null).ToList();
    }

    public void RequestStopFolderResources(FolderGroupViewModel? group)
    {
        if (group is null) return;
        var runningCount = CollectRunningManagedInFolderTree(group).Count;
        if (runningCount == 0) return;

        ShowConfirmationDialog(
            Loc["Confirm.BatchStopTitle"],
            Loc["Confirm.BatchStopBody"],
            string.Format(Loc["Confirm.FolderRunningDetailFmt"], group.Name, runningCount),
            Loc["Tree.StopFolderNow"],
            ConfirmDialogTone.Warning,
            _ => StopFolderResourcesAsync(group));
    }

    [RelayCommand]
    private void RequestDeleteConnection() => RequestDeleteNode(SelectedNode);

    public void RequestDeleteNode(NodeItemViewModel? item)
    {
        var target = item ?? SelectedNode;
        if (target is null || target.IsManagedRuntime) return;
        ShowConfirmationDialog(
            Loc["Confirm.DeleteConnTitle"],
            Loc["Confirm.DeleteConnBody"],
            $"{target.Name} ({target.ProtocolBadge} · {target.Node.Host})",
            Loc["Action.Delete"],
            ConfirmDialogTone.Danger,
            _ =>
            {
                SelectedNode = target;
                return DeleteSelectedCustomConnectionAsync();
            });
    }

    public void RequestDeleteFolder(FolderGroupViewModel? group)
    {
        if (group is null || _doc.Folders.Count <= 1) return;
        ShowConfirmationDialog(
            Loc["Confirm.DeleteFolderTitle"],
            Loc["Confirm.DeleteFolderBody"],
            string.Format(Loc["Confirm.FolderItemsDetailFmt"], group.Name, group.Count),
            Loc["Action.Delete"],
            ConfirmDialogTone.Danger,
            _ => DeleteFolderAsync(group));
    }

    [RelayCommand]
    private void RequestRemoveCredential(CredentialMetadata? cred)
    {
        if (cred is null) return;
        ShowConfirmationDialog(
            Loc["Confirm.DeleteCredTitle"],
            Loc["Confirm.DeleteCredBody"],
            $"{cred.Name}" + (string.IsNullOrWhiteSpace(cred.Username) ? string.Empty : $" ({cred.Username})"),
            Loc["Action.Delete"],
            ConfirmDialogTone.Danger,
            _ => RemoveCredentialAsync(cred));
    }

    [RelayCommand]
    private void RequestRemoveProxmoxCluster(ProxmoxClusterConfig? cluster)
    {
        if (cluster is null) return;
        ShowConfirmationDialog(
            Loc["Confirm.DeletePveTitle"],
            Loc["Confirm.DeletePveBody"],
            $"{cluster.Name} ({cluster.BaseUrl})",
            Loc["Action.Delete"],
            ConfirmDialogTone.Danger,
            _ => RemoveProxmoxClusterAsync(cluster));
    }

    [RelayCommand]
    private void RequestRestoreSnapshot(ResourceSnapshot? snap)
    {
        if (snap is null || SelectedNode?.Node.Runtime is null) return;
        ShowConfirmationDialog(
            Loc["Confirm.RestoreSnapTitle"],
            Loc["Confirm.RestoreSnapBody"],
            $"{SelectedNode.Name} ← {snap.Name}",
            Loc["Inspector.Restore"],
            ConfirmDialogTone.Warning,
            _ => RestoreSnapshotAsync(snap));
    }

    [RelayCommand]
    private void RequestDeleteSnapshot(ResourceSnapshot? snap)
    {
        if (snap is null || SelectedNode?.Node.Runtime is null) return;
        ShowConfirmationDialog(
            Loc["Confirm.DeleteSnapTitle"],
            Loc["Confirm.DeleteSnapBody"],
            $"{SelectedNode.Name} · {snap.Name}",
            Loc["Inspector.Delete"],
            ConfirmDialogTone.Danger,
            _ => DeleteSnapshotAsync(snap));
    }

    [RelayCommand]
    private void RequestShutdownAllWsl()
    {
        if (WslShutdownAllCallback is null) return;
        ShowConfirmationDialog(
            Loc["Confirm.WslShutdownTitle"],
            Loc["Confirm.WslShutdownBody"],
            "wsl --shutdown",
            Loc["Action.Shutdown"],
            ConfirmDialogTone.Danger,
            _ => ShutdownAllWslAsync());
    }

    [RelayCommand]
    private void RequestPruneContainers()
    {
        if (ContainerPruneCallback is null) return;
        ShowConfirmationDialog(
            Loc["Confirm.CtrPruneTitle"],
            Loc["Confirm.CtrPruneBody"],
            "Container Prune",
            Loc["Action.Delete"],
            ConfirmDialogTone.Warning,
            _ => PruneStoppedContainersAsync());
    }

    [RelayCommand]
    private async Task StopAllLabResourcesAsync()
    {
        var labFolderIds = _doc.Folders.Where(f => f.AllowBatchPowerOff).Select(f => f.Id).ToHashSet();
        var labNodes = FilteredNodes
            .Where(n => n.IsRunning && n.Node.FolderId is not null && labFolderIds.Contains(n.Node.FolderId) && n.Node.Runtime is not null)
            .ToList();

        await StopManagedNodesAsync(labNodes, "No running resources in quick batch-stop folders.", "resource(s)");
    }

    public async Task StopFolderResourcesAsync(FolderGroupViewModel? group)
    {
        if (group is null) return;
        var runningNodes = CollectRunningManagedInFolderTree(group);

        await StopManagedNodesAsync(runningNodes, $"No running resources in '{group.Name}'.", $"resource(s) in '{group.Name}'");
    }

    public async Task ToggleFolderBatchStopAsync(FolderGroupViewModel? group)
    {
        if (group is null) return;
        var idx = _doc.Folders.FindIndex(f => string.Equals(f.Id, group.Id, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;

        var current = _doc.Folders[idx];
        var updated = current with { AllowBatchPowerOff = !current.AllowBatchPowerOff };
        _doc.Folders[idx] = updated;
        await _workspaceRepo.SaveAsync(_doc);
        RebuildTreeAndFilteredList();
        StatusBanner = updated.AllowBatchPowerOff
            ? $"Included '{updated.Name}' in Quick Batch Stop."
            : $"Removed '{updated.Name}' from Quick Batch Stop.";
    }

    private async Task StopManagedNodesAsync(IReadOnlyList<NodeItemViewModel> nodes, string emptyMessage, string summaryLabel)
    {
        if (nodes.Count == 0)
        {
            StatusBanner = emptyMessage;
            return;
        }

        foreach (var item in nodes)
        {
            var rt = item.Node.Runtime!;
            var eng = FindEngine(rt.EngineId);
            if (eng is null) continue;
            using var _ = item.BeginActivity(Loc["State.Saving"]);
            try
            {
                await eng.SaveStateAsync(rt.ResourceId);
            }
            catch
            {
                // Cluster / Shared VHDX VMs (e.g. SQL FCI) reject SaveState with WMI 32775 — try graceful guest shutdown BEFORE hard power cut!
                using var _s = item.BeginActivity(Loc["State.Stopping"]);
                try
                {
                    await eng.ShutdownAsync(rt.ResourceId);
                }
                catch
                {
                    try { await eng.TurnOffAsync(rt.ResourceId); } catch { /* best-effort */ }
                }
            }
        }

        await RefreshEnginesAndWorkspaceAsync();
        StatusBanner = $"Saved/stopped {nodes.Count} {summaryLabel}.";
    }

    // Inspector Hardware & Snapshot Commands
    [RelayCommand]
    private async Task ApplyHardwareChangesAsync()
    {
        if (SelectedNode?.Node.Runtime is not { } rt) return;
        var eng = FindEngine(rt.EngineId);
        if (eng is null) return;

        try
        {
            await eng.UpdateHardwareAsync(rt.ResourceId, new VmHardwareUpdate
            {
                CpuCores = EditCpuCores,
                MemoryMB = EditMemoryMb
            });
            await RefreshEnginesAndWorkspaceAsync();
            StatusBanner = $"Updated hardware for {SelectedNode.Name} ({EditCpuCores} vCPU, {EditMemoryMb} MB).";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Hardware update failed: {SecurityValidator.RedactSensitiveText(ex.Message)}";
        }
    }

    [RelayCommand]
    private async Task CreateSnapshotAsync()
    {
        if (SelectedNode?.Node.Runtime is not { } rt) return;
        var eng = FindEngine(rt.EngineId);
        if (eng is null) return;

        var snapName = string.IsNullOrWhiteSpace(NewSnapshotName)
            ? $"Checkpoint-{DateTime.Now:yyyyMMdd-HHmm}"
            : NewSnapshotName;

        try
        {
            using var act = SelectedNode.BeginActivity(Loc["State.Snapshotting"]);
            using var _ = BeginBusyScope($"Creating snapshot '{snapName}'...");
            await eng.CreateSnapshotAsync(rt.ResourceId, snapName);
            NewSnapshotName = string.Empty;
            await LoadSnapshotsForSelectedAsync(SelectedNode);
            StatusBanner = $"Created snapshot '{snapName}'.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Snapshot failed: {SecurityValidator.RedactSensitiveText(ex.Message)}";
        }
    }

    [RelayCommand]
    private async Task RestoreSnapshotAsync(ResourceSnapshot? snap)
    {
        if (snap is null || SelectedNode?.Node.Runtime is not { } rt) return;
        var eng = FindEngine(rt.EngineId);
        if (eng is null) return;

        try
        {
            await eng.ApplySnapshotAsync(rt.ResourceId, snap.Id);
            await RefreshEnginesAndWorkspaceAsync();
            StatusBanner = $"Restored snapshot '{snap.Name}'.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Restore failed: {SecurityValidator.RedactSensitiveText(ex.Message)}";
        }
    }

    [RelayCommand]
    private async Task DeleteSnapshotAsync(ResourceSnapshot? snap)
    {
        if (snap is null || SelectedNode?.Node.Runtime is not { } rt) return;
        var eng = FindEngine(rt.EngineId);
        if (eng is null) return;

        try
        {
            await eng.DeleteSnapshotAsync(rt.ResourceId, snap.Id);
            await LoadSnapshotsForSelectedAsync(SelectedNode);
            StatusBanner = $"Deleted snapshot '{snap.Name}'.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Delete snapshot failed: {SecurityValidator.RedactSensitiveText(ex.Message)}";
        }
    }

    // Elevation Preview Commands (Least Privilege)
        private void SyncProxmoxClustersFromDoc()
    {
        ProxmoxClusters.Clear();
        _engines.RemoveAll(e => e.EngineId.StartsWith("proxmox:", StringComparison.OrdinalIgnoreCase));

        foreach (var cluster in _doc.ProxmoxClusters)
        {
            ProxmoxClusters.Add(cluster);
            if (ProxmoxEngineFactory is not null)
            {
                _engines.Add(ProxmoxEngineFactory(cluster));
            }
        }
    }

    [RelayCommand]
    private async Task AddProxmoxClusterAsync()
    {
        if (ProxmoxProbeTlsCallback is null || ProxmoxEngineFactory is null) return;
        if (string.IsNullOrWhiteSpace(PveAliasInput) || string.IsNullOrWhiteSpace(PveTokenSecretInput))
        {
            StatusBanner = "Enter Cluster Alias, HTTPS URL, Token ID, and Token Secret.";
            return;
        }

        try
        {
            var safeAlias = SecurityValidator.ValidateSafeResourceName(PveAliasInput, nameof(PveAliasInput));
            var secret = PveTokenSecretInput.Trim();
            PveTokenSecretInput = string.Empty;

            using var _ = BeginBusyScope($"Probing Proxmox API ({PveUrlInput})...");
            var tlsPin = await ProxmoxProbeTlsCallback(PveUrlInput, PveTokenIdInput, secret);

            var credMeta = new CredentialMetadata
            {
                Name = $"PVE Token · {safeAlias}",
                Username = PveTokenIdInput.Trim(),
                Kind = CredentialKind.ApiToken
            };
            await _vault.SetSecretAsync(credMeta.Id, secret);
            _doc.Credentials.Add(credMeta);

            var cluster = new ProxmoxClusterConfig
            {
                Name = safeAlias,
                BaseUrl = PveUrlInput.Trim(),
                TokenId = PveTokenIdInput.Trim(),
                VaultCredentialId = credMeta.Id,
                PinnedTlsCertSha256 = tlsPin
            };
            _doc.ProxmoxClusters.Add(cluster);
            await _workspaceRepo.SaveAsync(_doc);

            SyncCredentialsList();
            SyncProxmoxClustersFromDoc();
            PveAliasInput = string.Empty;

            await RefreshEnginesAndWorkspaceAsync();
            await RefreshDiagnosticsAndSwitchesAsync();
            StatusBanner = $"Connected Proxmox cluster '{safeAlias}' (TLS Pinned: {tlsPin[..23]}...).";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Proxmox connection failed: {SecurityValidator.RedactSensitiveText(ex.Message)}";
        }
    }

    [RelayCommand]
    private async Task RemoveProxmoxClusterAsync(ProxmoxClusterConfig? cluster)
    {
        if (cluster is null) return;
        var engineTag = $"proxmox:{cluster.Id}";

        await _vault.DeleteSecretAsync(cluster.VaultCredentialId);
        _doc.Credentials.RemoveAll(c => c.Id == cluster.VaultCredentialId);
        _doc.ProxmoxClusters.RemoveAll(p => p.Id == cluster.Id);
        _doc.Connections.RemoveAll(c => c.Runtime is not null && string.Equals(c.Runtime.EngineId, engineTag, StringComparison.OrdinalIgnoreCase));

        await _workspaceRepo.SaveAsync(_doc);
        SyncCredentialsList();
        SyncProxmoxClustersFromDoc();
        await RefreshEnginesAndWorkspaceAsync();
        await RefreshDiagnosticsAndSwitchesAsync();
        StatusBanner = $"Removed Proxmox cluster '{cluster.Name}'.";
    }

    [RelayCommand]
    private void ClearSelectedVaultCredential() => EditNodeCredential = null;

    [RelayCommand]
    private void ClearModalVaultCredential() => ConnSelectedCredential = null;

    [RelayCommand]
    private void OpenQuickVaultForInspector()
    {
        SyncVaultFlags();
        QuickVaultTarget = QuickVaultTarget.Inspector;
        QuickCredUsername = EditNodeUsername;
        var baseName = SelectedNode?.Name ?? "Server";
        QuickCredName = string.IsNullOrWhiteSpace(EditNodeUsername) ? baseName : $"{baseName} ({EditNodeUsername})";
        QuickCredSecret = string.Empty;
        QuickVaultUnlockPassword = string.Empty;
        QuickVaultError = string.Empty;
        IsQuickVaultModalOpen = true;
    }

    [RelayCommand]
    private void OpenQuickVaultForModal()
    {
        SyncVaultFlags();
        QuickVaultTarget = QuickVaultTarget.NewConnection;
        QuickCredUsername = ConnUserInput;
        var baseName = !string.IsNullOrWhiteSpace(ConnNameInput)
            ? ConnNameInput.Trim()
            : (!string.IsNullOrWhiteSpace(ConnHostInput) ? ConnHostInput.Trim() : "Server");
        QuickCredName = string.IsNullOrWhiteSpace(ConnUserInput) ? baseName : $"{baseName} ({ConnUserInput})";
        QuickCredSecret = string.Empty;
        QuickVaultUnlockPassword = string.Empty;
        QuickVaultError = string.Empty;
        IsQuickVaultModalOpen = true;
    }

    [RelayCommand]
    private void CloseQuickVaultModal()
    {
        QuickCredSecret = string.Empty;
        QuickVaultUnlockPassword = string.Empty;
        QuickVaultError = string.Empty;
        IsQuickVaultModalOpen = false;
    }

    [RelayCommand]
    private async Task SaveQuickVaultCredentialAsync()
    {
        QuickVaultError = string.Empty;
        if (string.IsNullOrWhiteSpace(QuickCredName) || string.IsNullOrEmpty(QuickCredSecret))
        {
            QuickVaultError = Loc["Vault.ErrAliasAndSecretReq"];
            return;
        }

        try
        {
            if (_vault.IsLocked)
            {
                if (string.IsNullOrEmpty(QuickVaultUnlockPassword) || !await _vault.UnlockAsync(QuickVaultUnlockPassword))
                {
                    QuickVaultError = Loc["Vault.ErrLockedEnterMaster"];
                    return;
                }
                SyncVaultFlags();
            }

            var safeName = SecurityValidator.ValidateSafeResourceName(QuickCredName, nameof(QuickCredName));
            var meta = new CredentialMetadata
            {
                Name = safeName,
                Username = string.IsNullOrWhiteSpace(QuickCredUsername) ? null : QuickCredUsername.Trim(),
                Kind = CredentialKind.Password
            };

            await _vault.SetSecretAsync(meta.Id, QuickCredSecret);
            QuickCredSecret = string.Empty;
            QuickVaultUnlockPassword = string.Empty;

            _doc.Credentials.Add(meta);
            await _workspaceRepo.SaveAsync(_doc);
            SyncCredentialsList();

            var created = Credentials.FirstOrDefault(c => c.Id == meta.Id) ?? meta;
            await ApplyQuickCreatedCredentialAsync(created);
            IsQuickVaultModalOpen = false;
            StatusBanner = string.Format(Loc["Vault.QuickSavedToastFmt"], created.Name);
        }
        catch (Exception ex)
        {
            QuickVaultError = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    private async Task ImportQuickVaultSshKeyAsync()
    {
        QuickVaultError = string.Empty;
        if (PickSshKeyFileCallback is null) return;
        var picked = await PickSshKeyFileCallback();
        if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked)) return;

        try
        {
            if (_vault.IsLocked)
            {
                if (string.IsNullOrEmpty(QuickVaultUnlockPassword) || !await _vault.UnlockAsync(QuickVaultUnlockPassword))
                {
                    QuickVaultError = Loc["Vault.ErrLockedEnterMaster"];
                    return;
                }
                SyncVaultFlags();
            }

            var fi = new FileInfo(picked);
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                QuickVaultError = Loc["Vault.ErrSymlinkKeyRejected"];
                return;
            }
            if (fi.Length > 128 * 1024)
            {
                QuickVaultError = Loc["Vault.ErrKeyFileTooLarge"];
                return;
            }

            var pem = await File.ReadAllTextAsync(picked);
            var label = string.IsNullOrWhiteSpace(QuickCredName)
                ? $"SSH Key · {Path.GetFileName(picked)}"
                : SecurityValidator.ValidateSafeResourceName(QuickCredName, nameof(QuickCredName));

            var meta = new CredentialMetadata
            {
                Name = label,
                Username = string.IsNullOrWhiteSpace(QuickCredUsername) ? null : QuickCredUsername.Trim(),
                Kind = CredentialKind.SshPrivateKey
            };

            await _vault.SetSecretAsync(meta.Id, pem);
            QuickCredSecret = string.Empty;
            QuickVaultUnlockPassword = string.Empty;

            _doc.Credentials.Add(meta);
            await _workspaceRepo.SaveAsync(_doc);
            SyncCredentialsList();

            var created = Credentials.FirstOrDefault(c => c.Id == meta.Id) ?? meta;
            await ApplyQuickCreatedCredentialAsync(created);
            IsQuickVaultModalOpen = false;
            StatusBanner = string.Format(Loc["Vault.QuickKeySavedToastFmt"], created.Name);
        }
        catch (Exception ex)
        {
            QuickVaultError = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    private async Task ApplyQuickCreatedCredentialAsync(CredentialMetadata created)
    {
        if (QuickVaultTarget == QuickVaultTarget.NewConnection)
        {
            ConnSelectedCredential = created;
            if (string.IsNullOrWhiteSpace(ConnUserInput) && !string.IsNullOrWhiteSpace(created.Username))
            {
                ConnUserInput = created.Username;
            }
        }
        else if (QuickVaultTarget == QuickVaultTarget.Inspector)
        {
            EditNodeCredential = created;
            if (string.IsNullOrWhiteSpace(EditNodeUsername) && !string.IsNullOrWhiteSpace(created.Username))
            {
                EditNodeUsername = created.Username;
            }

            if (SelectedNode is not null)
            {
                var idx = _doc.Connections.FindIndex(c => c.Id == SelectedNode.Id);
                if (idx >= 0)
                {
                    var cur = _doc.Connections[idx];
                    var updated = cur with
                    {
                        CredentialId = created.Id,
                        Username = string.IsNullOrWhiteSpace(cur.Username) ? created.Username : cur.Username
                    };
                    _doc.Connections[idx] = updated;
                    await _workspaceRepo.SaveAsync(_doc);
                    SelectedNode.UpdateFrom(updated, SelectedNode.LiveResource);
                }
            }
        }
        else if (QuickVaultTarget == QuickVaultTarget.SessionTabOffer && _pendingOfferSessionTab is { } offerTab)
        {
            var idx = _doc.Connections.FindIndex(c => c.Id == offerTab.Node.Id);
            if (idx >= 0)
            {
                var cur = _doc.Connections[idx];
                var updated = cur with
                {
                    CredentialId = created.Id,
                    Username = string.IsNullOrWhiteSpace(cur.Username) ? created.Username : cur.Username,
                    PrivateKeyPath = offerTab.PendingVaultSaveOffer?.PrivateKeyPath ?? cur.PrivateKeyPath
                };
                _doc.Connections[idx] = updated;
                await _workspaceRepo.SaveAsync(_doc);
                RebuildTreeAndFilteredList();
                if (SelectedNode?.Id == updated.Id)
                {
                    EditNodeCredential = created;
                    if (string.IsNullOrWhiteSpace(EditNodeUsername) && !string.IsNullOrWhiteSpace(created.Username))
                    {
                        EditNodeUsername = created.Username;
                    }
                }
            }
            offerTab.PendingVaultSaveOffer = null;
            _pendingOfferSessionTab = null;
        }
    }

    [RelayCommand]
    public async Task SaveSessionOfferToVaultAsync(SessionTabViewModel? tab)
    {
        if (tab?.PendingVaultSaveOffer is not { } offer || string.IsNullOrEmpty(offer.Secret)) return;

        var baseName = tab.Node.Name;
        var label = string.IsNullOrWhiteSpace(offer.Username) ? baseName : $"{baseName} ({offer.Username})";

        if (_vault.IsLocked)
        {
            SyncVaultFlags();
            _pendingOfferSessionTab = tab;
            QuickVaultTarget = QuickVaultTarget.SessionTabOffer;
            QuickCredName = label;
            QuickCredUsername = offer.Username ?? string.Empty;
            QuickCredSecret = offer.Secret;
            QuickVaultUnlockPassword = string.Empty;
            QuickVaultError = string.Empty;
            IsQuickVaultModalOpen = true;
            return;
        }

        try
        {
            var safeName = SecurityValidator.ValidateSafeResourceName(label, nameof(label));
            var meta = new CredentialMetadata
            {
                Name = safeName,
                Username = string.IsNullOrWhiteSpace(offer.Username) ? null : offer.Username.Trim(),
                Kind = CredentialKind.Password
            };

            await _vault.SetSecretAsync(meta.Id, offer.Secret);
            _doc.Credentials.Add(meta);

            var idx = _doc.Connections.FindIndex(c => c.Id == tab.Node.Id);
            if (idx >= 0)
            {
                var cur = _doc.Connections[idx];
                _doc.Connections[idx] = cur with
                {
                    CredentialId = meta.Id,
                    Username = string.IsNullOrWhiteSpace(cur.Username) ? meta.Username : cur.Username,
                    PrivateKeyPath = !string.IsNullOrWhiteSpace(offer.PrivateKeyPath) ? offer.PrivateKeyPath : cur.PrivateKeyPath
                };
            }

            await _workspaceRepo.SaveAsync(_doc);
            SyncCredentialsList();
            RebuildTreeAndFilteredList();
            if (SelectedNode?.Id == tab.Node.Id)
            {
                EditNodeCredential = Credentials.FirstOrDefault(c => c.Id == meta.Id);
            }

            tab.PendingVaultSaveOffer = null;
            StatusBanner = Loc["Vault.OfferSavedToast"];
        }
        catch (Exception ex)
        {
            StatusBanner = $"Vault error: {SecurityValidator.RedactSensitiveText(ex.Message)}";
        }
    }

    [RelayCommand]
    public async Task TogglePinNodeAsync(NodeItemViewModel? item)
    {
        var target = item ?? SelectedNode;
        if (target is null) return;
        var idx = _doc.Connections.FindIndex(c => c.Id == target.Id);
        if (idx < 0) return;

        var updated = _doc.Connections[idx] with { IsPinned = !_doc.Connections[idx].IsPinned };
        _doc.Connections[idx] = updated;
        target.UpdateFrom(updated, target.LiveResource);
        await _workspaceRepo.SaveAsync(_doc);
        RefreshDashboardOperationalBoards();
    }

    [RelayCommand]
    private async Task SaveSelectedEndpointEditsAsync()
    {
        if (SelectedNode is null) return;
        var idx = _doc.Connections.FindIndex(c => c.Id == SelectedNode.Id);
        if (idx < 0) return;

        try
        {
            var current = _doc.Connections[idx];
            var safeName = string.IsNullOrWhiteSpace(EditNodeName)
                ? current.Name
                : SecurityValidator.ValidateSafeResourceName(EditNodeName, nameof(EditNodeName));

            var updated = current with
            {
                Name = safeName,
                FolderId = EditNodeFolder?.Id ?? current.FolderId,
                Transport = CanEditSelectedEndpoint ? EditNodeTransport : current.Transport,
                Host = CanEditSelectedEndpoint
                    ? (string.IsNullOrWhiteSpace(EditNodeHost) ? "localhost" : EditNodeHost.Trim())
                    : current.Host,
                Port = CanEditSelectedEndpoint ? Math.Clamp(EditNodePort, 1, 65535) : current.Port,
                Username = CanEditSelectedVaultAuth
                    ? (string.IsNullOrWhiteSpace(EditNodeUsername) ? EditNodeCredential?.Username : EditNodeUsername.Trim())
                    : current.Username,
                PrivateKeyPath = IsSelectedSshOrSftp
                    ? (string.IsNullOrWhiteSpace(EditNodePrivateKeyPath) ? null : EditNodePrivateKeyPath.Trim())
                    : current.PrivateKeyPath,
                OsOverride = EditNodeOsOverride,
                PreferDirectConnect = EditNodePreferDirect,
                CredentialId = CanEditSelectedVaultAuth ? EditNodeCredential?.Id : current.CredentialId
            };

            _doc.Connections[idx] = updated;
            await _workspaceRepo.SaveAsync(_doc);
            RebuildTreeAndFilteredList();
            OnPropertyChanged(nameof(PresetIsolatedBg));
            OnPropertyChanged(nameof(PresetWorkBg));
            OnPropertyChanged(nameof(PresetStandardBg));
            StatusBanner = $"Saved settings for '{updated.Name}'.";
        }
        catch (Exception ex)
        {
            StatusBanner = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    // DataGrip-Style Inline Tree & SSH Key Picker Commands
    [RelayCommand]
    private Task AddInlineFolderAsync() => BeginPendingInlineFolderAsync(parentFolder: null);

    [RelayCommand]
    public Task AddInlineSubFolderAsync(FolderGroupViewModel? parentFolder) => BeginPendingInlineFolderAsync(parentFolder);

    private Task BeginPendingInlineFolderAsync(FolderGroupViewModel? parentFolder)
    {
        // Enforce max 2-level hierarchy: if invoked on a subfolder, create sibling under its root parent
        string? effectiveParentId = null;
        FolderGroupViewModel? targetRootVm = null;
        if (parentFolder is not null)
        {
            effectiveParentId = parentFolder.IsSubFolder ? parentFolder.Folder.ParentId : parentFolder.Id;
            targetRootVm = FolderGroups.FirstOrDefault(r => string.Equals(r.Id, effectiveParentId, StringComparison.OrdinalIgnoreCase));
        }

        // Remove any previously uncommitted pending folder first so only one editor is active
        DiscardAllPendingFolders();

        var transient = new FolderNode
        {
            Name = string.Empty,
            ParentId = effectiveParentId,
            SortOrder = 9999
        };

        var pendingVm = new FolderGroupViewModel(transient)
        {
            IsPendingCreation = true,
            EditableName = string.Empty,
            IsEditing = true,
            InlineRenameCommitCallback = CommitPendingFolderCreationAsync,
            DiscardPendingCallback = g =>
            {
                DiscardPendingFolder(g);
                return Task.CompletedTask;
            }
        };

        if (targetRootVm is not null)
        {
            targetRootVm.IsExpanded = true;
            targetRootVm.SubFolders.Add(pendingVm);
        }
        else
        {
            FolderGroups.Add(pendingVm);
        }

        return Task.CompletedTask;
    }

    private async Task CommitPendingFolderCreationAsync(FolderGroupViewModel pendingVm, string rawName)
    {
        try
        {
            var safeName = SecurityValidator.ValidateSafeResourceName(rawName, nameof(rawName));
            var parentId = pendingVm.Folder.ParentId;
            var siblings = _doc.Folders.Where(f => string.Equals(f.ParentId, parentId, StringComparison.OrdinalIgnoreCase)).ToList();
            var nextSort = siblings.Count > 0 ? siblings.Max(f => f.SortOrder) + 1 : 0;

            var persisted = new FolderNode
            {
                Id = pendingVm.Id,
                Name = safeName,
                ParentId = parentId,
                SortOrder = nextSort
            };

            pendingVm.IsPendingCreation = false;
            pendingVm.Folder = persisted;
            pendingVm.InlineRenameCommitCallback = async (g, newName) =>
            {
                g.EditableName = newName;
                await SaveFolderRenameAsync(g);
            };
            pendingVm.DiscardPendingCallback = null;
            _folderVmById[persisted.Id] = pendingVm;

            _doc.Folders.Add(persisted);
            await _workspaceRepo.SaveAsync(_doc);
            RebuildTreeAndFilteredList();
            StatusBanner = $"Added folder '{safeName}'.";
        }
        catch (Exception ex)
        {
            DiscardPendingFolder(pendingVm);
            StatusBanner = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    private void DiscardPendingFolder(FolderGroupViewModel pendingVm)
    {
        if (FolderGroups.Remove(pendingVm)) return;
        foreach (var root in FolderGroups)
        {
            if (root.SubFolders.Remove(pendingVm)) return;
        }
    }

    private void DiscardAllPendingFolders()
    {
        for (var i = FolderGroups.Count - 1; i >= 0; i--)
        {
            if (FolderGroups[i].IsPendingCreation) FolderGroups.RemoveAt(i);
            else
            {
                for (var j = FolderGroups[i].SubFolders.Count - 1; j >= 0; j--)
                {
                    if (FolderGroups[i].SubFolders[j].IsPendingCreation)
                    {
                        FolderGroups[i].SubFolders.RemoveAt(j);
                    }
                }
            }
        }
    }

    [RelayCommand]
    private void BeginRenameFolder(FolderGroupViewModel? group) => group?.BeginInlineRename();

    [RelayCommand]
    private void BeginRenameNode(NodeItemViewModel? item) => (item ?? SelectedNode)?.BeginInlineRename();

    [RelayCommand]
    private void OpenNewConnectionInFolder(FolderGroupViewModel? group)
    {
        if (group is not null) ConnSelectedFolder = group;
        IsNewConnectionModalOpen = true;
    }

    public async Task CommitInlineNodeRenameAsync(NodeItemViewModel item, string rawNewName)
    {
        try
        {
            var safeName = SecurityValidator.ValidateSafeResourceName(rawNewName, nameof(rawNewName));
            var idx = _doc.Connections.FindIndex(c => c.Id == item.Id);
            if (idx < 0) return;

            var updated = _doc.Connections[idx] with { Name = safeName };
            _doc.Connections[idx] = updated;
            await _workspaceRepo.SaveAsync(_doc);
            item.UpdateFrom(updated, item.LiveResource);
            if (ReferenceEquals(SelectedNode, item)) EditNodeName = safeName;
            StatusBanner = $"Renamed to '{safeName}'.";
        }
        catch (Exception ex)
        {
            item.CancelInlineRename();
            StatusBanner = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    public async Task MoveNodeToFolderAsync(NodeItemViewModel item, FolderGroupViewModel targetFolder)
    {
        var idx = _doc.Connections.FindIndex(c => c.Id == item.Id);
        if (idx < 0) return;
        if (_doc.Connections[idx].FolderId == targetFolder.Id) return;

        _doc.Connections[idx] = _doc.Connections[idx] with { FolderId = targetFolder.Id };
        await _workspaceRepo.SaveAsync(_doc);
        targetFolder.IsExpanded = true;
        RebuildTreeAndFilteredList();
        if (ReferenceEquals(SelectedNode, item)) EditNodeFolder = targetFolder;
        StatusBanner = $"Moved '{item.Name}' to '{targetFolder.Name}'.";
    }

    [RelayCommand]
    private async Task BrowseModalSshKeyAsync()
    {
        if (PickSshKeyFileCallback is null) return;
        var picked = await PickSshKeyFileCallback();
        if (!string.IsNullOrWhiteSpace(picked)) ConnPrivateKeyPathInput = picked;
    }

    [RelayCommand]
    private async Task BrowseInspectorSshKeyAsync()
    {
        if (PickSshKeyFileCallback is null) return;
        var picked = await PickSshKeyFileCallback();
        if (!string.IsNullOrWhiteSpace(picked)) EditNodePrivateKeyPath = picked;
    }

    [RelayCommand]
    private async Task ImportSshKeyIntoVaultAsync()
    {
        if (PickSshKeyFileCallback is null) return;
        var picked = await PickSshKeyFileCallback();
        if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked)) return;

        try
        {
            var fi = new FileInfo(picked);
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                StatusBanner = "Symlink key files are rejected for security.";
                return;
            }
            if (fi.Length > 128 * 1024)
            {
                StatusBanner = "File is too large to be an SSH private key.";
                return;
            }

            var pem = await File.ReadAllTextAsync(picked);
            var label = string.IsNullOrWhiteSpace(NewCredName)
                ? $"SSH Key · {Path.GetFileName(picked)}"
                : SecurityValidator.ValidateSafeResourceName(NewCredName, nameof(NewCredName));

            var meta = new CredentialMetadata
            {
                Name = label,
                Username = string.IsNullOrWhiteSpace(NewCredUsername) ? null : NewCredUsername.Trim(),
                Kind = CredentialKind.SshPrivateKey
            };

            await _vault.SetSecretAsync(meta.Id, pem);
            NewCredName = string.Empty;
            NewCredUsername = string.Empty;
            _doc.Credentials.Add(meta);
            await _workspaceRepo.SaveAsync(_doc);
            SyncCredentialsList();
            StatusBanner = $"Imported encrypted SSH private key '{meta.Name}' into Vault.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"SSH key import failed: {SecurityValidator.RedactSensitiveText(ex.Message)}";
        }
    }

    // Folder Management Commands
    [RelayCommand]
    private void OpenFolderModal() => IsFolderModalOpen = true;

    [RelayCommand]
    private void CloseFolderModal() => IsFolderModalOpen = false;

    [RelayCommand]
    private async Task AddFolderAsync()
    {
        if (string.IsNullOrWhiteSpace(NewFolderNameInput)) return;
        try
        {
            var safeName = SecurityValidator.ValidateSafeResourceName(NewFolderNameInput, nameof(NewFolderNameInput));
            var nextSort = _doc.Folders.Count > 0 ? _doc.Folders.Max(f => f.SortOrder) + 1 : 0;
            var folder = new FolderNode
            {
                Name = safeName,
                AllowBatchPowerOff = NewFolderAllowBatchStop,
                SortOrder = nextSort
            };

            _doc.Folders.Add(folder);
            await _workspaceRepo.SaveAsync(_doc);
            NewFolderNameInput = string.Empty;
            NewFolderAllowBatchStop = false;
            RebuildTreeAndFilteredList();
            StatusBanner = $"Added folder '{safeName}'.";
        }
        catch (Exception ex)
        {
            StatusBanner = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    private async Task SaveFolderRenameAsync(FolderGroupViewModel? group)
    {
        if (group is null || string.IsNullOrWhiteSpace(group.EditableName)) return;
        try
        {
            var safeName = SecurityValidator.ValidateSafeResourceName(group.EditableName, nameof(group.EditableName));
            var idx = _doc.Folders.FindIndex(f => f.Id == group.Id);
            if (idx < 0) return;

            var updatedFolder = _doc.Folders[idx] with { Name = safeName };
            _doc.Folders[idx] = updatedFolder;
            group.Folder = updatedFolder;
            await _workspaceRepo.SaveAsync(_doc);
            StatusBanner = $"Renamed folder to '{safeName}'.";
        }
        catch (Exception ex)
        {
            StatusBanner = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    private async Task DeleteFolderAsync(FolderGroupViewModel? group)
    {
        if (group is null) return;
        if (group.IsPendingCreation)
        {
            DiscardPendingFolder(group);
            return;
        }

        var childSubIds = _doc.Folders
            .Where(f => string.Equals(f.ParentId, group.Id, StringComparison.OrdinalIgnoreCase))
            .Select(f => f.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var removedIds = new HashSet<string>(childSubIds, StringComparer.OrdinalIgnoreCase) { group.Id };
        var remainingFolders = _doc.Folders.Where(f => !removedIds.Contains(f.Id)).ToList();
        if (remainingFolders.Count == 0)
        {
            StatusBanner = "At least one folder must remain in the workspace.";
            return;
        }

        // Prefer moving items to parent folder (when deleting a subfolder), otherwise first remaining root folder
        var fallbackId = (!string.IsNullOrWhiteSpace(group.Folder.ParentId) &&
                          remainingFolders.Any(f => string.Equals(f.Id, group.Folder.ParentId, StringComparison.OrdinalIgnoreCase)))
            ? group.Folder.ParentId!
            : remainingFolders[0].Id;

        for (var i = 0; i < _doc.Connections.Count; i++)
        {
            if (_doc.Connections[i].FolderId is { } fid && removedIds.Contains(fid))
            {
                _doc.Connections[i] = _doc.Connections[i] with { FolderId = fallbackId };
            }
        }

        _doc.Folders.RemoveAll(f => removedIds.Contains(f.Id));
        foreach (var rid in removedIds) _folderVmById.Remove(rid);
        await _workspaceRepo.SaveAsync(_doc);
        RebuildTreeAndFilteredList();
        StatusBanner = $"Removed folder '{group.Name}' (nodes moved safely).";
    }

    [RelayCommand]
    private async Task PruneStoppedContainersAsync()
    {
        if (ContainerPruneCallback is null) return;
        var ok = await ContainerPruneCallback();
        await RefreshEnginesAndWorkspaceAsync();
        StatusBanner = ok
            ? "Pruned stopped containers cleanly."
            : "No active container daemon socket found.";
    }

    [RelayCommand]
    private async Task ReclaimWslMemoryAsync()
    {
        if (WslReclaimMemoryCallback is null) return;
        using var _ = BeginBusyScope("Reclaiming WSL2 Linux pagecache (drop_caches)...");
        var ok = await WslReclaimMemoryCallback();
        await SampleTelemetryOnceAsync(CancellationToken.None);
        StatusBanner = ok
            ? "Reclaimed WSL2 cached memory without stopping distributions."
            : "No running WSL2 distribution found to reclaim memory from.";
    }

    [RelayCommand]
    private async Task ShutdownAllWslAsync()
    {
        if (WslShutdownAllCallback is null) return;
        await WslShutdownAllCallback();
        await RefreshEnginesAndWorkspaceAsync();
        await SampleTelemetryOnceAsync(CancellationToken.None);
        StatusBanner = "Shut down all WSL2 instances and released vmmem.";
    }

    [RelayCommand]
    private async Task OpenLocalPowerShellTabAsync()
    {
        var localNode = new ConnectionNode
        {
            Id = $"local-ps-{Guid.NewGuid():N}",
            Name = $"PowerShell ({HostMachineName})",
            Transport = TransportKind.LocalPty,
            Host = "localhost",
            Port = 0,
            SecurityPolicy = SessionSecurityPolicy.FromPreset(SecurityPreset.Standard)
        };
        await ConnectNodeAsync(new NodeItemViewModel(localNode));
    }

    [RelayCommand]
    private async Task DeleteSelectedCustomConnectionAsync()
    {
        if (SelectedNode is null || SelectedNode.IsManagedRuntime) return;
        var removedName = SelectedNode.Name;
        var removedId = SelectedNode.Id;

        var openTab = OpenTabs.FirstOrDefault(t => t.Node.Id == removedId);
        if (openTab is not null) CloseSessionTab(openTab);

        _doc.Connections.RemoveAll(c => c.Id == removedId);
        await _workspaceRepo.SaveAsync(_doc);
        RebuildTreeAndFilteredList();
        StatusBanner = $"Removed connection '{removedName}'.";
    }

    [RelayCommand]
    private void PreviewCreateSwitch()
    {
        if (_elevation is null) return;
        try
        {
            PendingElevationPreview = _elevation.BuildCreateVirtualSwitchPreview(NewSwitchNameInput, NewSwitchTypeInput);
        }
        catch (Exception ex)
        {
            StatusBanner = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    private void PreviewCustomAclRule()
    {
        if (_elevation is null || SelectedNode is null)
        {
            StatusBanner = "Select a target Hyper-V VM in the tree first.";
            return;
        }

        try
        {
            var realVmName = SelectedNode.LiveResource?.Name ?? SelectedNode.Name;
            PendingElevationPreview = _elevation.BuildCustomExtendedAclRulePreview(
                realVmName,
                AclDirectionInput,
                AclActionInput,
                AclProtocolInput,
                AclRemoteIpInput,
                AclRemotePortInput,
                AclWeightInput);
        }
        catch (Exception ex)
        {
            StatusBanner = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    private void PreviewResizeVhdx()
    {
        if (_elevation is null) return;
        try
        {
            PendingElevationPreview = _elevation.BuildResizeVhdxPreview(VhdxPathInput, VhdxNewSizeGbInput);
        }
        catch (Exception ex)
        {
            StatusBanner = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    private void PreviewGrantConsoleAccess()
    {
        if (_elevation is null || SelectedNode is null) return;
        try
        {
            var currentAccount = $"{Environment.UserDomainName}\\{Environment.UserName}";
            var realVmName = SelectedNode.LiveResource?.Name ?? SelectedNode.Name;
            PendingElevationPreview = _elevation.BuildGrantVmConnectAccessPreview(realVmName, currentAccount);
        }
        catch (Exception ex)
        {
            StatusBanner = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    private void PreviewIsolationAclForSelected()
    {
        if (_elevation is null || SelectedNode is null) return;
        try
        {
            var realVmName = SelectedNode.LiveResource?.Name ?? SelectedNode.Name;
            PendingElevationPreview = _elevation.BuildHyperVIsolationAclPreview(realVmName);
        }
        catch (Exception ex)
        {
            StatusBanner = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    private void CancelElevationPreview() => PendingElevationPreview = null;

    [RelayCommand]
    private async Task ApproveAndRunElevationAsync()
    {
        if (_elevation is null || PendingElevationPreview is null) return;
        var preview = PendingElevationPreview;
        PendingElevationPreview = null;

        try
        {
            var exit = await _elevation.ExecuteApprovedPreviewAsync(preview);
            StatusBanner = exit == 0
                ? $"Completed elevated task: {preview.Title}"
                : $"Elevated task exited with code {exit}.";
            await RefreshDiagnosticsAndSwitchesAsync();
            if (exit == 0 && ActiveSessionTab is not null && !IsDashboardSelected)
            {
                ActiveSessionTab.Handle?.Reconnect();
            }
        }
        catch (Exception ex)
        {
            StatusBanner = $"UAC task canceled or failed: {SecurityValidator.RedactSensitiveText(ex.Message)}";
        }
    }

    // Vault Commands
    [RelayCommand]
    private async Task AddCredentialAsync()
    {
        if (string.IsNullOrWhiteSpace(NewCredName) || string.IsNullOrEmpty(NewCredSecret)) return;
        try
        {
            var safeName = SecurityValidator.ValidateSafeResourceName(NewCredName, nameof(NewCredName));
            var meta = new CredentialMetadata
            {
                Name = safeName,
                Username = string.IsNullOrWhiteSpace(NewCredUsername) ? null : NewCredUsername.Trim(),
                Kind = CredentialKind.Password
            };

            await _vault.SetSecretAsync(meta.Id, NewCredSecret);
            NewCredSecret = string.Empty;
            NewCredName = string.Empty;
            NewCredUsername = string.Empty;

            _doc.Credentials.Add(meta);
            await _workspaceRepo.SaveAsync(_doc);
            SyncCredentialsList();
        SyncProxmoxClustersFromDoc();
            StatusBanner = $"Stored encrypted secret '{meta.Name}' in Vault.";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Vault error: {SecurityValidator.RedactSensitiveText(ex.Message)}";
        }
    }

    [RelayCommand]
    private async Task RemoveCredentialAsync(CredentialMetadata? cred)
    {
        if (cred is null) return;
        await _vault.DeleteSecretAsync(cred.Id);
        _doc.Credentials.RemoveAll(c => c.Id == cred.Id);
        await _workspaceRepo.SaveAsync(_doc);
        SyncCredentialsList();
        SyncProxmoxClustersFromDoc();
    }

    [RelayCommand]
    private async Task EnableOrUnlockMasterPasswordAsync()
    {
        if (string.IsNullOrEmpty(MasterPasswordInput)) return;
        var pwd = MasterPasswordInput;
        MasterPasswordInput = string.Empty;

        try
        {
            if (!_vault.HasMasterPassword)
            {
                await _vault.EnableMasterPasswordAsync(pwd);
                StatusBanner = "Enabled PBKDF2-SHA512 + DPAPI Master Password protection.";
            }
            else
            {
                var ok = await _vault.UnlockAsync(pwd);
                StatusBanner = ok ? "Vault unlocked." : "Incorrect Master Password.";
            }

            SyncVaultFlags();
        }
        catch (Exception ex)
        {
            StatusBanner = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    private void LockVaultNow()
    {
        _vault.Lock();
        SyncVaultFlags();
        StatusBanner = "Vault locked and decryption key wiped from memory.";
    }

    // New Connection & New VM Wizards
    [RelayCommand]
    private void OpenNewConnectionModal()
    {
        ConnSelectedFolder ??= AssignableFolders.FirstOrDefault(g => g.Id == "fld-servers") ?? AssignableFolders.FirstOrDefault();
        IsNewConnectionModalOpen = true;
    }

    [RelayCommand]
    private void CloseNewConnectionModal() => IsNewConnectionModalOpen = false;

    [RelayCommand]
    private async Task SaveNewConnectionAsync()
    {
        try
        {
            var safeName = SecurityValidator.ValidateSafeResourceName(ConnNameInput, nameof(ConnNameInput));
            var defaultFolder = ConnSelectedFolder?.Id
                ?? _doc.Folders.FirstOrDefault(f => f.Id == "fld-servers")?.Id
                ?? _doc.Folders.FirstOrDefault()?.Id;
            var node = new ConnectionNode
            {
                Name = safeName,
                FolderId = defaultFolder,
                Transport = ConnTransportInput,
                Host = string.IsNullOrWhiteSpace(ConnHostInput) ? "localhost" : ConnHostInput.Trim(),
                Port = Math.Clamp(ConnPortInput, 1, 65535),
                Username = string.IsNullOrWhiteSpace(ConnUserInput) ? ConnSelectedCredential?.Username : ConnUserInput.Trim(),
                PrivateKeyPath = IsModalSshOrSftp && !string.IsNullOrWhiteSpace(ConnPrivateKeyPathInput)
                    ? ConnPrivateKeyPathInput.Trim()
                    : null,
                CredentialId = ConnSelectedCredential?.Id,
                SecurityPolicy = SessionSecurityPolicy.FromPreset(ConnPresetInput)
            };

            _doc.Connections.Add(node);
            await _workspaceRepo.SaveAsync(_doc);
            IsNewConnectionModalOpen = false;
            ConnNameInput = string.Empty;
            ConnPrivateKeyPathInput = string.Empty;
            await RefreshEnginesAndWorkspaceAsync();
            StatusBanner = $"Added connection '{node.Name}'.";
        }
        catch (Exception ex)
        {
            StatusBanner = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    [RelayCommand]
    private void OpenNewVmModal() => IsNewVmModalOpen = true;

    [RelayCommand]
    private void CloseNewVmModal() => IsNewVmModalOpen = false;

    [RelayCommand]
    private async Task CreateNewVmAsync()
    {
        var hv = FindEngine("hyperv");
        if (hv is null)
        {
            StatusBanner = "Hyper-V engine is not available.";
            return;
        }

        try
        {
            var spec = new VmCreateSpec
            {
                Name = VmNameInput,
                GuestOs = VmGuestOsInput,
                CpuCores = VmCpuInput,
                MemoryMB = VmMemoryMbInput,
                DiskSizeGB = VmDiskGbInput,
                EnableTpm = VmGuestOsInput == GuestOsKind.Windows,
                ApplyIsolatedLanBlockAcl = VmApplyIsolationAcl,
                AllowedNasSmbIp = string.IsNullOrWhiteSpace(VmAllowedSmbIpInput) ? null : VmAllowedSmbIpInput.Trim()
            };

            var createdGuid = await hv.CreateVmAsync(spec);
            IsNewVmModalOpen = false;
            await RefreshEnginesAndWorkspaceAsync();

            if (spec.ApplyIsolatedLanBlockAcl && _elevation is not null)
            {
                PendingElevationPreview = _elevation.BuildHyperVIsolationAclPreview(spec.Name, spec.AllowedNasSmbIp);
            }

            VmNameInput = string.Empty;
            StatusBanner = $"Created VM ({createdGuid}).";
        }
        catch (Exception ex)
        {
            StatusBanner = $"Create VM failed: {SecurityValidator.RedactSensitiveText(ex.Message)}";
        }
    }

    public void Dispose()
    {
        RemoteGateway.Dispose();
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        foreach (var tab in OpenTabs) tab.Dispose();
    }

    // ==================== Tailscale Mobile Remote Console Orchestration ====================
    private void ConfigureRemoteGatewayCallbacks()
    {
        RemoteNodeSummaryDto MapRemoteNode(NodeItemViewModel n)
        {
            var hasGuestSsh = n.Node.Transport == TransportKind.HyperVConsole &&
                              n.EffectiveOs == GuestOsKind.Linux &&
                              !string.IsNullOrWhiteSpace(n.LiveResource?.IpAddress);
            var canTerm = n.Node.Transport is TransportKind.Ssh or TransportKind.LocalPty ||
                          (n.Node.Transport == TransportKind.HyperVConsole && n.EffectiveOs == GuestOsKind.Linux && (n.Node.PreferDirectConnect || hasGuestSsh));
            var canScreen = n.Node.Transport is TransportKind.Rdp or TransportKind.HyperVConsole &&
                            (!n.IsManagedRuntime || n.IsRunning);
            return new RemoteNodeSummaryDto(
                n.Id,
                n.Name,
                n.ProtocolBadge,
                n.StatePillText,
                n.IsRunning,
                n.IsManagedRuntime,
                canTerm,
                canScreen,
                n.MetricTopLine,
                n.DetailLine);
        }

        RemoteFolderGroupDto MapRemoteFolder(FolderGroupViewModel grp) =>
            new(
                grp.Id,
                grp.Name,
                grp.Items.Select(MapRemoteNode).ToList(),
                grp.SubFolders.Select(MapRemoteFolder).ToList());

        RemoteGateway.StateSnapshotProvider = async () =>
        {
            RemoteHostStateDto BuildSnapshot()
            {
                var nodes = FilteredNodes.Select(MapRemoteNode).ToList();
                var folders = FolderGroups.Select(MapRemoteFolder).ToList();

                return new RemoteHostStateDto(
                    HostMachineName,
                    CpuSummaryText,
                    CpuHealthText,
                    RamSummaryText,
                    RamHealthText,
                    RamRatioPercent,
                    HasRunningBatchStopTargets,
                    folders,
                    nodes);
            }

            return Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess()
                ? BuildSnapshot()
                : await Dispatcher.UIThread.InvokeAsync(BuildSnapshot);
        };

        RemoteGateway.PowerActionHandler = async (nodeId, action) =>
        {
            async Task<string> RunOnUiAsync()
            {
                if (action == "batch-stop")
                {
                    await StopAllLabResourcesAsync();
                    return StatusBanner;
                }

                if (!_nodeVmById.TryGetValue(nodeId, out var target) || target.Node.Runtime is not { } rt)
                {
                    return Loc["Remote.ErrTargetNotFound"];
                }

                var eng = FindEngine(rt.EngineId);
                if (eng is null) return Loc["Remote.ErrEngineUnavailable"];

                var label = action switch
                {
                    "start" => Loc["State.Starting"],
                    "save" => Loc["State.Saving"],
                    "restart" => Loc["State.Restarting"],
                    _ => Loc["State.Stopping"]
                };

                using var _ = target.BeginActivity(label);
                switch (action)
                {
                    case "start": await eng.StartAsync(rt.ResourceId); break;
                    case "save": await eng.SaveStateAsync(rt.ResourceId); break;
                    case "restart": await eng.RestartAsync(rt.ResourceId); break;
                    case "shutdown": await eng.ShutdownAsync(rt.ResourceId); break;
                    default: return Loc["Remote.ErrUnsupportedAction"];
                }
                await RefreshEnginesAndWorkspaceAsync();
                return string.Format(Loc["Remote.CmdExecutedFmt"], target.Name, label);
            }

            return Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess()
                ? await RunOnUiAsync()
                : await Dispatcher.UIThread.InvokeAsync(RunOnUiAsync);
        };

        RemoteGateway.TerminalBridgeFactory = async (targetId, ct) =>
        {
            if (RemoteNodeTerminalFactory is null)
            {
                throw new InvalidOperationException(Loc["Remote.ErrTermBridgeUninit"]);
            }

            if (targetId == "__host_ps__")
            {
                var psNode = new ConnectionNode
                {
                    Name = $"PowerShell ({HostMachineName})",
                    Transport = TransportKind.LocalPty,
                    Host = "localhost"
                };
                return await RemoteNodeTerminalFactory(psNode, null, ct);
            }

            ConnectionNode? conn = null;
            NodeItemViewModel? vmItem = null;
            void Lookup()
            {
                if (_nodeVmById.TryGetValue(targetId, out var found))
                {
                    vmItem = found;
                    conn = found.Node;
                }
            }
            if (Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess()) Lookup();
            else await Dispatcher.UIThread.InvokeAsync(Lookup);

            if (conn is null || vmItem is null)
            {
                throw new InvalidOperationException(Loc["Remote.ErrTargetNotFound"]);
            }

            if (conn.Transport == TransportKind.HyperVConsole && vmItem.EffectiveOs == GuestOsKind.Linux)
            {
                var ip = vmItem.LiveResource?.IpAddress;
                if (string.IsNullOrWhiteSpace(ip))
                {
                    throw new InvalidOperationException(Loc["Remote.ErrLinuxIpMissing"]);
                }
                conn = conn with { Transport = TransportKind.Ssh, Host = ip, Port = 22 };
            }

            string? secret = null;
            if (!string.IsNullOrWhiteSpace(conn.CredentialId))
            {
                secret = await _vault.GetSecretAsync(conn.CredentialId, ct);
                if (string.IsNullOrWhiteSpace(conn.Username) &&
                    _doc.Credentials.FirstOrDefault(c => c.Id == conn.CredentialId)?.Username is { Length: > 0 } u)
                {
                    conn = conn with { Username = u };
                }
            }

            return await RemoteNodeTerminalFactory(conn, secret, ct);
        };

        RemoteGateway.ScreenBridgeFactory = async (targetId, ct) =>
        {
            async Task<IRemoteScreenBridge?> OpenAndCreateOnUiAsync()
            {
                if (!_nodeVmById.TryGetValue(targetId, out var nodeVm))
                {
                    throw new InvalidOperationException(Loc["Remote.ErrTargetNotFound"]);
                }

                EnsureHostWindowRestoredCallback?.Invoke();
                var openTab = OpenTabs.FirstOrDefault(t => string.Equals(t.Node.Id, targetId, StringComparison.OrdinalIgnoreCase));
                if (openTab is null)
                {
                    openTab = await ConnectNodeCoreAsync(nodeVm, forceNewTab: false, autoSelectCreated: true);
                }
                else
                {
                    SelectSessionTab(openTab);
                }

                return openTab?.Handle?.CreateRemoteScreenBridge();
            }

            var bridge = Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess()
                ? await OpenAndCreateOnUiAsync()
                : await Dispatcher.UIThread.InvokeAsync(OpenAndCreateOnUiAsync);

            return bridge ?? throw new InvalidOperationException(Loc["Remote.ErrScreenBridgeUnsupported"]);
        };
    }

    [RelayCommand]
    public async Task ToggleRemoteConsoleAsync()
    {
        if (IsRemoteConsoleRunning)
        {
            RemoteGateway.Stop();
            SyncRemoteGatewayStatusFields();
            StatusBanner = Loc["Remote.StoppedToast"];
            return;
        }

        _doc.RemoteConsolePort = Math.Clamp(RemoteConsolePort, 1024, 65535);
        await _workspaceRepo.SaveAsync(_doc);
        StartRemoteConsoleInternal();
    }

    public void StartRemoteConsoleInternal(bool loopbackOnlyForTest = false)
    {
        try
        {
            RemoteGateway.Start(RemoteConsolePort, loopbackOnlyForTest);
            SyncRemoteGatewayStatusFields();
            StatusBanner = string.Format(Loc["Remote.StartedToastFmt"], RemoteConsoleUrl, RemoteConsolePin);
        }
        catch (Exception ex)
        {
            var safe = SecurityValidator.RedactSensitiveText(ex.Message);
            StatusBanner = string.Format(Loc["Remote.BindFailedFmt"], safe);
        }
    }

    [RelayCommand]
    public void RegenerateRemoteConsolePin()
    {
        RemoteConsolePin = RemoteGateway.RegeneratePin();
        StatusBanner = Loc["Remote.PinRegeneratedToast"];
    }

    [RelayCommand]
    public async Task CopyRemoteConsoleUrlAsync()
    {
        if (string.IsNullOrWhiteSpace(RemoteConsoleUrl)) return;
        if (CopyTextToClipboardCallback is not null)
        {
            await CopyTextToClipboardCallback(RemoteConsoleUrl);
        }
        StatusBanner = string.Format(Loc["Remote.UrlCopiedToastFmt"], RemoteConsoleUrl);
    }

    private void SyncRemoteGatewayStatusFields()
    {
        IsRemoteConsoleRunning = RemoteGateway.IsRunning;
        RemoteConsolePin = RemoteGateway.AccessPin;
        RemoteConsoleUrl = RemoteGateway.PrimaryAccessUrl;
        var tsIp = RemoteGateway.DetectedTailscaleIp ?? TailscaleRemoteWebGateway.DetectTailscaleIpv4()?.ToString();
        RemoteTailscaleStatusText = !string.IsNullOrWhiteSpace(tsIp)
            ? string.Format(Loc["Remote.TailscaleDetectedFmt"], tsIp)
            : Loc["Remote.TailscaleLocalOnly"];
    }

    private async Task RunSelectedEngineOpAsync(string verb, string activityLabel, Func<IRuntimeEngine, string, Task> action)
    {
        var targetNode = SelectedNode;
        if (targetNode?.Node.Runtime is not { } rt) return;
        var eng = FindEngine(rt.EngineId);
        if (eng is null) return;

        using var act = targetNode.BeginActivity(activityLabel);
        RefreshDashboardOperationalBoards();
        using var _ = BeginBusyScope($"{activityLabel}: '{targetNode.Name}'...");
        try
        {
            await action(eng, rt.ResourceId);
            await RefreshEnginesAndWorkspaceAsync();
            StatusBanner = $"{verb} completed for '{targetNode.Name}'.";
        }
        catch (Exception ex)
        {
            var safe = SecurityValidator.RedactSensitiveText(ex.Message);
            StatusBanner = $"{verb} failed: {safe}";
            LastDiagnosticError = SessionErrorDiagnostic.FromException(string.Format(Loc["Error.EngineOpFailedFmt"], verb), targetNode.Node, ex);
        }
        finally
        {
            RefreshDashboardOperationalBoards();
        }
    }

    private async Task RefreshEnginesAndWorkspaceAsync(CancellationToken ct = default)
    {
        // Query all runtime engines concurrently off the UI thread so startup & refresh never stall!
        var enginesSnapshot = _engines.ToArray();
        var perEngineTasks = enginesSnapshot.Select(eng => Task.Run(async () =>
        {
            try
            {
                if (!eng.IsSupported) return (Items: (IReadOnlyList<ComputeResource>)[], Error: (string?)null);
                var items = await eng.ListResourcesAsync(ct);
                return (Items: items, Error: (string?)null);
            }
            catch (Exception ex)
            {
                return (Items: (IReadOnlyList<ComputeResource>)[], Error: $"{eng.DisplayName}: {SecurityValidator.RedactSensitiveText(ex.Message)}");
            }
        }, ct));

        var results = await Task.WhenAll(perEngineTasks);
        var discovered = new List<ComputeResource>();
        foreach (var r in results)
        {
            if (r.Error is not null) StatusBanner = r.Error;
            if (r.Items.Count > 0) discovered.AddRange(r.Items);
        }

        if (WorkspaceRepository.MergeDiscoveredResources(_doc, discovered))
        {
            await _workspaceRepo.SaveAsync(_doc, ct);
        }

        _latestResources = discovered.ToDictionary(
            r => $"{r.EngineId}:{r.ResourceId}",
            r => r,
            StringComparer.OrdinalIgnoreCase);

        RebuildTreeAndFilteredList();
        OnPropertyChanged(nameof(ShowInitialLoadingOverlay));
    }

    private Dictionary<string, ComputeResource> _latestResources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, NodeItemViewModel> _nodeVmById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FolderGroupViewModel> _folderVmById = new(StringComparer.OrdinalIgnoreCase);

    private static void SyncObservableList<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
    {
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(target[i]))
            {
                target.RemoveAt(i);
            }
        }

        for (var i = 0; i < desired.Count; i++)
        {
            if (i < target.Count && EqualityComparer<T>.Default.Equals(target[i], desired[i]))
            {
                continue;
            }

            var existingIdx = target.IndexOf(desired[i]);
            if (existingIdx >= 0)
            {
                target.Move(existingIdx, i);
            }
            else
            {
                target.Insert(i, desired[i]);
            }
        }
    }

    private void RebuildTreeAndFilteredList()
    {
        var prevSelectedId = SelectedNode?.Id;
        var query = SearchQuery.Trim();

        var orderedFolders = _doc.Folders.OrderBy(f => f.SortOrder).ToList();
        var rootFolderIds = orderedFolders
            .Where(f => string.IsNullOrWhiteSpace(f.ParentId))
            .Select(f => f.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var desiredItemsByFolder = new Dictionary<string, List<NodeItemViewModel>>(StringComparer.OrdinalIgnoreCase);
        var activeFolderIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var f in orderedFolders)
        {
            activeFolderIds.Add(f.Id);
            if (!_folderVmById.TryGetValue(f.Id, out var grp))
            {
                grp = new FolderGroupViewModel(f)
                {
                    InlineRenameCommitCallback = async (g, newName) =>
                    {
                        g.EditableName = newName;
                        await SaveFolderRenameAsync(g);
                    }
                };
                _folderVmById[f.Id] = grp;
            }
            else
            {
                grp.Folder = f;
            }
            desiredItemsByFolder[f.Id] = [];
        }

        foreach (var staleFid in _folderVmById.Keys.Where(k => !activeFolderIds.Contains(k)).ToList())
        {
            _folderVmById.Remove(staleFid);
        }

        // Build 2-level hierarchy: roots (ParentId empty or orphaned) + their 2nd-level SubFolders
        var desiredRootFolders = new List<FolderGroupViewModel>();
        var subsByRootId = new Dictionary<string, List<FolderGroupViewModel>>(StringComparer.OrdinalIgnoreCase);

        foreach (var f in orderedFolders)
        {
            var grp = _folderVmById[f.Id];
            if (!string.IsNullOrWhiteSpace(f.ParentId) && rootFolderIds.Contains(f.ParentId) && !string.Equals(f.ParentId, f.Id, StringComparison.OrdinalIgnoreCase))
            {
                if (!subsByRootId.TryGetValue(f.ParentId, out var subList))
                {
                    subList = [];
                    subsByRootId[f.ParentId] = subList;
                }
                subList.Add(grp);
            }
            else
            {
                desiredRootFolders.Add(grp);
            }
        }

        var fallbackFolderId = desiredRootFolders.FirstOrDefault()?.Id ?? orderedFolders.FirstOrDefault()?.Id;
        var desiredFilteredNodes = new List<NodeItemViewModel>();
        var activeConnIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var conn in _doc.Connections.OrderBy(c => c.SortOrder).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            activeConnIds.Add(conn.Id);
            ComputeResource? live = null;
            if (conn.Runtime is not null)
            {
                _latestResources.TryGetValue($"{conn.Runtime.EngineId}:{conn.Runtime.ResourceId}", out live);
            }

            if (!_nodeVmById.TryGetValue(conn.Id, out var vm))
            {
                vm = new NodeItemViewModel(conn, live)
                {
                    InlineRenameCommitCallback = CommitInlineNodeRenameAsync
                };
                _nodeVmById[conn.Id] = vm;
            }
            else
            {
                vm.UpdateFrom(conn, live);
            }

            if (OnlyRunningFilter && !vm.IsRunning) continue;
            if (!string.IsNullOrEmpty(query) &&
                !vm.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !vm.ProtocolBadge.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !conn.Host.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            desiredFilteredNodes.Add(vm);
            if (conn.FolderId is not null && desiredItemsByFolder.TryGetValue(conn.FolderId, out var bucket))
            {
                bucket.Add(vm);
            }
            else if (fallbackFolderId is not null && desiredItemsByFolder.TryGetValue(fallbackFolderId, out var fallbackBucket))
            {
                fallbackBucket.Add(vm);
            }
        }

        foreach (var staleId in _nodeVmById.Keys.Where(k => !activeConnIds.Contains(k)).ToList())
        {
            _nodeVmById.Remove(staleId);
        }

        SyncObservableList(FilteredNodes, desiredFilteredNodes);

        var flattenedAssignable = new List<FolderGroupViewModel>(orderedFolders.Count);
        foreach (var rootGrp in desiredRootFolders)
        {
            SyncObservableList(rootGrp.Items, desiredItemsByFolder[rootGrp.Folder.Id]);
            var desiredSubs = subsByRootId.TryGetValue(rootGrp.Folder.Id, out var subs) ? subs : [];
            foreach (var subGrp in desiredSubs)
            {
                SyncObservableList(subGrp.Items, desiredItemsByFolder[subGrp.Folder.Id]);
                subGrp.NotifyCountChanged();
            }
            SyncObservableList(rootGrp.SubFolders, desiredSubs);
            rootGrp.NotifyCountChanged();

            flattenedAssignable.Add(rootGrp);
            flattenedAssignable.AddRange(desiredSubs);
        }
        SyncObservableList(FolderGroups, desiredRootFolders);
        SyncObservableList(AssignableFolders, flattenedAssignable);

        // Update Quick Batch Stop summary & visibility
        var labIds = _doc.Folders.Where(f => f.AllowBatchPowerOff).Select(f => f.Id).ToHashSet();
        var runningLabs = FilteredNodes.Where(n => n.IsRunning && n.Node.FolderId is not null && labIds.Contains(n.Node.FolderId)).ToList();
        var labGb = runningLabs.Sum(n => n.LiveResource?.MemoryAssignedMB ?? 0) / 1024.0;
        LabStatusSummary = $"{runningLabs.Count} running · {labGb:0.0} GB";
        HasRunningBatchStopTargets = runningLabs.Count > 0;
        OnPropertyChanged(nameof(ShowWarmStartupSyncBanner));
        RefreshDashboardOperationalBoards();

        var nextSelected = FilteredNodes.FirstOrDefault(n => n.Id == prevSelectedId) ?? FilteredNodes.FirstOrDefault();
        if (!ReferenceEquals(SelectedNode, nextSelected))
        {
            SelectedNode = nextSelected;
        }
        else if (SelectedNode is not null)
        {
            OnPropertyChanged(nameof(SelectedLoadSummary));
            OnPropertyChanged(nameof(SelectedSwitchSummary));
            OnPropertyChanged(nameof(SelectedUptimeSummary));
        }
    }

    private void RefreshDashboardOperationalBoards()
    {
        // 1. Quick Launch: Pinned nodes first, then most recently launched, padded up to 6 tiles
        var quick = FilteredNodes
            .OrderByDescending(n => n.IsPinned)
            .ThenByDescending(n => n.Node.LastConnectedAt ?? DateTimeOffset.MinValue)
            .Take(6)
            .ToList();
        SyncObservableList(QuickLaunchNodes, quick);

        // 2. Active Control Board: Running / transitioning managed resources + remote hosts with open session tabs
        var openNodeIds = OpenTabs.Select(t => t.Node.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var active = FilteredNodes
            .Where(n => n.IsRunning || n.ShowSpinner || openNodeIds.Contains(n.Id))
            .OrderByDescending(n => n.ShowSpinner)
            .ThenByDescending(n => n.IsRunning)
            .ToList();
        SyncObservableList(ActiveControlNodes, active);
        OnPropertyChanged(nameof(HasNoActiveControlNodes));
    }

    private async Task LoadSnapshotsForSelectedAsync(NodeItemViewModel nodeVm)
    {
        SelectedSnapshots.Clear();
        if (nodeVm.Node.Runtime is not { } rt) return;
        var eng = FindEngine(rt.EngineId);
        if (eng is null) return;

        try
        {
            var snaps = await eng.ListSnapshotsAsync(rt.ResourceId);
            foreach (var s in snaps) SelectedSnapshots.Add(s);
        }
        catch
        {
            // Ignore snapshot query errors on non-accessible VMs
        }
    }

    private async Task RefreshDiagnosticsAndSwitchesAsync()
    {
        Diagnostics.Clear();
        VirtualSwitches.Clear();

        foreach (var eng in _engines)
        {
            try
            {
                var checks = await eng.DiagnoseAsync();
                foreach (var c in checks) Diagnostics.Add(c);

                if (eng.IsSupported)
                {
                    var sws = await eng.ListSwitchesAsync();
                    foreach (var sw in sws) VirtualSwitches.Add(sw);
                }
            }
            catch (Exception ex)
            {
                Diagnostics.Add(new DiagnosticCheck
                {
                    Title = eng.DisplayName,
                    Severity = DiagnosticSeverity.Error,
                    Detail = SecurityValidator.RedactSensitiveText(ex.Message)
                });
            }
        }
    }

    private void SyncVaultFlags()
    {
        VaultHasMasterPassword = _vault.HasMasterPassword;
        VaultIsLocked = _vault.IsLocked;
    }

    private void SyncCredentialsList()
    {
        var prevEditId = EditNodeCredential?.Id;
        var prevConnId = ConnSelectedCredential?.Id;
        Credentials.Clear();
        foreach (var c in _doc.Credentials) Credentials.Add(c);
        RebuildVaultDropdownOptions();
        EditNodeCredential = prevEditId is null ? null : Credentials.FirstOrDefault(c => c.Id == prevEditId);
        ConnSelectedCredential = prevConnId is null ? null : Credentials.FirstOrDefault(c => c.Id == prevConnId);
        _syncingVaultOption = true;
        try
        {
            InspectorVaultOption = FindVaultOptionFor(EditNodeCredential);
            ModalVaultOption = FindVaultOptionFor(ConnSelectedCredential);
        }
        finally
        {
            _syncingVaultOption = false;
        }
    }

    private void RebuildVaultDropdownOptions()
    {
        _syncingVaultOption = true;
        try
        {
            VaultDropdownOptions.Clear();
            foreach (var c in Credentials)
            {
                VaultDropdownOptions.Add(new VaultDropdownOption(c, c.Name, IsAddNewAction: false));
            }
            VaultDropdownOptions.Add(new VaultDropdownOption(null, Loc["Vault.QuickAddBtn"], IsAddNewAction: true));

            InspectorVaultOption = FindVaultOptionFor(EditNodeCredential);
            ModalVaultOption = FindVaultOptionFor(ConnSelectedCredential);
        }
        finally
        {
            _syncingVaultOption = false;
        }
    }

    private IRuntimeEngine? FindEngine(string engineId) =>
        _engines.FirstOrDefault(e => string.Equals(e.EngineId, engineId, StringComparison.OrdinalIgnoreCase));

    private void StartBackgroundTelemetryLoop()
    {
        _pollCts = new CancellationTokenSource();
        var token = _pollCts.Token;

        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2.5));
            var tick = 0;
            while (await timer.WaitForNextTickAsync(token))
            {
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    await SampleTelemetryOnceAsync(token);
                    if (++tick % 2 == 0)
                    {
                        await RefreshEnginesAndWorkspaceAsync(token);
                    }
                });
            }
        }, token);
    }

    private static readonly IBrush[] VmSegmentPalette =
    [
        new SolidColorBrush(Color.Parse("#4F74F3")),
        new SolidColorBrush(Color.Parse("#F59E0B")),
        new SolidColorBrush(Color.Parse("#22C55E")),
        new SolidColorBrush(Color.Parse("#22D3EE"))
    ];
    private static readonly IBrush HostSegmentBrush = new SolidColorBrush(Color.Parse("#525B72"));

    private async Task SampleTelemetryOnceAsync(CancellationToken ct)
    {
        var sample = await _hostMonitor.SampleAsync(ct);
        var usedGb = sample.UsedMemoryMB / 1024.0;
        var totalGb = Math.Max(0.1, sample.TotalMemoryMB / 1024.0);
        var freeGb = sample.FreeMemoryMB / 1024.0;

        CpuSummaryText = $"CPU {sample.CpuPercent:0}%";
        CpuRatioPercent = Math.Clamp(sample.CpuPercent, 0, 100);
        RamSummaryText = $"RAM {usedGb:0.0} / {totalGb:0.0} GB";
        RamDetailSubtext = $"Free {freeGb:0.0} GB";
        RamRatioPercent = Math.Clamp(usedGb * 100.0 / totalGb, 0, 100);

        if (_cpuHistory.Count >= 24) _cpuHistory.RemoveAt(0);
        _cpuHistory.Add(sample.CpuPercent);
        CpuHistoryValues = _cpuHistory.ToArray();

        // Build multi-segment memory breakdown (Host OS + Top Running VMs, matching v4 mockup!)
        var runningVms = FilteredNodes
            .Where(n => n.LiveResource is { State: ResourceState.Running, MemoryAssignedMB: > 0 } &&
                        n.Node.Runtime?.EngineId.StartsWith("proxmox:", StringComparison.OrdinalIgnoreCase) != true)
            .OrderByDescending(n => n.LiveResource!.MemoryAssignedMB)
            .Take(4)
            .ToList();

        var vmTotalGb = runningVms.Sum(v => v.LiveResource!.MemoryAssignedMB / 1024.0);
        var hostOnlyGb = Math.Max(0.5, usedGb - vmTotalGb);

        var segs = new List<MemorySegmentItem>
        {
            new($"Host {hostOnlyGb:0.0}G", hostOnlyGb * 100.0 / totalGb, HostSegmentBrush)
        };

        for (var i = 0; i < runningVms.Count; i++)
        {
            var vGb = runningVms[i].LiveResource!.MemoryAssignedMB / 1024.0;
            segs.Add(new($"{runningVms[i].Name} {vGb:0.0}G", vGb * 100.0 / totalGb, VmSegmentPalette[i % VmSegmentPalette.Length]));
        }

        MemorySegments = segs;
        SyncObservableList(MemoryLegendItems, segs);

        // Build per-VM & per-connected-host CPU breakdown chips for Dashboard CPU Card
        var cpuItems = new List<MemorySegmentItem>
        {
            new($"Host {sample.CpuPercent:0}%", sample.CpuPercent, HostSegmentBrush)
        };
        var cpuTargets = FilteredNodes
            .Where(n => (n.LiveResource is { State: ResourceState.Running } lr && lr.Kind is ComputeKind.VirtualMachine or ComputeKind.LxcContainer) ||
                        n.RemoteTelemetry is not null)
            .Select(n => (
                Node: n,
                Pct: n.LiveResource is { State: ResourceState.Running } lr
                    ? lr.CpuUsagePercent
                    : n.RemoteTelemetry!.CpuPercent))
            .OrderByDescending(x => x.Pct)
            .Take(4)
            .ToList();

        for (var i = 0; i < cpuTargets.Count; i++)
        {
            cpuItems.Add(new(
                $"{cpuTargets[i].Node.Name} {cpuTargets[i].Pct:0}%",
                cpuTargets[i].Pct,
                VmSegmentPalette[i % VmSegmentPalette.Length]));
        }
        SyncObservableList(CpuLegendItems, cpuItems);

        OnPropertyChanged(nameof(SelectedLoadSummary));
        OnPropertyChanged(nameof(SelectedUptimeSummary));
    }
}









