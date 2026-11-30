using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VDesk.Application.Localization;
using VDesk.Domain;
using VDesk.UI.Shared.Abstractions;
using VDesk.UI.Shared.Themes;

namespace VDesk.UI.Shared.ViewModels;

public sealed partial class NodeItemViewModel : ObservableObject
{
    private static int _activeInitialEngineSyncCount;
    public static bool IsInitialEngineSyncActive => Volatile.Read(ref _activeInitialEngineSyncCount) > 0;
    public static void BeginInitialEngineSync() => Interlocked.Increment(ref _activeInitialEngineSyncCount);
    public static void EndInitialEngineSync() => Interlocked.Decrement(ref _activeInitialEngineSyncCount);

    private static readonly IBrush OnlineBrush = new SolidColorBrush(Color.Parse("#22C55E"));
    private static readonly IBrush SavedBrush = new SolidColorBrush(Color.Parse("#F59E0B"));
    private static readonly IBrush OffBrush = new SolidColorBrush(Color.Parse("#64748B"));
    private static readonly IBrush RemoteBrush = new SolidColorBrush(Color.Parse("#4F74F3"));

    // Cached Crisp Vector OS & Protocol Icons (24x24 viewBox, pure managed PathGeometry so headless unit tests work without GPU context!)
    public static readonly Geometry GeoOsWindows = PathGeometry.Parse("F0 M4.5,3 H11.2 V11.2 H3 V4.5 A1.5,1.5 0 0,1 4.5,3 Z M12.8,3 H19.5 A1.5,1.5 0 0,1 21,4.5 V11.2 H12.8 Z M3,12.8 H11.2 V21 H4.5 A1.5,1.5 0 0,1 3,19.5 Z M12.8,12.8 H21 V19.5 A1.5,1.5 0 0,1 19.5,21 H12.8 Z");
    public static readonly Geometry GeoOsLinux = PathGeometry.Parse("F0 M12,2.0 C14.9,2.0 16.4,4.0 16.4,6.9 C16.4,8.3 17.8,10.3 19.5,12.5 C20.6,14.0 20.5,16.2 19.3,17.5 C18.5,18.3 17.6,18.8 16.8,19.0 L17.9,21.3 H13.4 L12.9,19.8 H11.1 L10.6,21.3 H6.1 L7.2,19.0 C6.4,18.8 5.5,18.3 4.7,17.5 C3.5,16.2 3.4,14.0 4.5,12.5 C6.2,10.3 7.6,8.3 7.6,6.9 C7.6,4.0 9.1,2.0 12,2.0 Z M9.9,4.45 A1.15,1.15 0 1,0 9.9,6.75 A1.15,1.15 0 1,0 9.9,4.45 Z M14.1,4.45 A1.15,1.15 0 1,0 14.1,6.75 A1.15,1.15 0 1,0 14.1,4.45 Z M12,7.6 L14.6,9.1 L12,10.4 L9.4,9.1 Z M12,11.1 C14.5,11.1 16.0,12.9 16.0,15.5 C16.0,17.7 14.3,18.9 12,18.9 C9.7,18.9 8.0,17.7 8.0,15.5 C8.0,12.9 9.5,11.1 12,11.1 Z");
    public static readonly Geometry GeoOsContainer = PathGeometry.Parse("F0 M12,2.3 L20.8,7.2 V16.8 L12,21.7 L3.2,16.8 V7.2 Z M12,4.5 L6,7.8 L12,11.1 L18,7.8 Z M5.1,9.5 V15.7 L11.1,19 V12.8 Z M12.9,12.8 V19 L18.9,15.7 V9.5 Z");
    public static readonly Geometry GeoMonitor = PathGeometry.Parse("F0 M4.5,3.5 H19.5 A2.5,2.5 0 0,1 22,6 V14.5 A2.5,2.5 0 0,1 19.5,17 H13 V19.2 H16.5 A0.9,0.9 0 0,1 16.5,21 H7.5 A0.9,0.9 0 0,1 7.5,19.2 H11 V17 H4.5 A2.5,2.5 0 0,1 2,14.5 V6 A2.5,2.5 0 0,1 4.5,3.5 Z M4.5,5.3 A0.7,0.7 0 0,0 3.8,6 V14.5 A0.7,0.7 0 0,0 4.5,15.2 H19.5 A0.7,0.7 0 0,0 20.2,14.5 V6 A0.7,0.7 0 0,0 19.5,5.3 Z");
    public static readonly Geometry GeoTerminal = PathGeometry.Parse("F0 M4.8,5.6 L10.9,11.2 L4.8,16.8 A0.95,0.95 0 0,1 3.5,15.4 L8.1,11.2 L3.5,7 A0.95,0.95 0 0,1 4.8,5.6 Z M11.5,16.5 H20 A0.95,0.95 0 0,1 20,18.4 H11.5 A0.95,0.95 0 0,1 11.5,16.5 Z");
    public static readonly Geometry GeoFolder = PathGeometry.Parse("F0 M4.5,4.5 H9.4 L11.4,6.5 H19.5 A2,2 0 0,1 21.5,8.5 V18 A2,2 0 0,1 19.5,20 H4.5 A2,2 0 0,1 2.5,18 V6.5 A2,2 0 0,1 4.5,4.5 Z M4.5,6.3 V18.2 H19.5 V8.3 H10.7 L8.7,6.3 Z");
    public static readonly Geometry GeoStar = PathGeometry.Parse("F0 M12,2.4 L14.9,8.3 L21.4,9.2 L16.7,13.8 L17.8,20.3 L12,17.2 L6.2,20.3 L7.3,13.8 L2.6,9.2 L9.1,8.3 Z");

