using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using VDesk.Domain;
using VDesk.UI.Shared.Abstractions;
using VDesk.UI.Shared.ViewModels;

namespace VDesk.App.Desktop;

/// <summary>
/// Citrix Workspace / Enterprise VDI-style top-edge pull-down control center.
/// Uses an owned frameless transparent top-level HWND with Windows 11 DWM corner-rounding &amp; border disabled
/// so both the top toolbar and its Devices/Security &amp; Display/Keys drawers render cleanly above Win32 mstscax (Hyper-V &amp; RDP), VNC, SSH, and WSL.
/// </summary>
public sealed class CitrixVdiOverlayWindow : Window
{
    private enum VdiDrawerKind
    {
        None,
        DevicesAndSecurity,
        DisplayAndKeys
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_DONOTROUND = 1;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;

    // Crisp 11x11 / 12x12 vector icons
    private static readonly StreamGeometry GeoGrip = StreamGeometry.Parse("M0,0 L1.8,0 L1.8,1.8 L0,1.8 Z M4,0 L5.8,0 L5.8,1.8 L4,1.8 Z M0,4.5 L1.8,4.5 L1.8,6.3 L0,6.3 Z M4,4.5 L5.8,4.5 L5.8,6.3 L4,6.3 Z M0,9 L1.8,9 L1.8,10.8 L0,10.8 Z M4,9 L5.8,9 L5.8,10.8 L4,10.8 Z");
    private static readonly StreamGeometry GeoPin = StreamGeometry.Parse("M4,1 L8,1 L8,2.5 L7.2,2.5 L7.2,5.5 L9,7.2 L9,8.5 L6.7,8.5 L6.7,11.5 L5.3,11.5 L5.3,8.5 L3,8.5 L3,7.2 L4.8,5.5 L4.8,2.5 L4,2.5 Z");
    private static readonly StreamGeometry GeoShield = StreamGeometry.Parse("M6,0.5 L11,2.5 V6 C11,9.1 8.9,11.5 6,12.5 C3.1,11.5 1,9.1 1,6 V2.5 Z M6,2.2 L2.5,3.6 V6 C2.5,8.3 4.0,10.2 6,11.0 C8.0,10.2 9.5,8.3 9.5,6 V3.6 Z");
    private static readonly StreamGeometry GeoSliders = StreamGeometry.Parse("M1,2.2 H11 V3.6 H1 Z M1,5.8 H11 V7.2 H1 Z M1,9.4 H11 V10.8 H1 Z M3.2,1 H5 V4.8 H3.2 Z M7.2,4.6 H9 V8.4 H7.2 Z M4.2,8.2 H6 V12 H4.2 Z");
    private static readonly StreamGeometry GeoMinimize = StreamGeometry.Parse("M1,1.5 H11 V9.5 H1 Z M2.3,2.8 V8.2 H9.7 V2.8 Z M3.5,6.2 H8.5 V7.4 H3.5 Z");
    private static readonly StreamGeometry GeoRestore = StreamGeometry.Parse("M3,0 L11,0 L11,8 L9.5,8 L9.5,1.5 L3,1.5 Z M0,3 L8,3 L8,11 L0,11 Z M1.5,4.5 L1.5,9.5 L6.5,9.5 L6.5,4.5 Z");
    private static readonly StreamGeometry GeoPowerOff = StreamGeometry.Parse("M5.3,0.5 H6.7 V6.2 H5.3 Z M3.0,2.2 L3.9,3.2 C2.7,4.0 2.2,5.4 2.5,6.8 C2.9,8.4 4.3,9.5 6.0,9.5 C7.7,9.5 9.1,8.4 9.5,6.8 C9.8,5.4 9.3,4.0 8.1,3.2 L9.0,2.2 C10.6,3.4 11.3,5.3 10.9,7.2 C10.4,9.4 8.4,11.0 6.0,11.0 C3.6,11.0 1.6,9.4 1.1,7.2 C0.7,5.3 1.4,3.4 3.0,2.2 Z");
    private static readonly StreamGeometry GeoChevronDown = StreamGeometry.Parse("M1.2,0.8 L5,4.6 L8.8,0.8 L9.8,1.8 L5,6.6 L0.2,1.8 Z");
    private static readonly StreamGeometry GeoChevronUp = StreamGeometry.Parse("M1.2,5.8 L5,2.0 L8.8,5.8 L9.8,4.8 L5,0 L0.2,4.8 Z");

    private static readonly IBrush BarBgBrush = new SolidColorBrush(Color.Parse("#F5141824"));
    private static readonly IBrush BarBorderBrush = new SolidColorBrush(Color.Parse("#36435E"));
    private static readonly IBrush PillNormalBg = new SolidColorBrush(Color.Parse("#20283B"));
    private static readonly IBrush PillNormalBorder = new SolidColorBrush(Color.Parse("#36435E"));
    private static readonly IBrush PillActiveBg = new SolidColorBrush(Color.Parse("#26385E"));
    private static readonly IBrush PillActiveBorder = new SolidColorBrush(Color.Parse("#4F74F3"));
    private static readonly IBrush PillDangerBg = new SolidColorBrush(Color.Parse("#2E1A22"));
    private static readonly IBrush PillDangerBorder = new SolidColorBrush(Color.Parse("#642B38"));
    private static readonly IBrush PillDangerFg = new SolidColorBrush(Color.Parse("#FCA5A5"));
    private static readonly IBrush TextBright = new SolidColorBrush(Color.Parse("#EEF2F8"));
    private static readonly IBrush TextSoft = new SolidColorBrush(Color.Parse("#CBD5E1"));
    private static readonly IBrush TextMuted = new SolidColorBrush(Color.Parse("#94A3B8"));

    private readonly MainWindow _ownerWindow;
    private readonly MainWorkbenchViewModel _vm;
    private readonly Border _collapsedTab;
    private readonly TextBlock _collapsedTitleText;
    private readonly TextBlock _collapsedBadgeText;
    private readonly Border _expandedBar;
    private readonly StackPanel _expandedRootStack;
    private readonly StackPanel _tabsStrip;

    private readonly Button _pinBtn;
    private readonly PathIcon _pinIcon;