    [ObservableProperty] private ConnectionNode _node;
    [ObservableProperty] private ComputeResource? _liveResource;
    [ObservableProperty] private RemoteHostTelemetry? _remoteTelemetry;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isBusySpinnerVisible;
    [ObservableProperty] private string? _busyActivityText;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string _editableName;

    public Func<NodeItemViewModel, string, Task>? InlineRenameCommitCallback { get; set; }

    public NodeItemViewModel(ConnectionNode node, ComputeResource? liveResource = null)
    {
        _node = node;
        _liveResource = liveResource;
        _editableName = node.Name;
    }

    public void BeginInlineRename()
    {
        EditableName = Node.Name;
        IsEditing = true;
    }

    public async Task CommitInlineRenameAsync()
    {
        if (!IsEditing) return;
        IsEditing = false;
        var trimmed = EditableName.Trim();
        if (!string.IsNullOrEmpty(trimmed) && trimmed != Node.Name && InlineRenameCommitCallback is not null)
        {
            await InlineRenameCommitCallback(this, trimmed);
        }
        else
        {
            EditableName = Node.Name;
        }
    }

    public void CancelInlineRename()
    {
        EditableName = Node.Name;
        IsEditing = false;
    }

    partial void OnIsSelectedChanged(bool value) =>
        OnPropertyChanged(nameof(TreeNameForeground));