    private readonly Button _devicesSecBtn;
    private readonly TextBlock _devicesSecLabel;
    private readonly Button _keysDisplayBtn;
    private readonly TextBlock _keysDisplayLabel;

    private readonly Button _minBtn;
    private readonly TextBlock _minLabel;
    private readonly Button _restoreBtn;
    private readonly TextBlock _restoreLabel;
    private readonly Button _disconnectBtn;
    private readonly TextBlock _disconnectLabel;
    private readonly Button _collapseUpBtn;

    // Drawers
    private readonly Border _securityDrawer;
    private readonly TextBlock _secDrawerShieldSummary;
    private readonly Button _presetIsolatedBtn;
    private readonly TextBlock _presetIsolatedLabel;
    private readonly Button _presetWorkBtn;
    private readonly TextBlock _presetWorkLabel;
    private readonly Button _presetStandardBtn;
    private readonly TextBlock _presetStandardLabel;
    private readonly Button _presetCustomBtn;
    private readonly TextBlock _presetCustomLabel;
    private readonly TextBlock _redirectionTitleText;
    private readonly CheckBox _chkClipboard;
    private readonly CheckBox _chkDrives;
    private readonly CheckBox _chkUsb;
    private readonly CheckBox _chkSmartCards;
    private readonly CheckBox _chkAudio;
    private readonly CheckBox _chkMic;
    private readonly CheckBox _chkPrinters;
    private readonly CheckBox _chkVerifyServer;
    private readonly Border _pendingReconnectBanner;
    private readonly TextBlock _reconnectNoticeText;
    private readonly Button _applyReconnectBtn;
    private readonly TextBlock _applyReconnectBtnLabel;

    private readonly Border _controlsDrawer;
    private readonly StackPanel _specialKeysSection;
    private readonly TextBlock _specialKeysTitleText;
    private readonly Button _keyCadBtn;
    private readonly TextBlock _keyCadLabel;
    private readonly Button _keyTaskMgrBtn;
    private readonly TextBlock _keyTaskMgrLabel;
    private readonly Button _keyWinBtn;
    private readonly TextBlock _keyWinLabel;
    private readonly Button _keyAltTabBtn;
    private readonly TextBlock _keyAltTabLabel;
    private readonly CheckBox _chkRemoteShortcuts;

    private readonly TextBlock _displayTitleText;
    private readonly Button _fitNowDrawerBtn;
    private readonly TextBlock _fitNowDrawerLabel;
    private readonly Button _reconnectDrawerBtn;
    private readonly TextBlock _reconnectDrawerLabel;
    private readonly Button _toggleModeDrawerBtn;
    private readonly TextBlock _toggleModeDrawerLabel;
    private readonly CheckBox _chkAutoFit;
    private readonly CheckBox _chkPreserveAspect;

    private readonly StackPanel _vmPowerSection;
    private readonly TextBlock _vmPowerTitleText;
    private readonly Button _vmSaveBtn;
    private readonly TextBlock _vmSaveLabel;
    private readonly Button _vmRestartBtn;
    private readonly TextBlock _vmRestartLabel;
    private readonly Button _vmShutdownBtn;
    private readonly TextBlock _vmShutdownLabel;

    private VdiDrawerKind _openDrawer = VdiDrawerKind.None;
    private bool _syncingDrawerControls;
    private bool _hasUnappliedRedirectionChanges;
    private bool _isExpanded;
    private bool _isPinned;
    private bool _isDraggingX;
    private bool _dragMovedSignificantly;
    private int _dragStartPointerScreenX;
    private int _dragStartWinX;
    private double? _customHorizontalRatio;