    partial void OnIsBusySpinnerVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSpinner));
        OnPropertyChanged(nameof(ActiveSpinnerLabel));
        OnPropertyChanged(nameof(TreeRightMetric));
        OnPropertyChanged(nameof(TreeRightMetricBrush));
    }

    partial void OnBusyActivityTextChanged(string? value)
    {
        OnPropertyChanged(nameof(ShowSpinner));
        OnPropertyChanged(nameof(ActiveSpinnerLabel));
        OnPropertyChanged(nameof(HasActiveSpinnerLabel));
        OnPropertyChanged(nameof(TreeRightMetric));
        OnPropertyChanged(nameof(TreeRightMetricBrush));
        OnPropertyChanged(nameof(StatePillText));
        OnPropertyChanged(nameof(StatePillBg));
        OnPropertyChanged(nameof(StatePillFg));
    }

    public IDisposable BeginActivity(string activityLabel)
    {
        BusyActivityText = activityLabel;
        IsBusySpinnerVisible = true;
        return new ActivityScope(() =>
        {
            IsBusySpinnerVisible = false;
            BusyActivityText = null;
        });
    }

    private sealed class ActivityScope(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    partial void OnRemoteTelemetryChanged(RemoteHostTelemetry? value)
    {
        OnPropertyChanged(nameof(StatusDotBrush));
        OnPropertyChanged(nameof(TreeRightMetric));
        OnPropertyChanged(nameof(MetricTopLine));
        OnPropertyChanged(nameof(MetricBottomLine));
    }

    public string Id => Node.Id;
    public string Name => Node.Name;
    public bool IsManagedRuntime => Node.Runtime is not null;
    public GuestOsKind EffectiveOs => OsClassifier.Resolve(Node, LiveResource);

    public Geometry IconGeometry => Node.Transport is TransportKind.Sftp or TransportKind.Ftp
        ? GeoFolder
        : EffectiveOs switch
        {
            GuestOsKind.Windows => GeoOsWindows,
            GuestOsKind.Linux => GeoOsLinux,
            GuestOsKind.Container => GeoOsContainer,
            _ => Node.Transport is TransportKind.Ssh or TransportKind.LocalPty ? GeoTerminal : GeoMonitor
        };

    public IBrush IconBrush => Node.Transport is TransportKind.Sftp or TransportKind.Ftp
        ? ThemePalette.FgMuted
        : EffectiveOs switch
        {
            GuestOsKind.Windows => ThemePalette.OsWindowsFg,
            GuestOsKind.Linux => ThemePalette.OsLinuxFg,
            GuestOsKind.Container => ThemePalette.OsContainerFg,
            _ => ThemePalette.FgMuted
        };

    public string ProtocolBadge => Node.Transport switch
    {
        TransportKind.HyperVConsole => "HV · 2179",
        TransportKind.Rdp => Node.Runtime?.EngineId.StartsWith("proxmox:", StringComparison.OrdinalIgnoreCase) == true ? "PVE · RDP" : "RDP",
        TransportKind.Ssh => Node.Runtime?.EngineId.StartsWith("proxmox:", StringComparison.OrdinalIgnoreCase) == true ? (LiveResource?.Kind == ComputeKind.LxcContainer ? "PVE · LXC" : "PVE · SSH") : "SSH",
        TransportKind.Vnc => "VNC",
        TransportKind.Sftp => "SFTP",
        TransportKind.Ftp => "FTP",
        _ => Node.Runtime?.EngineId switch { "wsl" => "WSL2", "containers" => "CTR", _ => "PTY" }
    };

    private bool IsPendingInitialSync => IsInitialEngineSyncActive && IsManagedRuntime && LiveResource is null;
    public ResourceState EffectiveState => LiveResource?.State ?? ResourceState.Unknown;
    public bool IsRunning => EffectiveState == ResourceState.Running;
    public bool IsPinned => Node.IsPinned;
    public IBrush PinIconBrush => Node.IsPinned ? SavedBrush : ThemePalette.FgMuted;
    public double PinIconOpacity => Node.IsPinned ? 1.0 : 0.4;
    public bool ShowSpinner => IsPendingInitialSync || IsBusySpinnerVisible || !string.IsNullOrWhiteSpace(BusyActivityText) || EffectiveState is ResourceState.Starting or ResourceState.Stopping;
    public string ActiveSpinnerLabel =>
        !string.IsNullOrWhiteSpace(BusyActivityText)
            ? BusyActivityText!
            : IsPendingInitialSync
                ? LocalizationService.T("State.Checking")
                : EffectiveState == ResourceState.Starting
                    ? LocalizationService.T("State.Starting")
                    : EffectiveState == ResourceState.Stopping
                        ? LocalizationService.T("State.Stopping")
                        : string.Empty;
    public bool HasActiveSpinnerLabel => !string.IsNullOrEmpty(ActiveSpinnerLabel);
    public IBrush TreeNameForeground => IsSelected || IsRunning ? ThemePalette.FgActive : ThemePalette.FgMuted;

    public IBrush StatusDotBrush => !IsManagedRuntime
        ? (RemoteTelemetry is not null ? OnlineBrush : RemoteBrush)
        : EffectiveState switch
        {
            ResourceState.Running => OnlineBrush,
            ResourceState.Saved or ResourceState.Paused or ResourceState.Starting => SavedBrush,
            _ => OffBrush
        };

    public string TreeRightMetric => !string.IsNullOrEmpty(ActiveSpinnerLabel)
        ? ActiveSpinnerLabel
        : IsManagedRuntime && LiveResource is { State: ResourceState.Running }
            ? (LiveResource.Kind is ComputeKind.VirtualMachine or ComputeKind.LxcContainer
                ? $"{LiveResource.CpuUsagePercent:0}%"
                : ProtocolBadge)
            : RemoteTelemetry is { } rt
                ? $"{rt.CpuPercent:0}%"
                : ProtocolBadge;

    public IBrush TreeRightMetricBrush => !string.IsNullOrEmpty(ActiveSpinnerLabel)
        ? ThemePalette.PillWarnFg
        : ThemePalette.FgMuted;

    public string MetricTopLine => !IsManagedRuntime
        ? (RemoteTelemetry is { } rt ? $"CPU {rt.CpuPercent:0}%" : ProtocolBadge)
        : LiveResource is { State: ResourceState.Running }
            ? (LiveResource.Kind == ComputeKind.WslDistro ? "WSL2 Active" : $"CPU {LiveResource.CpuUsagePercent:0}%")
            : "—";

    public string MetricBottomLine => !IsManagedRuntime
        ? (RemoteTelemetry is { TotalMemoryGb: > 0 } rt ? $"{rt.UsedMemoryGb:0.1} / {rt.TotalMemoryGb:0.1} GB" : $"{Node.Host}:{Node.Port}")
        : LiveResource is { MemoryAssignedMB: > 0 }
            ? $"{LiveResource.MemoryAssignedMB / 1024.0:0.1} GB"
            : LiveResource?.SwitchOrNetwork ?? string.Empty;

    public string DetailLine => LiveResource is not null
        ? (LiveResource.Kind is ComputeKind.WslDistro or ComputeKind.Container
            ? $"{ProtocolBadge} · {LiveResource.SwitchOrNetwork ?? "Ready"}"
            : $"{ProtocolBadge} · {LiveResource.CpuCores} vCPU · {LiveResource.MemoryAssignedMB / 1024.0:0.0} GB · {LiveResource.SwitchOrNetwork ?? "Default"}")
        : $"{ProtocolBadge} · {Node.Host}:{Node.Port}";

    public string StatePillText => !string.IsNullOrWhiteSpace(BusyActivityText)
        ? BusyActivityText!
        : !IsManagedRuntime
            ? LocalizationService.T("State.RemoteShort")
            : IsPendingInitialSync
                ? LocalizationService.T("State.Checking")
                : EffectiveState switch
                {
                    ResourceState.Running => LocalizationService.T("State.Running"),
                    ResourceState.Saved => LocalizationService.T("State.Saved"),
                    ResourceState.Paused => LocalizationService.T("State.Paused"),
                    ResourceState.Starting => LocalizationService.T("State.Starting"),
                    ResourceState.Stopping => LocalizationService.T("State.Stopping"),
                    _ => LocalizationService.T("State.Off")
                };

    public IBrush StatePillBg => !string.IsNullOrWhiteSpace(BusyActivityText)
        ? ThemePalette.PillWarnBg
        : !IsManagedRuntime || IsPendingInitialSync
            ? ThemePalette.PillPrimaryBg
            : EffectiveState switch
            {
                ResourceState.Running => ThemePalette.PillOkBg,
                ResourceState.Saved or ResourceState.Starting or ResourceState.Stopping => ThemePalette.PillWarnBg,
                _ => ThemePalette.PillMutedBg
            };

    public IBrush StatePillFg => !string.IsNullOrWhiteSpace(BusyActivityText)
        ? ThemePalette.PillWarnFg
        : !IsManagedRuntime || IsPendingInitialSync
            ? ThemePalette.PillPrimaryFg
            : EffectiveState switch
            {
                ResourceState.Running => ThemePalette.PillOkFg,
                ResourceState.Saved or ResourceState.Starting or ResourceState.Stopping => ThemePalette.PillWarnFg,
                _ => ThemePalette.PillMutedFg
            };

    public void NotifySyncStateChanged()
    {
        OnPropertyChanged(nameof(ShowSpinner));
        OnPropertyChanged(nameof(ActiveSpinnerLabel));
        OnPropertyChanged(nameof(HasActiveSpinnerLabel));
        OnPropertyChanged(nameof(TreeRightMetric));
        OnPropertyChanged(nameof(TreeRightMetricBrush));
        OnPropertyChanged(nameof(StatePillText));
        OnPropertyChanged(nameof(StatePillBg));
        OnPropertyChanged(nameof(StatePillFg));
    }

    public string SecurityBadge => Node.SecurityPolicy.Preset switch
    {
        SecurityPreset.Isolated => LocalizationService.T("Policy.IsolatedShort"),
        SecurityPreset.Work => LocalizationService.T("Policy.WorkShort"),
        SecurityPreset.Custom => LocalizationService.T("Policy.CustomShort"),
        _ => LocalizationService.T("Policy.StandardShort")
    };

    public IBrush SecurityPillBg => Node.SecurityPolicy.Preset switch
    {
        SecurityPreset.Isolated => ThemePalette.PillWarnBg,
        SecurityPreset.Work => ThemePalette.PillPrimaryBg,
        SecurityPreset.Custom => ThemePalette.PillOkBg,
        _ => ThemePalette.PillMutedBg
    };

    public IBrush SecurityPillFg => Node.SecurityPolicy.Preset switch
    {
        SecurityPreset.Isolated => ThemePalette.PillWarnFg,
        SecurityPreset.Work => ThemePalette.PillPrimaryFg,
        SecurityPreset.Custom => ThemePalette.PillOkFg,
        _ => ThemePalette.PillMutedFg
    };

    public bool ShowStartStyleConnect => IsManagedRuntime && !IsRunning;
    public bool CanControlRunningPower => IsManagedRuntime && IsRunning;
    public bool CanStartManagedPower => IsManagedRuntime && !IsRunning;

    public void RefreshThemeBrushes()
    {
        OnPropertyChanged(nameof(IconBrush));
        OnPropertyChanged(nameof(PinIconBrush));
        OnPropertyChanged(nameof(TreeNameForeground));
        OnPropertyChanged(nameof(TreeRightMetricBrush));
        OnPropertyChanged(nameof(StatePillBg));
        OnPropertyChanged(nameof(StatePillFg));
        OnPropertyChanged(nameof(SecurityPillBg));
        OnPropertyChanged(nameof(SecurityPillFg));
    }

    public void RefreshLocalizedTexts()
    {
        OnPropertyChanged(nameof(ActiveSpinnerLabel));
        OnPropertyChanged(nameof(TreeRightMetric));
        OnPropertyChanged(nameof(StatePillText));
        OnPropertyChanged(nameof(SecurityBadge));
    }

    public void UpdateFrom(ConnectionNode node, ComputeResource? live)
    {
        if (Equals(Node, node) && Equals(LiveResource, live)) return;
        Node = node;
        LiveResource = live;
        if (!IsEditing) EditableName = node.Name;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(IsPinned));
        OnPropertyChanged(nameof(PinIconBrush));
        OnPropertyChanged(nameof(PinIconOpacity));
        OnPropertyChanged(nameof(ProtocolBadge));
        OnPropertyChanged(nameof(EffectiveOs));
        OnPropertyChanged(nameof(IconGeometry));
        OnPropertyChanged(nameof(IconBrush));
        OnPropertyChanged(nameof(EffectiveState));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(ShowSpinner));
        OnPropertyChanged(nameof(ActiveSpinnerLabel));
        OnPropertyChanged(nameof(HasActiveSpinnerLabel));
        OnPropertyChanged(nameof(TreeNameForeground));
        OnPropertyChanged(nameof(StatusDotBrush));
        OnPropertyChanged(nameof(TreeRightMetric));
        OnPropertyChanged(nameof(TreeRightMetricBrush));
        OnPropertyChanged(nameof(MetricTopLine));
        OnPropertyChanged(nameof(MetricBottomLine));
        OnPropertyChanged(nameof(DetailLine));
        OnPropertyChanged(nameof(StatePillText));
        OnPropertyChanged(nameof(StatePillBg));
        OnPropertyChanged(nameof(StatePillFg));
        OnPropertyChanged(nameof(SecurityBadge));
        OnPropertyChanged(nameof(SecurityPillBg));
        OnPropertyChanged(nameof(SecurityPillFg));
        OnPropertyChanged(nameof(ShowStartStyleConnect));
        OnPropertyChanged(nameof(CanControlRunningPower));
        OnPropertyChanged(nameof(CanStartManagedPower));
    }
}

public sealed partial class FolderGroupViewModel : ObservableObject
{
    [ObservableProperty] private FolderNode _folder;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private bool _isPendingCreation;
    [ObservableProperty] private string _editableName;
    public ObservableCollection<NodeItemViewModel> Items { get; } = [];
    public ObservableCollection<FolderGroupViewModel> SubFolders { get; } = [];

    public Func<FolderGroupViewModel, string, Task>? InlineRenameCommitCallback { get; set; }
    public Func<FolderGroupViewModel, Task>? DiscardPendingCallback { get; set; }

    public FolderGroupViewModel(FolderNode folder)
    {
        _folder = folder;
        _isExpanded = folder.IsExpanded;
        _editableName = folder.Name;
    }

    public string Id => Folder.Id;
    public string Name => Folder.Name;
    public bool IsSubFolder => !string.IsNullOrWhiteSpace(Folder.ParentId);
    public string DisplayHierarchyName => IsSubFolder ? $"  ↳ {Name}" : Name;
    public int Count => Items.Count + SubFolders.Sum(s => s.Items.Count);
    public string ChevronGlyph => IsExpanded ? "▾" : "▸";

    partial void OnFolderChanged(FolderNode value)
    {
        if (!IsEditing) EditableName = value.Name;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(IsSubFolder));
        OnPropertyChanged(nameof(DisplayHierarchyName));
    }

    public void BeginInlineRename()
    {
        EditableName = Folder.Name;
        IsEditing = true;
    }

    public async Task CommitInlineRenameAsync()
    {
        if (!IsEditing) return;
        var trimmed = EditableName.Trim();

        if (IsPendingCreation)
        {
            IsEditing = false;
            if (string.IsNullOrEmpty(trimmed))
            {
                if (DiscardPendingCallback is not null) await DiscardPendingCallback(this);
                return;
            }
            if (InlineRenameCommitCallback is not null)
            {
                await InlineRenameCommitCallback(this, trimmed);
            }
            return;
        }

        IsEditing = false;
        if (!string.IsNullOrEmpty(trimmed) && trimmed != Folder.Name && InlineRenameCommitCallback is not null)
        {
            await InlineRenameCommitCallback(this, trimmed);
        }
        else
        {
            EditableName = Folder.Name;
        }
    }

    [RelayCommand]
    public void CancelInlineRename()
    {
        IsEditing = false;
        if (IsPendingCreation)
        {
            _ = DiscardPendingCallback?.Invoke(this);
            return;
        }
        EditableName = Folder.Name;
    }

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ChevronGlyph));

    [RelayCommand]
    private void ToggleExpanded() => IsExpanded = !IsExpanded;

    public void NotifyCountChanged() => OnPropertyChanged(nameof(Count));
}