    public CitrixVdiOverlayWindow(MainWindow ownerWindow, MainWorkbenchViewModel vm)
    {
        _ownerWindow = ownerWindow;
        _vm = vm;

        WindowDecorations = WindowDecorations.None;
        RequestedThemeVariant = ThemeVariant.Dark;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = null;
        ShowInTaskbar = false;
        ShowActivated = false;
        CanResize = false;
        MinWidth = 1;
        MinHeight = 1;
        Width = 320;
        Height = 40;
        Topmost = true;

        // 1. Collapsed Citrix Handle Tab (Flush at Y=0)
        _collapsedTitleText = new TextBlock
        {
            Text = AppBranding.DisplayName,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = TextBright,
            MaxWidth = 160,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        _collapsedBadgeText = new TextBlock
        {
            Text = "",
            FontSize = 10,
            Foreground = TextMuted,
            VerticalAlignment = VerticalAlignment.Center
        };

        _collapsedTab = new Border
        {
            Height = 20,
            MinWidth = 148,
            Padding = new Thickness(12, 0),
            Background = new SolidColorBrush(Color.Parse("#EB141824")),
            BorderBrush = BarBorderBrush,
            BorderThickness = new Thickness(1, 0, 1, 1),
            CornerRadius = new CornerRadius(0, 0, 9, 9),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            IsVisible = true,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Ellipse
                    {
                        Width = 6,
                        Height = 6,
                        Fill = new SolidColorBrush(Color.Parse("#22C55E")),
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    _collapsedTitleText,
                    _collapsedBadgeText,
                    new PathIcon
                    {
                        Data = GeoChevronDown,
                        Width = 8,
                        Height = 5,
                        Foreground = TextMuted,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            }
        };
        // Click-to-expand ONLY (never auto-expand on mouse hover so guest browser tabs / window titlebars stay unobstructed!)
        _collapsedTab.PointerPressed += OnBarDragPointerPressed;
        _collapsedTab.PointerMoved += OnBarDragPointerMoved;
        _collapsedTab.PointerReleased += OnCollapsedTabPointerReleased;

        // 2. Expanded Citrix VDI Top Control Bar
        var gripHandle = new Border
        {
            Width = 16,
            Height = 26,
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.SizeWestEast),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new PathIcon
            {
                Data = GeoGrip,
                Width = 6,
                Height = 11,
                Foreground = new SolidColorBrush(Color.Parse("#64748B")),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            }
        };

        _pinIcon = new PathIcon
        {
            Data = GeoPin,
            Width = 11,
            Height = 11,
            Foreground = TextMuted
        };
        _pinBtn = new Button
        {
            Classes = { "ghost" },
            Width = 28,
            Height = 28,
            MinWidth = 28,
            MinHeight = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            Content = _pinIcon
        };
        _pinBtn.Click += (_, _) =>
        {
            _isPinned = !_isPinned;
            UpdatePinVisual();
        };

        _tabsStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };

        // Center Feature Buttons
        (_devicesSecBtn, _devicesSecLabel) = CreateVdiActionButton(GeoShield, _vm.Loc["Vdi.DevicesSecurity"], isDanger: false, showChevron: true);
        _devicesSecBtn.Click += (_, _) => ToggleDrawer(VdiDrawerKind.DevicesAndSecurity);

        (_keysDisplayBtn, _keysDisplayLabel) = CreateVdiActionButton(GeoSliders, _vm.Loc["Vdi.KeysDisplay"], isDanger: false, showChevron: true);
        _keysDisplayBtn.Click += (_, _) => ToggleDrawer(VdiDrawerKind.DisplayAndKeys);

        // Unified Right Window/Session Control Strip
        (_minBtn, _minLabel) = CreateVdiActionButton(GeoMinimize, _vm.Loc["Vdi.MinimizeBtn"], isDanger: false, showChevron: false);
        _minBtn.Click += (_, _) =>
        {
            SetDrawer(VdiDrawerKind.None);
            _ownerWindow.MinimizeFromFullScreen();
        };

        (_restoreBtn, _restoreLabel) = CreateVdiActionButton(GeoRestore, _vm.Loc["Vdi.RestoreBtn"], isDanger: false, showChevron: false);
        _restoreBtn.Click += (_, _) =>
        {
            SetDrawer(VdiDrawerKind.None);
            _vm.ExitImmersiveFullScreenCommand.Execute(null);
        };

        (_disconnectBtn, _disconnectLabel) = CreateVdiActionButton(GeoPowerOff, _vm.Loc["Vdi.DisconnectBtn"], isDanger: true, showChevron: false);
        _disconnectBtn.Click += (_, _) =>
        {
            SetDrawer(VdiDrawerKind.None);
            if (_vm.ActiveSessionTab is { } active)
            {
                _vm.RequestCloseSessionTabCommand.Execute(active);
            }
        };

        _collapseUpBtn = new Button
        {
            Classes = { "ghost" },
            Width = 24,
            Height = 28,
            MinWidth = 24,
            MinHeight = 28,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Content = new PathIcon
            {
                Data = GeoChevronUp,
                Width = 8,
                Height = 5,
                Foreground = TextMuted
            }
        };
        _collapseUpBtn.Click += (_, _) =>
        {
            _isPinned = false;
            SetDrawer(VdiDrawerKind.None);
            UpdatePinVisual();
            SetExpanded(false);
        };

        var barRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                gripHandle,
                _pinBtn,
                CreateDivider(),
                _tabsStrip,
                CreateDivider(),
                _devicesSecBtn,
                _keysDisplayBtn,
                CreateDivider(),
                _minBtn,
                _restoreBtn,
                _disconnectBtn,
                _collapseUpBtn
            }
        };

        _expandedBar = new Border
        {
            Height = 40,
            Background = BarBgBrush,
            BorderBrush = BarBorderBrush,
            BorderThickness = new Thickness(1, 0, 1, 1),
            CornerRadius = new CornerRadius(0, 0, 12, 12),
            Padding = new Thickness(10, 0),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = barRow
        };
        _expandedBar.PointerPressed += OnBarDragPointerPressed;
        _expandedBar.PointerMoved += OnBarDragPointerMoved;
        _expandedBar.PointerReleased += OnBarDragPointerReleased;

        // 3. Drawer A: Citrix Devices & Security Policy Flyout Card
        _secDrawerShieldSummary = new TextBlock
        {
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.Parse("#93C5FD")),
            FontWeight = FontWeight.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        (_presetIsolatedBtn, _presetIsolatedLabel) = CreateSegButton(_vm.Loc["Policy.IsolatedShort"], () => SelectDrawerPreset(SecurityPreset.Isolated));
        (_presetWorkBtn, _presetWorkLabel) = CreateSegButton(_vm.Loc["Policy.WorkShort"], () => SelectDrawerPreset(SecurityPreset.Work));
        (_presetStandardBtn, _presetStandardLabel) = CreateSegButton(_vm.Loc["Policy.StandardShort"], () => SelectDrawerPreset(SecurityPreset.Standard));
        (_presetCustomBtn, _presetCustomLabel) = CreateSegButton(_vm.Loc["Policy.CustomShort"], () => SelectDrawerPreset(SecurityPreset.Custom));

        var presetGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,4,*,4,*,4,*"),
            Children =
            {
                WithCol(_presetIsolatedBtn, 0),
                WithCol(_presetWorkBtn, 2),
                WithCol(_presetStandardBtn, 4),
                WithCol(_presetCustomBtn, 6)
            }
        };

        _redirectionTitleText = CreateSectionHeader(_vm.Loc["Vdi.RedirectionSection"]);

        _chkClipboard = CreatePolicyCheckBox();
        _chkDrives = CreatePolicyCheckBox();
        _chkUsb = CreatePolicyCheckBox();
        _chkSmartCards = CreatePolicyCheckBox();
        _chkAudio = CreatePolicyCheckBox();
        _chkMic = CreatePolicyCheckBox();
        _chkPrinters = CreatePolicyCheckBox();
        _chkVerifyServer = CreatePolicyCheckBox();

        var checksGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,10,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto")
        };
        AddGridCell(checksGrid, _chkClipboard, 0, 0);
        AddGridCell(checksGrid, _chkDrives, 0, 2);
        AddGridCell(checksGrid, _chkUsb, 1, 0);
        AddGridCell(checksGrid, _chkSmartCards, 1, 2);
        AddGridCell(checksGrid, _chkAudio, 2, 0);
        AddGridCell(checksGrid, _chkMic, 2, 2);
        AddGridCell(checksGrid, _chkPrinters, 3, 0);
        AddGridCell(checksGrid, _chkVerifyServer, 3, 2);

        _reconnectNoticeText = new TextBlock
        {
            FontSize = 11,
            Foreground = TextMuted,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        _applyReconnectBtnLabel = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center
        };
        _applyReconnectBtn = new Button
        {
            Classes = { "primary", "sm" },
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(12, 0),
            CornerRadius = new CornerRadius(7),
            Content = _applyReconnectBtnLabel
        };
        _applyReconnectBtn.Click += async (_, _) =>
        {
            var policy = BuildPolicyFromDrawerChecks(forceCustomPreset: false);
            _hasUnappliedRedirectionChanges = false;
            SetDrawer(VdiDrawerKind.None);
            await _vm.ApplyActiveSessionSecurityPolicyAsync(policy, reconnectNow: true);
        };

        var reconnectRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,Auto") };
        AddGridCell(reconnectRow, _reconnectNoticeText, 0, 0);
        AddGridCell(reconnectRow, _applyReconnectBtn, 0, 2);

        _pendingReconnectBanner = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#1D2842")),
            BorderBrush = new SolidColorBrush(Color.Parse("#364D7D")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7),
            Child = reconnectRow
        };

        _securityDrawer = new Border
        {
            Width = 456,
            Margin = new Thickness(0, 6, 0, 0),
            Padding = new Thickness(14, 12),
            Background = new SolidColorBrush(Color.Parse("#F8141824")),
            BorderBrush = BarBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            HorizontalAlignment = HorizontalAlignment.Center,
            IsVisible = false,
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    _secDrawerShieldSummary,
                    new Border
                    {
                        Background = new SolidColorBrush(Color.Parse("#0E121C")),
                        BorderBrush = new SolidColorBrush(Color.Parse("#263044")),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(3),
                        Child = presetGrid
                    },
                    _redirectionTitleText,
                    checksGrid,
                    _pendingReconnectBanner
                }
            }
        };

        // 4. Drawer B: Citrix Display, Aspect Ratio, Special Keys & VM Power Flyout Card
        _specialKeysTitleText = CreateSectionHeader(_vm.Loc["Vdi.SpecialKeysSection"]);
        (_keyCadBtn, _keyCadLabel) = CreateDrawerGridButton(_vm.Loc["Vdi.CtrlAltDel"]);
        _keyCadBtn.Click += (_, _) => SendKeyAndCloseDrawer(RemoteSpecialKeyKind.CtrlAltDel);

        (_keyTaskMgrBtn, _keyTaskMgrLabel) = CreateDrawerGridButton(_vm.Loc["Vdi.TaskManager"]);
        _keyTaskMgrBtn.Click += (_, _) => SendKeyAndCloseDrawer(RemoteSpecialKeyKind.TaskManager);

        (_keyWinBtn, _keyWinLabel) = CreateDrawerGridButton(_vm.Loc["Vdi.WinStart"]);
        _keyWinBtn.Click += (_, _) => SendKeyAndCloseDrawer(RemoteSpecialKeyKind.WindowsStart);

        (_keyAltTabBtn, _keyAltTabLabel) = CreateDrawerGridButton(_vm.Loc["Vdi.AltTab"]);
        _keyAltTabBtn.Click += (_, _) => SendKeyAndCloseDrawer(RemoteSpecialKeyKind.AltTab);

        var specialKeysGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,6,*"),
            RowDefinitions = new RowDefinitions("Auto,6,Auto")
        };
        AddGridCell(specialKeysGrid, _keyCadBtn, 0, 0);
        AddGridCell(specialKeysGrid, _keyTaskMgrBtn, 0, 2);
        AddGridCell(specialKeysGrid, _keyWinBtn, 2, 0);
        AddGridCell(specialKeysGrid, _keyAltTabBtn, 2, 2);

        _chkRemoteShortcuts = new CheckBox { FontSize = 11.5, Foreground = TextSoft };
        _chkRemoteShortcuts.IsCheckedChanged += (_, _) =>
        {
            if (_syncingDrawerControls || _vm.ActiveSessionTab is null) return;
            _vm.ActiveSessionTab.RemoteKeyboardShortcutsEnabled = _chkRemoteShortcuts.IsChecked == true;
        };

        _specialKeysSection = new StackPanel
        {
            Spacing = 7,
            Children = { _specialKeysTitleText, specialKeysGrid, _chkRemoteShortcuts }
        };

        _displayTitleText = CreateSectionHeader(_vm.Loc["Vdi.DisplaySection"]);
        (_fitNowDrawerBtn, _fitNowDrawerLabel) = CreateDrawerGridButton(_vm.Loc["Session.FitNow"]);
        _fitNowDrawerBtn.Click += (_, _) =>
        {
            _vm.ActiveSessionTab?.FitSessionResolutionCommand.Execute(null);
            CollapseIfUnpinned();
        };

        (_reconnectDrawerBtn, _reconnectDrawerLabel) = CreateDrawerGridButton(_vm.Loc["Action.Refresh"]);
        _reconnectDrawerBtn.Click += (_, _) =>
        {
            _vm.ActiveSessionTab?.ReconnectSessionCommand.Execute(null);
            CollapseIfUnpinned();
        };

        (_toggleModeDrawerBtn, _toggleModeDrawerLabel) = CreateDrawerGridButton("Enhanced / Basic");
        _toggleModeDrawerBtn.Click += (_, _) =>
        {
            _vm.ActiveSessionTab?.ToggleEnhancedBasicModeCommand.Execute(null);
            RefreshSessionContent();
        };

        var displayBtnRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,*,6,Auto") };
        AddGridCell(displayBtnRow, _fitNowDrawerBtn, 0, 0);
        AddGridCell(displayBtnRow, _reconnectDrawerBtn, 0, 2);
        AddGridCell(displayBtnRow, _toggleModeDrawerBtn, 0, 4);

        _chkAutoFit = new CheckBox { FontSize = 11.5, Foreground = TextSoft };
        _chkAutoFit.IsCheckedChanged += (_, _) =>
        {
            if (_syncingDrawerControls || _vm.ActiveSessionTab is null) return;
            var want = _chkAutoFit.IsChecked == true;
            if (_vm.ActiveSessionTab.AutoSyncResolution != want)
            {
                _vm.ActiveSessionTab.ToggleAutoSyncResolutionCommand.Execute(null);
            }
        };

        _chkPreserveAspect = new CheckBox { FontSize = 11.5, Foreground = TextSoft };
        _chkPreserveAspect.IsCheckedChanged += (_, _) =>
        {
            if (_syncingDrawerControls || _vm.ActiveSessionTab is null) return;
            _vm.ActiveSessionTab.PreserveAspectRatio = _chkPreserveAspect.IsChecked == true;
        };

        _vmPowerTitleText = CreateSectionHeader(_vm.Loc["Vdi.VmPowerSection"]);
        (_vmSaveBtn, _vmSaveLabel) = CreateDrawerGridButton(_vm.Loc["Action.SaveState"]);
        _vmSaveBtn.Click += async (_, _) =>
        {
            var nvm = _vm.GetNodeVmForTab(_vm.ActiveSessionTab);
            SetDrawer(VdiDrawerKind.None);
            if (nvm is not null) await _vm.SaveNodeStateAsync(nvm);
        };

        (_vmRestartBtn, _vmRestartLabel) = CreateDrawerGridButton(_vm.Loc["Action.Restart"]);
        _vmRestartBtn.Click += (_, _) =>
        {
            var nvm = _vm.GetNodeVmForTab(_vm.ActiveSessionTab);
            SetDrawer(VdiDrawerKind.None);
            if (nvm is not null) _vm.RequestRestartNode(nvm);
        };

        (_vmShutdownBtn, _vmShutdownLabel) = CreateDrawerGridButton(_vm.Loc["Action.Shutdown"], isDanger: true);
        _vmShutdownBtn.Click += (_, _) =>
        {
            var nvm = _vm.GetNodeVmForTab(_vm.ActiveSessionTab);
            SetDrawer(VdiDrawerKind.None);
            if (nvm is not null) _vm.RequestShutdownNode(nvm);
        };

        var vmPowerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,6,*,6,*") };
        AddGridCell(vmPowerGrid, _vmSaveBtn, 0, 0);
        AddGridCell(vmPowerGrid, _vmRestartBtn, 0, 2);
        AddGridCell(vmPowerGrid, _vmShutdownBtn, 0, 4);

        _vmPowerSection = new StackPanel
        {
            Spacing = 7,
            Children = { _vmPowerTitleText, vmPowerGrid }
        };

        _controlsDrawer = new Border
        {
            Width = 420,
            Margin = new Thickness(0, 6, 0, 0),
            Padding = new Thickness(14, 12),
            Background = new SolidColorBrush(Color.Parse("#F8141824")),
            BorderBrush = BarBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            HorizontalAlignment = HorizontalAlignment.Center,
            IsVisible = false,
            Child = new StackPanel
            {
                Spacing = 11,
                Children =
                {
                    _specialKeysSection,
                    new StackPanel
                    {
                        Spacing = 7,
                        Children = { _displayTitleText, displayBtnRow, _chkAutoFit, _chkPreserveAspect }
                    },
                    _vmPowerSection
                }
            }
        };

        _expandedRootStack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsVisible = false,
            Children = { _expandedBar, _securityDrawer, _controlsDrawer }
        };

        Deactivated += (_, _) => CollapseIfUnpinned();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                if (_openDrawer != VdiDrawerKind.None)
                {
                    SetDrawer(VdiDrawerKind.None);
                    e.Handled = true;
                }
                else if (_isExpanded && !_isPinned)
                {
                    SetExpanded(false);
                    e.Handled = true;
                }
            }
        };

        Content = new Panel
        {
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { _collapsedTab, _expandedRootStack }
        };
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero)
        {
            // Disable Windows 11 automatic 8px top-corner rounding and 1px DWM gray frame so the bar sits 100% flush at Y=0!
            int cornerPref = DWMWCP_DONOTROUND;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

            int borderNone = DWMWA_COLOR_NONE;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderNone, sizeof(int));

            long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            _ = SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle | WS_EX_TOOLWINDOW));
        }
        MeasureAndPositionAtTopEdge();
    }

    private static (Button Button, TextBlock Label) CreateVdiActionButton(
        Geometry iconData,
        string initialText,
        bool isDanger,
        bool showChevron)
    {
        var label = new TextBlock
        {
            Text = initialText,
            FontSize = 11.5,
            FontWeight = FontWeight.Medium,
            Foreground = isDanger ? PillDangerFg : TextBright,
            VerticalAlignment = VerticalAlignment.Center
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new PathIcon
                {
                    Data = iconData,
                    Width = 10.5,
                    Height = 10.5,
                    Foreground = isDanger ? PillDangerFg : TextSoft,
                    VerticalAlignment = VerticalAlignment.Center
                },
                label
            }
        };

        if (showChevron)
        {
            row.Children.Add(new PathIcon
            {
                Data = GeoChevronDown,
                Width = 7.5,
                Height = 4.5,
                Foreground = TextMuted,
                Margin = new Thickness(1, 1, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        var btn = new Button
        {
            Classes = { "subtle", "sm" },
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(10, 0),
            CornerRadius = new CornerRadius(7),
            Background = isDanger ? PillDangerBg : PillNormalBg,
            BorderBrush = isDanger ? PillDangerBorder : PillNormalBorder,
            BorderThickness = new Thickness(1),
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = row
        };

        return (btn, label);
    }

    private static (Button Button, TextBlock Label) CreateDrawerGridButton(string text, bool isDanger = false)
    {
        var lbl = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeight.Medium,
            Foreground = isDanger ? PillDangerFg : TextBright,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var btn = new Button
        {
            Classes = { "subtle", "sm" },
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(8, 0),
            CornerRadius = new CornerRadius(7),
            Background = isDanger ? PillDangerBg : PillNormalBg,
            BorderBrush = isDanger ? PillDangerBorder : PillNormalBorder,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = lbl
        };

        return (btn, lbl);
    }

    private static (Button Button, TextBlock Label) CreateSegButton(string label, Action onClick)
    {
        var txt = new TextBlock
        {
            Text = label,
            FontSize = 11,
            FontWeight = FontWeight.Medium,
            Foreground = TextBright
        };
        var btn = new Button
        {
            Classes = { "ghost" },
            Height = 26,
            MinHeight = 26,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(6),
            Content = txt
        };
        btn.Click += (_, _) => onClick();
        return (btn, txt);
    }

    private CheckBox CreatePolicyCheckBox()
    {
        var cb = new CheckBox
        {
            FontSize = 11.5,
            Foreground = TextSoft
        };
        cb.IsCheckedChanged += async (_, _) =>
        {
            if (_syncingDrawerControls) return;
            _hasUnappliedRedirectionChanges = true;
            var customPolicy = BuildPolicyFromDrawerChecks(forceCustomPreset: true);
            UpdatePresetPillHighlights(SecurityPreset.Custom);
            await _vm.ApplyActiveSessionSecurityPolicyAsync(customPolicy, reconnectNow: false);
        };
        return cb;
    }

    private static TextBlock CreateSectionHeader(string text) => new()
    {
        Text = text,
        FontSize = 11,
        FontWeight = FontWeight.SemiBold,
        Foreground = TextMuted
    };

    private static Control WithCol(Control ctrl, int col)
    {
        Grid.SetColumn(ctrl, col);
        return ctrl;
    }

    private static void AddGridCell(Grid grid, Control ctrl, int row, int col)
    {
        Grid.SetRow(ctrl, row);
        Grid.SetColumn(ctrl, col);
        grid.Children.Add(ctrl);
    }

    private static Border CreateDivider() => new()
    {
        Width = 1,
        Height = 16,
        Background = new SolidColorBrush(Color.Parse("#293348")),
        Margin = new Thickness(3, 0),
        VerticalAlignment = VerticalAlignment.Center
    };

    private void SendKeyAndCloseDrawer(RemoteSpecialKeyKind key)
    {
        var tab = _vm.ActiveSessionTab;
        SetDrawer(VdiDrawerKind.None);
        if (!_isPinned)
        {
            SetExpanded(false);
        }
        tab?.SendSpecialKey(key);
    }

    private async void SelectDrawerPreset(SecurityPreset preset)
    {
        if (_vm.ActiveSessionTab is not { } tab) return;
        SessionSecurityPolicy next = preset == SecurityPreset.Custom
            ? BuildPolicyFromDrawerChecks(forceCustomPreset: true)
            : SessionSecurityPolicy.FromPreset(preset) with { UseEnhancedSession = tab.Node.SecurityPolicy.UseEnhancedSession };

        _hasUnappliedRedirectionChanges = true;
        PopulateSecurityDrawerFromPolicy(next);
        await _vm.ApplyActiveSessionSecurityPolicyAsync(next, reconnectNow: false);
    }

    private SessionSecurityPolicy BuildPolicyFromDrawerChecks(bool forceCustomPreset)
    {
        var current = _vm.ActiveSessionTab?.Node.SecurityPolicy ?? SessionSecurityPolicy.FromPreset(SecurityPreset.Standard);
        return current with
        {
            Preset = forceCustomPreset ? SecurityPreset.Custom : current.Preset,
            AllowClipboard = _chkClipboard.IsChecked == true,
            AllowDrives = _chkDrives.IsChecked == true,
            AllowUsbDevices = _chkUsb.IsChecked == true,
            AllowSmartCards = _chkSmartCards.IsChecked == true,
            AllowAudio = _chkAudio.IsChecked == true,
            AllowAudioRecording = _chkMic.IsChecked == true,
            AllowPrinters = _chkPrinters.IsChecked == true,
            VerifyServerIdentity = _chkVerifyServer.IsChecked == true
        };
    }

    private void PopulateSecurityDrawerFromPolicy(SessionSecurityPolicy p)
    {
        _syncingDrawerControls = true;
        try
        {
            _chkClipboard.IsChecked = p.AllowClipboard;
            _chkDrives.IsChecked = p.AllowDrives;
            _chkUsb.IsChecked = p.AllowUsbDevices;
            _chkSmartCards.IsChecked = p.AllowSmartCards;
            _chkAudio.IsChecked = p.AllowAudio;
            _chkMic.IsChecked = p.AllowAudioRecording;
            _chkPrinters.IsChecked = p.AllowPrinters;
            _chkVerifyServer.IsChecked = p.VerifyServerIdentity;
            UpdatePresetPillHighlights(p.Preset);
        }
        finally
        {
            _syncingDrawerControls = false;
        }
    }

    private void UpdatePresetPillHighlights(SecurityPreset active)
    {
        _presetIsolatedBtn.Background = active == SecurityPreset.Isolated ? PillActiveBg : Brushes.Transparent;
        _presetWorkBtn.Background = active == SecurityPreset.Work ? PillActiveBg : Brushes.Transparent;
        _presetStandardBtn.Background = active == SecurityPreset.Standard ? PillActiveBg : Brushes.Transparent;
        _presetCustomBtn.Background = active == SecurityPreset.Custom ? PillActiveBg : Brushes.Transparent;
    }

    private void ToggleDrawer(VdiDrawerKind target) =>
        SetDrawer(_openDrawer == target ? VdiDrawerKind.None : target);

    private void SetDrawer(VdiDrawerKind next)
    {
        _openDrawer = next;
        _securityDrawer.IsVisible = next == VdiDrawerKind.DevicesAndSecurity;
        _controlsDrawer.IsVisible = next == VdiDrawerKind.DisplayAndKeys;

        _devicesSecBtn.Background = next == VdiDrawerKind.DevicesAndSecurity ? PillActiveBg : PillNormalBg;
        _devicesSecBtn.BorderBrush = next == VdiDrawerKind.DevicesAndSecurity ? PillActiveBorder : PillNormalBorder;
        _keysDisplayBtn.Background = next == VdiDrawerKind.DisplayAndKeys ? PillActiveBg : PillNormalBg;
        _keysDisplayBtn.BorderBrush = next == VdiDrawerKind.DisplayAndKeys ? PillActiveBorder : PillNormalBorder;

        if (next != VdiDrawerKind.None)
        {
            RefreshDrawerContents();
        }
        MeasureAndPositionAtTopEdge();
    }

    private void RefreshDrawerContents()
    {
        var active = _vm.ActiveSessionTab;
        if (active is null) return;

        _secDrawerShieldSummary.Text = $"{active.Title} · {active.SecurityShieldText}";
        _presetIsolatedLabel.Text = _vm.Loc["Policy.IsolatedShort"];
        _presetWorkLabel.Text = _vm.Loc["Policy.WorkShort"];
        _presetStandardLabel.Text = _vm.Loc["Policy.StandardShort"];
        _presetCustomLabel.Text = _vm.Loc["Policy.CustomShort"];
        _redirectionTitleText.Text = _vm.Loc["Vdi.RedirectionSection"];
        _chkClipboard.Content = _vm.Loc["Policy.AllowClipboard"];
        _chkDrives.Content = _vm.Loc["Policy.AllowDrives"];
        _chkUsb.Content = _vm.Loc["Policy.AllowUsb"];
        _chkSmartCards.Content = _vm.Loc["Policy.AllowSmartCards"];
        _chkAudio.Content = _vm.Loc["Policy.AllowAudio"];
        _chkMic.Content = _vm.Loc["Policy.AllowMic"];
        _chkPrinters.Content = _vm.Loc["Policy.AllowPrinters"];
        _chkVerifyServer.Content = _vm.Loc["Policy.VerifyIdentity"];
        _reconnectNoticeText.Text = _vm.Loc["Vdi.ReconnectNotice"];
        _applyReconnectBtnLabel.Text = _vm.Loc["Vdi.ApplyReconnect"];
        _pendingReconnectBanner.BorderBrush = _hasUnappliedRedirectionChanges
            ? PillActiveBorder
            : new SolidColorBrush(Color.Parse("#364D7D"));

        PopulateSecurityDrawerFromPolicy(active.Node.SecurityPolicy);

        _syncingDrawerControls = true;
        try
        {
            _specialKeysSection.IsVisible = active.SupportsSpecialKeys;
            _specialKeysTitleText.Text = _vm.Loc["Vdi.SpecialKeysSection"];
            _keyCadLabel.Text = _vm.Loc["Vdi.CtrlAltDel"];
            _keyTaskMgrLabel.Text = _vm.Loc["Vdi.TaskManager"];
            _keyWinLabel.Text = _vm.Loc["Vdi.WinStart"];
            _keyAltTabLabel.Text = _vm.Loc["Vdi.AltTab"];
            _chkRemoteShortcuts.Content = _vm.Loc["Vdi.RemoteShortcuts"];
            _chkRemoteShortcuts.IsChecked = active.RemoteKeyboardShortcutsEnabled;

            _displayTitleText.Text = _vm.Loc["Vdi.DisplaySection"];
            _fitNowDrawerLabel.Text = _vm.Loc["Session.FitNow"];
            _fitNowDrawerBtn.IsVisible = active.SupportsDynamicResolution;
            _reconnectDrawerLabel.Text = _vm.Loc["Action.Refresh"];
            _toggleModeDrawerBtn.IsVisible = active.IsHyperVSession;
            _toggleModeDrawerLabel.Text = string.Format(_vm.Loc["Vdi.ModeFmt"], active.ModeButtonLabel);
            _chkAutoFit.Content = _vm.Loc["Session.AutoFit"];
            _chkAutoFit.IsVisible = active.SupportsDynamicResolution;
            _chkAutoFit.IsChecked = active.AutoSyncResolution;
            _chkPreserveAspect.Content = _vm.Loc["Vdi.PreserveAspect"];
            _chkPreserveAspect.IsVisible = active.SupportsSpecialKeys;
            _chkPreserveAspect.IsChecked = active.PreserveAspectRatio;

            var nodeVm = _vm.GetNodeVmForTab(active);
            _vmPowerSection.IsVisible = nodeVm is { CanControlRunningPower: true };
            _vmPowerTitleText.Text = _vm.Loc["Vdi.VmPowerSection"];
            _vmSaveLabel.Text = _vm.Loc["Action.SaveState"];
            _vmRestartLabel.Text = _vm.Loc["Action.Restart"];
            _vmShutdownLabel.Text = _vm.Loc["Action.Shutdown"];
        }
        finally
        {
            _syncingDrawerControls = false;
        }
    }

    public void CollapseIfUnpinned()
    {
        if (_isDraggingX) return;
        if (_openDrawer != VdiDrawerKind.None)
        {
            SetDrawer(VdiDrawerKind.None);
        }
        if (_isExpanded && !_isPinned)
        {
            SetExpanded(false);
        }
    }

    public void RefreshSessionContent()
    {
        var active = _vm.ActiveSessionTab;
        var activeTitle = active?.Title ?? AppBranding.DisplayName;
        _collapsedTitleText.Text = activeTitle;
        _collapsedBadgeText.Text = active is not null ? $"· {active.PresetShortBadge}" : string.Empty;

        _devicesSecBtn.IsVisible = active?.SupportsDeviceRedirection == true;
        _devicesSecLabel.Text = active is not null
            ? $"{_vm.Loc["Vdi.DevicesSecurity"]} ({active.PresetShortBadge})"
            : _vm.Loc["Vdi.DevicesSecurity"];
        _keysDisplayLabel.Text = _vm.Loc["Vdi.KeysDisplay"];

        _minLabel.Text = _vm.Loc["Vdi.MinimizeBtn"];
        _restoreLabel.Text = _vm.Loc["Vdi.RestoreBtn"];
        _disconnectLabel.Text = _vm.Loc["Vdi.DisconnectBtn"];

        ToolTip.SetTip(_collapsedTab, _vm.Loc["Vdi.ExpandHint"]);
        ToolTip.SetTip(_pinBtn, _vm.Loc["Vdi.Pin"]);
        ToolTip.SetTip(_minBtn, _vm.Loc["Vdi.MinimizeHost"]);
        ToolTip.SetTip(_restoreBtn, _vm.Loc["Vdi.RestoreWindow"]);
        ToolTip.SetTip(_disconnectBtn, _vm.Loc["Vdi.Disconnect"]);
        UpdatePinVisual();

        _tabsStrip.Children.Clear();
        foreach (var tab in _vm.TabStrip)
        {
            var isAct = ReferenceEquals(tab, active);
            var tabBtn = new Button
            {
                Classes = { "ghost" },
                Height = 28,
                MinHeight = 28,
                Background = isAct ? PillActiveBg : Brushes.Transparent,
                BorderBrush = isAct ? new SolidColorBrush(Color.Parse("#3B558C")) : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(9, 0),
                CornerRadius = new CornerRadius(7),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new Ellipse
                        {
                            Width = 6,
                            Height = 6,
                            Fill = new SolidColorBrush(Color.Parse(isAct ? "#22C55E" : "#64748B")),
                            VerticalAlignment = VerticalAlignment.Center
                        },
                        new TextBlock
                        {
                            Text = tab.Title,
                            FontSize = 11.5,
                            MaxWidth = 130,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            FontWeight = isAct ? FontWeight.SemiBold : FontWeight.Normal,
                            Foreground = isAct ? TextBright : TextMuted,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
            };
            var captured = tab;
            tabBtn.Click += (_, _) =>
            {
                _hasUnappliedRedirectionChanges = false;
                SetDrawer(VdiDrawerKind.None);
                _vm.SelectSessionTabCommand.Execute(captured);
                RefreshSessionContent();
            };
            _tabsStrip.Children.Add(tabBtn);
        }

        if (_openDrawer != VdiDrawerKind.None)
        {
            RefreshDrawerContents();
        }

        MeasureAndPositionAtTopEdge();
    }

    public void ShowExpandedBriefly()
    {
        _hasUnappliedRedirectionChanges = false;
        SetDrawer(VdiDrawerKind.None);
        RefreshSessionContent();
        // Start unobtrusively collapsed as the compact top pill unless explicitly pinned by the user
        SetExpanded(_isPinned);
    }

    private void SetExpanded(bool expanded)
    {
        if (!expanded)
        {
            _openDrawer = VdiDrawerKind.None;
            _securityDrawer.IsVisible = false;
            _controlsDrawer.IsVisible = false;
        }
        _isExpanded = expanded;
        _expandedRootStack.IsVisible = expanded;
        _collapsedTab.IsVisible = !expanded;
        MeasureAndPositionAtTopEdge();
    }

    private void UpdatePinVisual()
    {
        _pinBtn.Background = _isPinned ? PillActiveBg : Brushes.Transparent;
        _pinBtn.BorderBrush = _isPinned ? PillActiveBorder : Brushes.Transparent;
        _pinIcon.Foreground = new SolidColorBrush(Color.Parse(_isPinned ? "#93C5FD" : "#94A3B8"));
    }

    private void OnBarDragPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is Visual v)
        {
            for (Visual? cur = v; cur is not null && !ReferenceEquals(cur, sender); cur = cur.GetVisualParent())
            {
                if (cur is Button or CheckBox) return;
            }
        }

        var scale = RenderScaling > 0 ? RenderScaling : 1.0;
        _isDraggingX = true;
        _dragMovedSignificantly = false;
        _dragStartPointerScreenX = Position.X + (int)Math.Round(e.GetPosition(this).X * scale);
        _dragStartWinX = Position.X;
        e.Pointer.Capture(_expandedRootStack.IsVisible ? _expandedBar : _collapsedTab);
    }

    private void OnBarDragPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingX) return;
        var screen = Screens.ScreenFromWindow(_ownerWindow) ?? Screens.Primary;
        if (screen is null) return;

        var scale = RenderScaling > 0 ? RenderScaling : 1.0;
        var currScreenX = Position.X + (int)Math.Round(e.GetPosition(this).X * scale);
        if (Math.Abs(currScreenX - _dragStartPointerScreenX) > 4)
        {
            _dragMovedSignificantly = true;
        }

        var winPxW = Math.Max(80, (int)Math.Round(Width * scale));
        var minX = screen.Bounds.X + 16;
        var maxX = Math.Max(minX, screen.Bounds.Right - winPxW - 16);
        var nextX = Math.Clamp(_dragStartWinX + (currScreenX - _dragStartPointerScreenX), minX, maxX);

        Position = new PixelPoint(nextX, screen.Bounds.Y);
        if (maxX > minX)
        {
            _customHorizontalRatio = (double)(nextX - minX) / (maxX - minX);
        }
    }

    private void OnBarDragPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDraggingX) return;
        _isDraggingX = false;
        e.Pointer.Capture(null);
    }

    private void OnCollapsedTabPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var wasDragging = _isDraggingX;
        var moved = _dragMovedSignificantly;
        OnBarDragPointerReleased(sender, e);
        if (wasDragging && !moved && e.InitialPressMouseButton == MouseButton.Left)
        {
            SetExpanded(true);
            Activate();
        }
    }

    public void MeasureAndPositionAtTopEdge()
    {
        Control activeRoot = _isExpanded ? _expandedRootStack : _collapsedTab;
        activeRoot.Measure(Size.Infinity);

        var logicalW = Math.Max(148, Math.Ceiling(activeRoot.DesiredSize.Width));
        var logicalH = Math.Max(20, Math.Ceiling(activeRoot.DesiredSize.Height));
        Width = logicalW;
        Height = logicalH;

        var screen = Screens.ScreenFromWindow(_ownerWindow) ?? Screens.Primary;
        if (screen is null) return;

        var scale = RenderScaling > 0 ? RenderScaling : 1.0;
        var winPxW = (int)Math.Round(logicalW * scale);

        int targetX;
        if (_customHorizontalRatio.HasValue)
        {
            var minX = screen.Bounds.X + 16;
            var maxX = Math.Max(minX, screen.Bounds.Right - winPxW - 16);
            targetX = minX + (int)Math.Round(_customHorizontalRatio.Value * (maxX - minX));
        }
        else
        {
            targetX = screen.Bounds.X + (screen.Bounds.Width - winPxW) / 2;
        }

        Position = new PixelPoint(targetX, screen.Bounds.Y);
    }
}