public sealed partial class SessionTabViewModel : ObservableObject, IDisposable
{
    public string TabId { get; } = Guid.NewGuid().ToString("N");
    public ConnectionNode Node { get; private set; }
    public ISessionControlHandle? Handle { get; }
    public int InstanceNumber { get; init; } = 1;

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private SessionViewportSlot _viewportSlot = SessionViewportSlot.Hidden;
    [ObservableProperty] private string _statusText;
    [ObservableProperty] private bool _isEnhancedMode;
    [ObservableProperty] private bool _autoSyncResolution = true;
    [ObservableProperty] private bool _preserveAspectRatio = true;
    [ObservableProperty] private bool _remoteKeyboardShortcutsEnabled = true;
    [ObservableProperty] private SessionErrorDiagnostic? _lastError;
    [ObservableProperty] private VerifiedInteractiveLogin? _pendingVaultSaveOffer;

    public Action<RemoteHostTelemetry>? OnRemoteTelemetry { get; set; }
    public Action<SessionErrorDiagnostic>? OnErrorReported { get; set; }
    public Action? OnTabDisposed { get; set; }
    public Action? OnStatusUpdated { get; set; }

    public SessionTabViewModel(ConnectionNode node, ISessionControlHandle? handle, string initialStatus)
    {
        Node = node;
        Handle = handle;
        _statusText = initialStatus;
        _isEnhancedMode = handle?.UseEnhancedMode ?? node.SecurityPolicy.UseEnhancedSession;
        if (handle is not null)
        {
            _preserveAspectRatio = handle.PreserveAspectRatio;
            _remoteKeyboardShortcutsEnabled = handle.RemoteKeyboardShortcutsEnabled;
        }

        if (handle is not null)
        {
            handle.EnhancedModeChanged += isEnh => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                IsEnhancedMode = isEnh;
                OnPropertyChanged(nameof(ModeButtonLabel));
                OnPropertyChanged(nameof(SupportsDynamicResolution));
            });

            handle.RemoteTelemetryUpdated += tel =>
            {
                void Apply() => OnRemoteTelemetry?.Invoke(tel);
                if (Avalonia.Application.Current is null || Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Apply();
                else Avalonia.Threading.Dispatcher.UIThread.Post(Apply);
            };

            handle.ErrorDiagnosticReported += diag =>
            {
                void Apply()
                {
                    LastError = diag;
                    if (diag is not null) OnErrorReported?.Invoke(diag);
                }
                if (Avalonia.Application.Current is null || Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Apply();
                else Avalonia.Threading.Dispatcher.UIThread.Post(Apply);
            };

            handle.InteractiveLoginSucceeded += login =>
            {
                void Apply()
                {
                    if (string.IsNullOrWhiteSpace(Node.CredentialId) && !string.IsNullOrEmpty(login.Secret))
                    {
                        PendingVaultSaveOffer = login;
                    }
                }
                if (Avalonia.Application.Current is null || Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Apply();
                else Avalonia.Threading.Dispatcher.UIThread.Post(Apply);
            };
        }
    }

    partial void OnLastErrorChanged(SessionErrorDiagnostic? value) =>
        OnPropertyChanged(nameof(HasError));

    partial void OnPendingVaultSaveOfferChanged(VerifiedInteractiveLogin? value) =>
        OnPropertyChanged(nameof(HasVaultSaveOffer));

    public bool HasError => LastError is not null;
    public bool HasVaultSaveOffer => PendingVaultSaveOffer is not null;

    partial void OnIsActiveChanged(bool value)
    {
        RefreshThemeBrushes();
        OnPropertyChanged(nameof(SplitPaneFocusBorder));
    }

    partial void OnViewportSlotChanged(SessionViewportSlot value)
    {
        OnPropertyChanged(nameof(IsVisibleInViewport));
        OnPropertyChanged(nameof(IsInSplitPane));
        OnPropertyChanged(nameof(SplitPaneFocusBorder));
        OnPropertyChanged(nameof(SplitPaneFocusThickness));
    }

    partial void OnStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(IsNegotiatingSpinnerVisible));
        OnStatusUpdated?.Invoke();
    }

    partial void OnAutoSyncResolutionChanged(bool value)
    {
        OnPropertyChanged(nameof(AutoFitPillBg));
        OnPropertyChanged(nameof(AutoFitPillFg));
    }

    partial void OnPreserveAspectRatioChanged(bool value)
    {
        if (Handle is not null) Handle.PreserveAspectRatio = value;
    }

    partial void OnRemoteKeyboardShortcutsEnabledChanged(bool value)
    {
        if (Handle is not null) Handle.RemoteKeyboardShortcutsEnabled = value;
    }

    public string Title => InstanceNumber > 1 ? $"{Node.Name} #{InstanceNumber}" : Node.Name;
    public bool IsVisibleInViewport => ViewportSlot != SessionViewportSlot.Hidden;
    public bool IsInSplitPane => ViewportSlot is SessionViewportSlot.SplitLeft or SessionViewportSlot.SplitRight;
    public IBrush SplitPaneFocusBorder => IsInSplitPane && IsActive ? ThemePalette.TabActiveBorder : Brushes.Transparent;
    public Thickness SplitPaneFocusThickness => IsInSplitPane ? new Thickness(1.5) : new Thickness(0);
    public bool HasNativeView => Handle is not null;
    public bool IsHyperVSession => Node.Transport == TransportKind.HyperVConsole;
    public bool IsManagedRuntimeSession => Node.Runtime is not null;
    public bool SupportsDynamicResolution => Node.Transport == TransportKind.Rdp || (Node.Transport == TransportKind.HyperVConsole && IsEnhancedMode);
    public bool SupportsSpecialKeys => Handle?.SupportsSpecialKeys == true || Node.Transport is TransportKind.Rdp or TransportKind.HyperVConsole;
    public bool SupportsDeviceRedirection => Handle?.SupportsDeviceRedirection == true || Node.Transport is TransportKind.Rdp or TransportKind.HyperVConsole;
    public Control? HostedView => Handle?.View;
    public string ModeButtonLabel => IsEnhancedMode ? "Enhanced" : "Basic";

    public string PresetShortBadge => Node.SecurityPolicy.Preset switch
    {
        SecurityPreset.Isolated => LocalizationService.T("Policy.IsolatedShort"),
        SecurityPreset.Work => LocalizationService.T("Policy.WorkShort"),
        SecurityPreset.Custom => LocalizationService.T("Policy.CustomShort"),
        _ => LocalizationService.T("Policy.StandardShort")
    };

    public IBrush TabPillBackground => IsActive ? ThemePalette.TabActiveBg : ThemePalette.SegTransparent;
    public IBrush TabPillBorder => IsActive ? ThemePalette.TabActiveBorder : ThemePalette.SegTransparent;
    public IBrush TabTitleForeground => IsActive ? ThemePalette.FgActive : ThemePalette.FgMuted;

    public IBrush AutoFitPillBg => AutoSyncResolution ? ThemePalette.PillPrimaryBg : ThemePalette.PillMutedBg;
    public IBrush AutoFitPillFg => AutoSyncResolution ? ThemePalette.PillPrimaryFg : ThemePalette.PillMutedFg;

    public void RefreshThemeBrushes()
    {
        OnPropertyChanged(nameof(TabPillBackground));
        OnPropertyChanged(nameof(TabPillBorder));
        OnPropertyChanged(nameof(TabTitleForeground));
        OnPropertyChanged(nameof(AutoFitPillBg));
        OnPropertyChanged(nameof(AutoFitPillFg));
        OnPropertyChanged(nameof(SplitPaneFocusBorder));
    }

    public bool IsNegotiatingSpinnerVisible =>
        StatusText.StartsWith("Connecting", StringComparison.OrdinalIgnoreCase) ||
        StatusText.StartsWith("Authenticating", StringComparison.OrdinalIgnoreCase) ||
        StatusText.StartsWith("Starting", StringComparison.OrdinalIgnoreCase);

    public bool IsSessionLive =>
        Handle is not null &&
        !StatusText.StartsWith("Disconnected", StringComparison.OrdinalIgnoreCase) &&
        !StatusText.StartsWith("SSH disconnected", StringComparison.OrdinalIgnoreCase) &&
        !StatusText.StartsWith("PTY failed", StringComparison.OrdinalIgnoreCase) &&
        !StatusText.StartsWith("Session closed", StringComparison.OrdinalIgnoreCase);

    public string SecurityShieldText => Node.SecurityPolicy.Preset switch
    {
        SecurityPreset.Isolated => LocalizationService.T("Shield.Isolated"),
        SecurityPreset.Work => LocalizationService.T("Shield.Work"),
        SecurityPreset.Custom => BuildCustomShieldSummary(Node.SecurityPolicy),
        _ => LocalizationService.T("Shield.Standard")
    };

    private static string BuildCustomShieldSummary(SessionSecurityPolicy p)
    {
        var allowed = new List<string>(5);
        if (p.AllowClipboard) allowed.Add(LocalizationService.T("Shield.ItemClipboard"));
        if (p.AllowDrives) allowed.Add(LocalizationService.T("Shield.ItemDrives"));
        if (p.AllowUsbDevices) allowed.Add(LocalizationService.T("Shield.ItemUsb"));
        if (p.AllowSmartCards) allowed.Add(LocalizationService.T("Shield.ItemSmartCards"));
        if (p.AllowAudioRecording) allowed.Add(LocalizationService.T("Shield.ItemMic"));
        return allowed.Count == 0
            ? LocalizationService.T("Shield.CustomNone")
            : LocalizationService.Tf("Shield.CustomAllowedFmt", string.Join("·", allowed));
    }

    public void RefreshLocalizedTexts()
    {
        OnPropertyChanged(nameof(PresetShortBadge));
        OnPropertyChanged(nameof(SecurityShieldText));
    }

    public void ApplyUpdatedNode(ConnectionNode updatedNode, bool reconnectNow)
    {
        Node = updatedNode;
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(PresetShortBadge));
        OnPropertyChanged(nameof(SecurityShieldText));
        if (reconnectNow) LastError = null;
        Handle?.ApplyUpdatedNodePolicy(updatedNode, reconnectNow);
    }

    [RelayCommand]
    public void SendSpecialKey(RemoteSpecialKeyKind key) => Handle?.SendSpecialKey(key);

    [RelayCommand]
    private void ReconnectSession()
    {
        LastError = null;
        Handle?.Reconnect();
    }

    [RelayCommand]
    private void DismissSessionError() => LastError = null;

    [RelayCommand]
    private void DismissVaultSaveOffer() => PendingVaultSaveOffer = null;

    [RelayCommand]
    private void FitSessionResolution() => Handle?.FitResolution();

    [RelayCommand]
    private void ToggleAutoSyncResolution()
    {
        AutoSyncResolution = !AutoSyncResolution;
        if (Handle is not null)
        {
            Handle.AutoSyncDisplaySettings = AutoSyncResolution;
            if (AutoSyncResolution)
            {
                Handle.FitResolution();
            }
        }
    }

    [RelayCommand]
    private void ToggleEnhancedBasicMode()
    {
        if (Handle is null) return;
        IsEnhancedMode = !IsEnhancedMode;
        OnPropertyChanged(nameof(ModeButtonLabel));
        OnPropertyChanged(nameof(SupportsDynamicResolution));
        Handle.UseEnhancedMode = IsEnhancedMode;
        Handle.Reconnect();
    }

    public void Dispose()
    {
        PendingVaultSaveOffer = null;
        OnTabDisposed?.Invoke();
        Handle?.Dispose();
    }
}

/// <summary>
/// Unified item inside the Vault credential dropdowns (existing credentials + inline "+ Add Credential..." action row).
/// </summary>
public sealed record VaultDropdownOption(
    CredentialMetadata? Credential,
    string DisplayText,
    bool IsAddNewAction = false)
{
    public IBrush ItemForeground => IsAddNewAction ? ThemePalette.PillPrimaryFg : ThemePalette.FgActive;
    public FontWeight ItemWeight => IsAddNewAction ? FontWeight.SemiBold : FontWeight.Normal;
}
