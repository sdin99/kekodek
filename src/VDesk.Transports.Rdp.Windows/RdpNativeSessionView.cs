using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using VDesk.Application.Localization;
using VDesk.Domain;
using VDesk.UI.Shared.Abstractions;

namespace VDesk.Transports.Rdp.Windows;

[ComImport]
[Guid("336d5562-efa8-482e-8cb3-c5c0fc7a7db6")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IMsTscAxEvents
{
    [DispId(1)] void OnConnecting();
    [DispId(2)] void OnConnected();
    [DispId(3)] void OnLoginComplete();
    [DispId(4)] void OnDisconnected(int discReason);
    [DispId(5)] void OnEnterFullScreenMode();
    [DispId(6)] void OnLeaveFullScreenMode();
    [DispId(10)] void OnFatalError(int errorCode);
    [DispId(12)] void OnRemoteDesktopSizeChange(int width, int height);
    [DispId(22)] void OnLogonError(int lError);
}

[ClassInterface(ClassInterfaceType.None)]
public sealed class RdpComEventSink : StandardOleMarshalObject, IMsTscAxEvents
{
    private readonly Action _onConnecting;
    private readonly Action _onConnected;
    private readonly Action _onLoginComplete;
    private readonly Action<int> _onDisconnected;
    private readonly Action _onEnterFullScreen;
    private readonly Action _onLeaveFullScreen;
    private readonly Action<int, int> _onRemoteDesktopSizeChange;

    public RdpComEventSink(
        Action onConnecting,
        Action onConnected,
        Action onLoginComplete,
        Action<int> onDisconnected,
        Action onEnterFullScreen,
        Action onLeaveFullScreen,
        Action<int, int> onRemoteDesktopSizeChange)
    {
        _onConnecting = onConnecting;
        _onConnected = onConnected;
        _onLoginComplete = onLoginComplete;
        _onDisconnected = onDisconnected;
        _onEnterFullScreen = onEnterFullScreen;
        _onLeaveFullScreen = onLeaveFullScreen;
        _onRemoteDesktopSizeChange = onRemoteDesktopSizeChange;
    }

    public void OnConnecting() => _onConnecting();
    public void OnConnected() => _onConnected();
    public void OnLoginComplete() => _onLoginComplete();
    public void OnDisconnected(int discReason) => _onDisconnected(discReason);
    public void OnEnterFullScreenMode() => _onEnterFullScreen();
    public void OnLeaveFullScreenMode() => _onLeaveFullScreen();
    public void OnFatalError(int errorCode) => _onDisconnected(errorCode);
    public void OnRemoteDesktopSizeChange(int width, int height) => _onRemoteDesktopSizeChange(width, height);
    public void OnLogonError(int lError) { }
}

/// <summary>
/// Flicker-free dark Win32 host panel that suppresses default Win32 light-gray WM_ERASEBKGND flashes
/// and keeps both its own HWND and Avalonia's intermediate NativeControlHost wrapper HWND region-synced on every native resize
/// so 0px-bezel sessions fit seamlessly inside the 12px rounded floating island without ever clipping enlarged/maximized viewports.
/// </summary>
internal sealed class DarkHostPanel : System.Windows.Forms.Panel
{
    private const int WM_SIZE = 0x0005;
    private const int WM_SHOWWINDOW = 0x0018;
    private const int WM_WINDOWPOSCHANGED = 0x0047;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private readonly record struct AppliedRegionState(IntPtr Hwnd, int Width, int Height, bool Clip, uint Dpi);

    private sealed class WrapperHwndWatcher(DarkHostPanel owner) : System.Windows.Forms.NativeWindow
    {
        protected override void WndProc(ref System.Windows.Forms.Message m)
        {
            base.WndProc(ref m);
            if (m.Msg is WM_SIZE or WM_WINDOWPOSCHANGED or WM_SHOWWINDOW)
            {
                owner.OnWrapperNativeBoundsChanged();
            }
        }
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect, int nWidthEllipse, int nHeightEllipse);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private static readonly System.Drawing.SolidBrush DarkFill = new(System.Drawing.Color.FromArgb(17, 20, 29));
    private bool _clipBottomCorners = true;
    private IntPtr _topLevelWindowHwnd;
    private WrapperHwndWatcher? _wrapperWatcher;
    private AppliedRegionState _panelRgnState;
    private AppliedRegionState _wrapperRgnState;

    public event Action? HostViewportSizeChanged;

    public DarkHostPanel(IntPtr topLevelWindowHwnd)
    {
        _topLevelWindowHwnd = topLevelWindowHwnd;
        SetStyle(
            System.Windows.Forms.ControlStyles.Opaque |
            System.Windows.Forms.ControlStyles.UserPaint |
            System.Windows.Forms.ControlStyles.AllPaintingInWmPaint,
            true);
        BackColor = System.Drawing.Color.FromArgb(17, 20, 29);
    }

    public void SetClipBottomCorners(bool clip, IntPtr topLevelWindowHwnd)
    {
        if (topLevelWindowHwnd != IntPtr.Zero) _topLevelWindowHwnd = topLevelWindowHwnd;
        _clipBottomCorners = clip;
        RefreshCornerRegions(_topLevelWindowHwnd);
    }

    public void RefreshCornerRegions(IntPtr topLevelWindowHwnd)
    {
        if (topLevelWindowHwnd != IntPtr.Zero) _topLevelWindowHwnd = topLevelWindowHwnd;
        if (!IsHandleCreated || IsDisposed) return;

        EnsureWrapperWatcherAttached();

        var wrapperHwnd = GetParent(Handle);
        if (wrapperHwnd != IntPtr.Zero && wrapperHwnd != _topLevelWindowHwnd)
        {
            // Keep DarkHostPanel client bounds synced if wrapperHwnd was just resized by Avalonia's NativeControlHost!
            if (GetClientRect(wrapperHwnd, out var wrc))
            {
                var ww = wrc.Right - wrc.Left;
                var wh = wrc.Bottom - wrc.Top;
                if (ww > 4 && wh > 4 && GetClientRect(Handle, out var prc))
                {
                    var pw = prc.Right - prc.Left;
                    var ph = prc.Bottom - prc.Top;
                    if (pw != ww || ph != wh)
                    {
                        _ = SetWindowPos(Handle, IntPtr.Zero, 0, 0, ww, wh, SWP_NOZORDER | SWP_NOACTIVATE);
                    }
                }
            }

            ApplySingleHwndBottomRoundRgn(wrapperHwnd, _clipBottomCorners, ref _wrapperRgnState);
        }

        ApplySingleHwndBottomRoundRgn(Handle, _clipBottomCorners, ref _panelRgnState);
    }

    private void EnsureWrapperWatcherAttached()
    {
        if (!IsHandleCreated || IsDisposed) return;
        var wrapperHwnd = GetParent(Handle);
        if (wrapperHwnd == IntPtr.Zero || wrapperHwnd == _topLevelWindowHwnd)
        {
            ReleaseWrapperWatcher();
            return;
        }

        if (_wrapperWatcher is not null && _wrapperWatcher.Handle == wrapperHwnd)
        {
            return;
        }

        ReleaseWrapperWatcher();
        try
        {
            _wrapperWatcher = new WrapperHwndWatcher(this);
            _wrapperWatcher.AssignHandle(wrapperHwnd);
        }
        catch
        {
            _wrapperWatcher = null;
        }
    }

    private void ReleaseWrapperWatcher()
    {
        if (_wrapperWatcher is null) return;
        try
        {
            if (_wrapperWatcher.Handle != IntPtr.Zero)
            {
                _wrapperWatcher.ReleaseHandle();
            }
        }
        catch
        {
            // Ignore teardown race
        }
        _wrapperWatcher = null;
    }

    private void OnWrapperNativeBoundsChanged()
    {
        if (IsDisposed || !IsHandleCreated) return;
        RefreshCornerRegions(_topLevelWindowHwnd);
        HostViewportSizeChanged?.Invoke();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RefreshCornerRegions(_topLevelWindowHwnd);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        ReleaseWrapperWatcher();
        base.OnHandleDestroyed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ReleaseWrapperWatcher();
        }
        base.Dispose(disposing);
    }

    protected override void WndProc(ref System.Windows.Forms.Message m)
    {
        base.WndProc(ref m);
        if (m.Msg is WM_SIZE or WM_WINDOWPOSCHANGED or WM_SHOWWINDOW)
        {
            RefreshCornerRegions(_topLevelWindowHwnd);
            HostViewportSizeChanged?.Invoke();
        }
    }

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        RefreshCornerRegions(_topLevelWindowHwnd);
    }

    private static void ApplySingleHwndBottomRoundRgn(IntPtr targetHwnd, bool clip, ref AppliedRegionState lastState)
    {
        if (targetHwnd == IntPtr.Zero) return;
        if (!clip)
        {
            if (lastState.Hwnd != targetHwnd || lastState.Clip)
            {
                _ = SetWindowRgn(targetHwnd, IntPtr.Zero, true);
                lastState = new AppliedRegionState(targetHwnd, 0, 0, false, 0);
            }
            return;
        }

        if (!GetClientRect(targetHwnd, out var rc)) return;
        var w = rc.Right - rc.Left;
        var h = rc.Bottom - rc.Top;
        if (w <= 4 || h <= 4) return;

        var dpi = GetDpiForWindow(targetHwnd);
        var desired = new AppliedRegionState(targetHwnd, w, h, true, dpi);
        if (lastState == desired)
        {
            return;
        }

        var scale = dpi >= 96 ? dpi / 96.0 : 1.0;
        var r = Math.Max(8, (int)Math.Round(11.0 * scale));

        var hRgn = CreateRoundRectRgn(0, -r - 8, w + 1, h + 1, r * 2, r * 2);
        if (hRgn != IntPtr.Zero)
        {
            if (SetWindowRgn(targetHwnd, hRgn, true) == 0)
            {
                _ = DeleteObject(hRgn);
            }
            else
            {
                lastState = desired;
            }
        }
    }

    protected override void OnPaintBackground(System.Windows.Forms.PaintEventArgs e)
    {
        e.Graphics.FillRectangle(DarkFill, ClientRectangle);
    }
}

public sealed class RdpNativeSessionView : NativeControlHost, ISessionControlHandle
{
    // Verified binary vtable GUIDs & offsets from Windows 11 mstscax.dll TypeLib
    private static readonly Guid IID_NonScriptable = new("2f079c4c-87b2-4afd-97ab-20cdb43038ae");
    private static readonly Guid IID_NonScriptable2 = new("17a5e535-4072-4fa4-af32-c8d0d47345e9");
    private static readonly Guid IID_NonScriptable3 = new("b3378d90-0728-45c7-8ed7-b6159fb92219");
    private static readonly Guid IID_NonScriptable5 = new("4f6996d5-d7b1-412c-b0ff-063718566907");

    private const int Offset_SendKeys = 112;                        // IMsRdpClientNonScriptable::SendKeys
    private const int Offset_PutUIParentWindowHandle = 120;         // IMsRdpClientNonScriptable2::put_UIParentWindowHandle
    private const int Offset_PutShowRedirWarning = 136;             // IMsRdpClientNonScriptable3::put_ShowRedirectionWarningDialog
    private const int Offset_PutPromptForCredentials = 152;         // IMsRdpClientNonScriptable3::put_PromptForCredentials
    private const int Offset_PutNegotiateSecurityLayer = 168;       // IMsRdpClientNonScriptable3::put_NegotiateSecurityLayer
    private const int Offset_PutEnableCredSspSupport = 184;         // IMsRdpClientNonScriptable3::put_EnableCredSspSupport
    private const int Offset_PutRedirectDynamicDrives = 200;        // IMsRdpClientNonScriptable3::put_RedirectDynamicDrives
    private const int Offset_PutRedirectDynamicDevices = 216;       // IMsRdpClientNonScriptable3::put_RedirectDynamicDevices
    private const int Offset_PutDisableConnectionBar = 464;         // IMsRdpClientNonScriptable5::put_DisableConnectionBar
    private const int Offset_PutAllowPromptingForCredentials = 504; // IMsRdpClientNonScriptable5::put_AllowPromptingForCredentials

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint reservedFlag, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", EntryPoint = "CredFree", SetLastError = true)]
    private static extern void CredFree(IntPtr cred);

    private static bool HasSavedWindowsRdpCredential(string server, int port, string? vmResourceId)
    {
        string[] targets = string.IsNullOrWhiteSpace(vmResourceId)
            ? [$"TERMSRV/{server}", $"TERMSRV/{server}:{port}", server]
            : [$"TERMSRV/{server}", $"TERMSRV/{server}:{port}", $"Microsoft Virtual Console Service/{vmResourceId}", server];

        uint[] credTypes = [2u, 1u, 4u]; // DOMAIN_PASSWORD, GENERIC, DOMAIN_VISIBLE_PASSWORD
        foreach (var t in targets)
        {
            foreach (var type in credTypes)
            {
                if (CredRead(t, type, 0, out var ptr) && ptr != IntPtr.Zero)
                {
                    CredFree(ptr);
                    return true;
                }
            }
        }
        return false;
    }

    private ConnectionNode _node;
    private readonly string? _decryptedSecret;
    private readonly Action<string> _onStatus;

    private DarkHostPanel? _hostContainer;
    private System.Windows.Forms.Label? _darkStatusOverlay;
    private RdpAxHost? _axHost;
    private object? _ocx;
    private IConnectionPoint? _eventConnectionPoint;
    private int _eventCookie;
    private RdpComEventSink? _eventSink;
    private IntPtr _parentWindowHwnd;
    private DispatcherTimer? _resizeDebounce;
    private DispatcherTimer? _preLoginResizeTimer;
    private DateTime _lastPreLoginReconnectUtc = DateTime.MinValue;
    private bool _hadActiveSession;
    private bool _loginCompleted;
    private bool _lastConnectUsedSilentAuth;
    private int _logonWatchdogGeneration;
    private int _displaySyncGeneration;
    private int _remoteDesktopWidth = 1280;
    private int _remoteDesktopHeight = 800;
    private bool _preserveAspectRatio = true;
    private bool _remoteKeyboardShortcutsEnabled = true;
    private bool _forcePromptRetry;
    private bool _triedBasicFallback;
    private bool _isContainerFullScreen;
    private bool _isReconnecting;
    private bool _connectScheduled;
    private bool _disposed;

    public Avalonia.Controls.Control View => this;
    public bool UseEnhancedMode { get; set; }
    public bool AutoSyncDisplaySettings { get; set; } = true;
    public bool SupportsSpecialKeys => true;
    public bool SupportsDeviceRedirection => true;

    public bool PreserveAspectRatio
    {
        get => _preserveAspectRatio;
        set
        {
            if (_preserveAspectRatio == value) return;
            _preserveAspectRatio = value;
            LayoutAxHostViewport();
        }
    }

    public bool RemoteKeyboardShortcutsEnabled
    {
        get => _remoteKeyboardShortcutsEnabled;
        set
        {
            if (_remoteKeyboardShortcutsEnabled == value) return;
            _remoteKeyboardShortcutsEnabled = value;
            ApplyLiveKeyboardHookMode();
        }
    }

    public event Action? ExitedCleanly;
    public event Action<bool>? EnhancedModeChanged;
    public event Action<SessionErrorDiagnostic?>? ErrorDiagnosticReported;

    public RdpNativeSessionView(ConnectionNode node, string? decryptedSecret, Action<string> onStatus)
    {
        _node = node;
        _decryptedSecret = decryptedSecret;
        _onStatus = onStatus;
        UseEnhancedMode = node.SecurityPolicy.UseEnhancedSession;

        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        _parentWindowHwnd = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? parent.Handle;

        _hostContainer = new DarkHostPanel(_parentWindowHwnd)
        {
            Width = 1280,
            Height = 800
        };
        _hostContainer.Resize += (_, _) => LayoutAxHostViewport();
        _hostContainer.HostViewportSizeChanged += () =>
        {
            LayoutAxHostViewport();
            if (AutoSyncDisplaySettings)
            {
                ScheduleDynamicDisplayUpdate();
            }
        };

        _darkStatusOverlay = new System.Windows.Forms.Label
        {
            Dock = System.Windows.Forms.DockStyle.Fill,
            BackColor = System.Drawing.Color.FromArgb(17, 20, 29),
            ForeColor = System.Drawing.Color.FromArgb(148, 163, 184),
            TextAlign = System.Drawing.ContentAlignment.MiddleCenter,
            Font = new System.Drawing.Font("Segoe UI", 10f),
            Text = LocalizationService.T("Rdp.OverlayPreparing")
        };
        _hostContainer.Controls.Add(_darkStatusOverlay);
        _hostContainer.CreateControl();

        MountFreshAxControl();

        Dispatcher.UIThread.Post(() =>
        {
            var topHwnd = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? _parentWindowHwnd;
            _hostContainer?.RefreshCornerRegions(topHwnd);
            LayoutAxHostViewport();
        }, DispatcherPriority.Loaded);

        if (!_connectScheduled)
        {
            _connectScheduled = true;
            Dispatcher.UIThread.Post(ConnectInternal, DispatcherPriority.Background);
        }

        return new PlatformHandle(_hostContainer.Handle, "HWND");
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        var topHwnd = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? _parentWindowHwnd;
        _hostContainer?.RefreshCornerRegions(topHwnd);
        LayoutAxHostViewport();
        Dispatcher.UIThread.Post(() =>
        {
            _hostContainer?.RefreshCornerRegions(topHwnd);
            LayoutAxHostViewport();
        }, DispatcherPriority.Render);
        if (AutoSyncDisplaySettings)
        {
            ScheduleDynamicDisplayUpdate();
        }
    }

    // Route fullscreen to VDesk's unified Citrix VDI-style container fullscreen across all VMs & RDP!
    public bool TryEnterNativeFullScreen() => false;

    public void SetContainerFullScreen(bool isFullScreen)
    {
        if (_disposed) return;
        _isContainerFullScreen = isFullScreen;

        var topHwnd = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? _parentWindowHwnd;
        _hostContainer?.SetClipBottomCorners(!isFullScreen, topHwnd);

        // Never set _ocx.FullScreen = true: VDesk's MainWindow owns the fullscreen surface and CitrixVdiOverlayWindow owns the top bar.
        // Keeping _ocx.FullScreen = false + IMsRdpClientNonScriptable5::DisableConnectionBar = true guarantees mstsc's "localhost" bar never appears!
        if (_ocx is not null)
        {
            try
            {
                var fsObj = GetComProperty(_ocx, "FullScreen");
                if (fsObj is bool trueFs && trueFs)
                {
                    SetComProperty(_ocx, "FullScreen", false);
                }
            }
            catch { /* ignore */ }
        }

        LayoutAxHostViewport();
        if (AutoSyncDisplaySettings)
        {
            ScheduleMultiStageDisplaySync();
        }

        if (_axHost is { Visible: true, IsDisposed: false })
        {
            _axHost.Focus();
        }
    }

    public void ApplyUpdatedNodePolicy(ConnectionNode updatedNode, bool reconnectNow)
    {
        ArgumentNullException.ThrowIfNull(updatedNode);
        _node = updatedNode;
        if (reconnectNow)
        {
            Reconnect();
        }
    }

    public unsafe void SendSpecialKey(RemoteSpecialKeyKind key)
    {
        if (_disposed || _ocx is null) return;
        if (_axHost is { Visible: true, IsDisposed: false })
        {
            _axHost.Focus();
        }

        // Hardware XT scan-code sequences formatted for IMsRdpClientNonScriptable::SendKeys
        (short[] keyUp, int[] keyData) pair = key switch
        {
            RemoteSpecialKeyKind.CtrlAltDel => (
                [0, 0, 0, -1, -1, -1],
                [0x001D0001, 0x00380001, 0x01530001, unchecked((int)0xC1530001), unchecked((int)0xC0380001), unchecked((int)0xC01D0001)]),
            RemoteSpecialKeyKind.TaskManager => (
                [0, 0, 0, -1, -1, -1],
                [0x001D0001, 0x002A0001, 0x00010001, unchecked((int)0xC0010001), unchecked((int)0xC02A0001), unchecked((int)0xC01D0001)]),
            RemoteSpecialKeyKind.WindowsStart => (
                [0, -1],
                [0x015B0001, unchecked((int)0xC15B0001)]),
            RemoteSpecialKeyKind.AltTab => (
                [0, 0, -1, -1],
                [0x00380001, 0x000F0001, unchecked((int)0xC00F0001), unchecked((int)0xC0380001)]),
            _ => ([], [])
        };
        var (keyUp, keyData) = pair;
        SendRawScancodeSequence(keyUp, keyData);
    }

    internal unsafe void SendRawScancodeSequence(short[] keyUp, int[] keyData)
    {
        if (_disposed || _ocx is null || keyUp.Length == 0 || keyUp.Length != keyData.Length) return;

        var pUnk = Marshal.GetIUnknownForObject(_ocx);
        try
        {
            if (Marshal.QueryInterface(pUnk, in IID_NonScriptable, out var pNs) == 0 && pNs != IntPtr.Zero)
            {
                try
                {
                    fixed (short* pUp = keyUp)
                    fixed (int* pData = keyData)
                    {
                        var vtbl = *(IntPtr**)pNs;
                        var sendKeysFn = (delegate* unmanaged[Stdcall]<IntPtr, int, short*, int*, int>)vtbl[Offset_SendKeys / IntPtr.Size];
                        _ = sendKeysFn(pNs, keyUp.Length, pUp, pData);
                    }
                }
                finally
                {
                    Marshal.Release(pNs);
                }
            }
        }
        catch
        {
            // Ignore if session has not finished input channel negotiation yet
        }
        finally
        {
            Marshal.Release(pUnk);
        }
    }

    public IRemoteScreenBridge? CreateRemoteScreenBridge() => new RdpRemoteScreenBridge(this);

    public void Reconnect()
    {
        if (_disposed) return;
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                _isReconnecting = true; try { TearDownActiveOcx(); } finally { _isReconnecting = false; }
                if (_hostContainer is not null && !_hostContainer.IsDisposed)
                {
                    SetDarkOverlay(LocalizationService.T("Rdp.OverlayReconnecting"));
                    MountFreshAxControl();
                    ConnectInternal();
                }
            }
            catch (Exception ex)
            {
                var safe = SecurityValidator.RedactSensitiveText(ex.Message);
                SetDarkOverlay(LocalizationService.Tf("Rdp.OverlayReconnectErrFmt", safe));
                _onStatus($"Reconnect error: {safe}");
            }
        }, DispatcherPriority.Background);
    }

    public void FitResolution() => SyncDisplayForCurrentMode();

    private void MountFreshAxControl()
    {
        if (_hostContainer is null) return;

        _axHost = RdpAxHost.CreateBestAvailable();
        ((ISupportInitialize)_axHost).BeginInit();
        _axHost.Dock = System.Windows.Forms.DockStyle.None;
        _axHost.Visible = false; // Keep white unpainted ActiveX hidden until session frame stream connects!
        _hostContainer.Controls.Add(_axHost);
        ((ISupportInitialize)_axHost).EndInit();
        _axHost.CreateControl();
        LayoutAxHostViewport();

        _ocx = _axHost.GetOcxInstance();
        AttachEventSink();
    }

    private void AttachEventSink()
    {
        if (_ocx is not IConnectionPointContainer icpc) return;
        try
        {
            var eventsGuid = typeof(IMsTscAxEvents).GUID;
            icpc.FindConnectionPoint(ref eventsGuid, out var cp);
            if (cp is null) return;

            _eventSink = new RdpComEventSink(
                onConnecting: () => Dispatcher.UIThread.Post(() =>
                {
                    SetDarkOverlay(LocalizationService.T("Rdp.OverlayAuthenticating"));
                    _onStatus("Authenticating...");
                }),
                onConnected: () => Dispatcher.UIThread.Post(() =>
                {
                    _hadActiveSession = true;
                    _loginCompleted = false;
                    SyncTrackedRemoteDesktopSizeFromOcx();
                    LayoutAxHostViewport();
                    if (_axHost is not null && !_axHost.IsDisposed)
                    {
                        _axHost.Visible = true;
                        _axHost.BringToFront();
                        _axHost.Focus();
                    }
                    var (_, _, scale) = GetEffectiveTargetDimensions();
                    _onStatus($"Connected · {_remoteDesktopWidth}×{_remoteDesktopHeight} ({scale}%)");
                    if (AutoSyncDisplaySettings)
                    {
                        ScheduleDynamicDisplayUpdate();
                    }
                    ScheduleAutoLogonWatchdog();
                }),
                onLoginComplete: () => Dispatcher.UIThread.Post(() =>
                {
                    _loginCompleted = true;
                    _preLoginResizeTimer?.Stop();
                    SyncTrackedRemoteDesktopSizeFromOcx();
                    LayoutAxHostViewport();
                    var (_, _, scale) = GetEffectiveTargetDimensions();
                    _onStatus($"Active · {_remoteDesktopWidth}×{_remoteDesktopHeight} ({scale}%)");
                    if (AutoSyncDisplaySettings)
                    {
                        ScheduleMultiStageDisplaySync();
                    }
                }),
                onDisconnected: reason => Dispatcher.UIThread.Post(() => HandleDisconnected(reason)),
                onEnterFullScreen: () => Dispatcher.UIThread.Post(() =>
                {
                    // Suppress accidental Ctrl+Alt+Break native mstsc fullscreen so localhost BBar never appears!
                    if (_ocx is not null)
                    {
                        SetComProperty(_ocx, "FullScreen", false);
                    }
                    if (AutoSyncDisplaySettings)
                    {
                        SyncDisplayForCurrentMode();
                    }
                }),
                onLeaveFullScreen: () => Dispatcher.UIThread.Post(() =>
                {
                    ScheduleMultiStageDisplaySync();
                    if (_axHost is not null && !_axHost.IsDisposed) _axHost.Focus();
                }),
                onRemoteDesktopSizeChange: (rw, rh) => Dispatcher.UIThread.Post(() =>
                {
                    if (rw > 64 && rh > 64)
                    {
                        _remoteDesktopWidth = rw;
                        _remoteDesktopHeight = rh;
                        LayoutAxHostViewport();
                        var (_, _, scale) = GetEffectiveTargetDimensions();
                        var prefix = _isContainerFullScreen ? "Full Screen" : (_loginCompleted ? "Active" : "Connected");
                        _onStatus($"{prefix} · {rw}×{rh} ({scale}%)");
                    }
                })
            );

            cp.Advise(_eventSink, out _eventCookie);
            _eventConnectionPoint = cp;
        }
        catch
        {
            // Non-fatal if event connection point fails
        }
    }

    private void HandleDisconnected(int discReason)
    {
        var extCode = 0;
        if (_ocx is not null)
        {
            var extObj = GetComProperty(_ocx, "ExtendedDisconnectReason");
            if (extObj is not null) extCode = Convert.ToInt32(extObj);
        }

        // Hide white ActiveX canvas immediately so user sees clean dark diagnostic overlay instead of bright white screen!
        if (_axHost is not null && !_axHost.IsDisposed)
        {
            _axHost.Visible = false;
        }

        var hadSession = _hadActiveSession;
        _hadActiveSession = false;

        // If Hyper-V Enhanced Session (2179 + EnhancedMode=1) is rejected before session start (0x904 / 2308) —
        // e.g. Linux VM (Ubuntu / Debian / Rocky / CKA), GRUB menu, or Windows OOBE —
        // automatically fall back to Hyper-V Basic Console mode without showing an error!
        if (!hadSession && !_isReconnecting && !_disposed && !_triedBasicFallback &&
            _node.Transport == TransportKind.HyperVConsole && UseEnhancedMode && discReason == 2308)
        {
            _triedBasicFallback = true;
            UseEnhancedMode = false;
            EnhancedModeChanged?.Invoke(false);
            _onStatus(LocalizationService.T("Rdp.StatusBasicFallback"));
            Reconnect();
            return;
        }

        // If silent Windows Credential Manager login failed (expired/rejected password), automatically retry once with prompt!
        if (!hadSession && !_isReconnecting && !_disposed && !_forcePromptRetry &&
            string.IsNullOrEmpty(_decryptedSecret) && discReason is 2055 or 2825)
        {
            _forcePromptRetry = true;
            Reconnect();
            return;
        }

        if (hadSession && !_isReconnecting && !_disposed)
        {
            if (discReason is 1 or 2 or 3)
            {
                ExitedCleanly?.Invoke();
                return;
            }

            // When a Hyper-V guest OS executes 'Shut down', vmms closes port 2179 right as the VM transitions to Off/Saved
            // (often emitting 0x904 / 2308 or 0x204 / 516 after TermService stops). Probe whether the VM actually powered down!
            if (_node.Transport == TransportKind.HyperVConsole)
            {
                _ = CheckIfHyperVVmPoweredOffAsync(discReason, extCode);
                return;
            }
        }

        var detail = ExplainDisconnectReason(discReason, extCode);
        SetDarkOverlay(detail);
        _onStatus($"Disconnected (0x{discReason:X}) · {detail}");
        if (discReason is not (0 or 1 or 2 or 3))
        {
            ReportRdpDisconnectDiagnostic(discReason, extCode, detail);
        }
    }

    private void ReportRdpDisconnectDiagnostic(int discReason, int extCode, string explanation)
    {
        var now = DateTimeOffset.Now;
        var modeText = _node.Transport == TransportKind.HyperVConsole
            ? (UseEnhancedMode ? "Hyper-V Enhanced (VMBus 2179)" : "Hyper-V Basic Console (2179)")
            : "Direct RDP";
        var endpoint = $"{modeText} · {_node.Host}:{_node.Port}";
        var fullLog =
            $"[{now:yyyy-MM-dd HH:mm:ss.fff zzz}] {LocalizationService.T("Rdp.DiagDisconnectHeader")}\n" +
            $"Target    : {_node.Name} ({endpoint})\n" +
            $"Mode      : {modeText}\n" +
            $"Reason    : 0x{discReason:X} ({discReason}), Extended: 0x{extCode:X} ({extCode})\n" +
            $"Summary   : {SecurityValidator.RedactSensitiveText(explanation)}";
        ErrorDiagnosticReported?.Invoke(new SessionErrorDiagnostic(
            now,
            LocalizationService.T("Rdp.DiagDisconnectTitle"),
            endpoint,
            LocalizationService.Tf("Rdp.DiagDisconnectedFmt", discReason),
            fullLog));
    }

    public Func<Task<bool>>? IsHyperVVmCurrentlyOffCallback { get; set; }

    private async Task CheckIfHyperVVmPoweredOffAsync(int discReason, int extCode)
    {
        await Task.Delay(450);
        if (_disposed) return;

        if (IsHyperVVmCurrentlyOffCallback is not null && await IsHyperVVmCurrentlyOffCallback())
        {
            Dispatcher.UIThread.Post(() => ExitedCleanly?.Invoke());
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            var detail = ExplainDisconnectReason(discReason, extCode);
            SetDarkOverlay(detail);
            _onStatus($"Disconnected (0x{discReason:X}) · {detail}");
        });
    }

    private string ExplainDisconnectReason(int reason, int ext)
    {
        return reason switch
        {
            1 or 2 or 3 => LocalizationService.T("Rdp.ReasonCleanExit"),
            2308 => // 0x904!
                _node.Transport == TransportKind.HyperVConsole
                    ? LocalizationService.T("Rdp.ReasonHvDenied")
                    : LocalizationService.Tf("Rdp.ReasonSocketFailFmt", ext),
            2055 or 2825 => LocalizationService.T("Rdp.ReasonAuthCanceled"),
            3848 => LocalizationService.T("Rdp.ReasonCredSsp"),
            _ => LocalizationService.Tf("Rdp.ReasonGenericFmt", reason, ext)
        };
    }

    private void SetDarkOverlay(string message)
    {
        if (_darkStatusOverlay is not null && !_darkStatusOverlay.IsDisposed)
        {
            _darkStatusOverlay.Text = message;
            _darkStatusOverlay.Visible = true;
            _darkStatusOverlay.BringToFront();
        }
    }

    private void ConnectInternal()
    {
        if (_disposed || _ocx is null) return;

        try
        {
            var p = RdpConnectionParameterBuilder.Build(_node, UseEnhancedMode);
            var (pixelW, pixelH, _) = GetEffectiveTargetDimensions();
            var isHyperVBasicConsole = _node.Transport == TransportKind.HyperVConsole && !UseEnhancedMode;

            SetComProperty(_ocx, "Server", p.Server);
            if (!string.IsNullOrWhiteSpace(_node.Username))
            {
                var (domain, user) = SplitDomainAndUser(_node.Username);
                SetComProperty(_ocx, "UserName", user);
                if (!string.IsNullOrEmpty(domain))
                {
                    SetComProperty(_ocx, "Domain", domain);
                }
            }

            if (!isHyperVBasicConsole)
            {
                _remoteDesktopWidth = pixelW;
                _remoteDesktopHeight = pixelH;
                SetComProperty(_ocx, "DesktopWidth", pixelW);
                SetComProperty(_ocx, "DesktopHeight", pixelH);
            }
            else
            {
                // Hyper-V Basic Console negotiates the guest VM's synthetic VMBus video mode (default 1024x768 until OnRemoteDesktopSizeChange fires)
                _remoteDesktopWidth = 1024;
                _remoteDesktopHeight = 768;
            }

            SetComProperty(_ocx, "ColorDepth", 32);
            SetComProperty(_ocx, "FullScreenTitle", $"{_node.Name} — {AppBranding.DisplayName}");
            LayoutAxHostViewport();

            // Configure non-scriptable IUnknown security, dynamic devices, & DisableConnectionBar flags directly on vtable!
            // Respect Windows Credential Manager ("내 자격 증명 기억") when saved credentials already exist!
            var hasSavedWinCred = HasSavedWindowsRdpCredential(p.Server, p.Port, _node.Runtime?.ResourceId);
            var promptInteractive = string.IsNullOrEmpty(_decryptedSecret) && (!hasSavedWinCred || _forcePromptRetry);
            _lastConnectUsedSilentAuth = !promptInteractive;
            ConfigureNonScriptableFlags(
                _ocx,
                parentHwnd: TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? _parentWindowHwnd,
                promptForCredentials: promptInteractive,
                negotiateSecurityLayer: p.NegotiateSecurityLayer,
                redirectDynamicDrives: p.RedirectDrives,
                redirectDynamicDevices: p.RedirectDevices);

            // Apply base ConnectionBar suppression on AdvancedSettings2 AND newest AdvancedSettings9/8/7
            var adv2 = GetComProperty(_ocx, "AdvancedSettings2");
            if (adv2 is not null)
            {
                SetComProperty(adv2, "SmartSizing", true);
                SetComProperty(adv2, "allowBackgroundInput", 1);
                SetComProperty(adv2, "EnableMouse", 1);
                SetComProperty(adv2, "ContainerHandledFullScreen", 1);
                SetComProperty(adv2, "DisplayConnectionBar", false);
                SetComProperty(adv2, "PinConnectionBar", false);
            }

            var adv5 = GetComProperty(_ocx, "AdvancedSettings5");
            if (adv5 is not null)
            {
                SetComProperty(adv5, "ConnectionBarShowMinimizeButton", false);
                SetComProperty(adv5, "ConnectionBarShowRestoreButton", false);
                SetComProperty(adv5, "ConnectionBarShowPinButton", false);
            }

            var adv = GetComProperty(_ocx, "AdvancedSettings9")
                      ?? GetComProperty(_ocx, "AdvancedSettings8")
                      ?? GetComProperty(_ocx, "AdvancedSettings7");

            if (adv is not null)
            {
                SetComProperty(adv, "RDPPort", p.Port);
                SetComProperty(adv, "EnableCredSspSupport", true);
                SetComProperty(adv, "SmartSizing", true);
                SetComProperty(adv, "ContainerHandledFullScreen", 1);
                SetComProperty(adv, "DisplayConnectionBar", false);
                SetComProperty(adv, "PinConnectionBar", false);
                SetComProperty(adv, "ConnectionBarShowMinimizeButton", false);
                SetComProperty(adv, "ConnectionBarShowRestoreButton", false);
                SetComProperty(adv, "ConnectionBarShowPinButton", false);
                SetComProperty(adv, "NegotiateSecurityLayer", p.NegotiateSecurityLayer);
                SetComProperty(adv, "AuthenticationLevel", p.AuthenticationLevel);

                SetComProperty(adv, "RedirectClipboard", p.RedirectClipboard);
                SetComProperty(adv, "RedirectDrives", p.RedirectDrives);
                SetComProperty(adv, "RedirectPrinters", p.RedirectPrinters);
                SetComProperty(adv, "RedirectSmartCards", p.RedirectSmartCards);
                SetComProperty(adv, "RedirectPorts", p.RedirectComPorts);
                SetComProperty(adv, "RedirectDevices", p.RedirectDevices);
                SetComProperty(adv, "AudioCaptureRedirectionMode", p.AudioCaptureRedirectionMode);
                SetComProperty(adv, "allowBackgroundInput", 1);
                SetComProperty(adv, "EnableMouse", 1);
                SetComProperty(adv, "GrabFocusOnConnect", true);
                SetComProperty(adv, "RelativeMouseMode", false);

                if (!string.IsNullOrEmpty(p.PreconnectionBlob))
                {
                    SetComProperty(adv, "PCB", p.PreconnectionBlob);
                }

                if (!string.IsNullOrEmpty(_decryptedSecret))
                {
                    SetComProperty(adv, "ClearTextPassword", _decryptedSecret);
                }
            }

            var secured = GetComProperty(_ocx, "SecuredSettings3") ?? GetComProperty(_ocx, "SecuredSettings2");
            if (secured is not null)
            {
                SetComProperty(secured, "AudioRedirectionMode", p.AudioRedirectionMode);
                // 1 = forward Win / Alt+Tab to remote whenever RDP control has focus (works cleanly without _ocx.FullScreen = true!)
                SetComProperty(secured, "KeyboardHookMode", _remoteKeyboardShortcutsEnabled ? 1 : 0);
            }

            SetDarkOverlay(LocalizationService.T("Rdp.OverlayConnecting"));
            InvokeComMethod(_ocx, "Connect");
        }
        catch (Exception ex)
        {
            var safe = SecurityValidator.RedactSensitiveText(ex.Message);
            SetDarkOverlay(LocalizationService.Tf("Rdp.OverlayStartErrFmt", safe));
            _onStatus($"RDP failed: {safe}");
        }
    }

    private void ApplyLiveKeyboardHookMode()
    {
        if (_disposed || _ocx is null) return;
        try
        {
            var secured = GetComProperty(_ocx, "SecuredSettings3") ?? GetComProperty(_ocx, "SecuredSettings2");
            if (secured is not null)
            {
                SetComProperty(secured, "KeyboardHookMode", _remoteKeyboardShortcutsEnabled ? 1 : 0);
            }
        }
        catch
        {
            // Some mstscax states lock KeyboardHookMode while connected; applied on next connect if ignored
        }
    }

    private static unsafe void ConfigureNonScriptableFlags(
        object ocx,
        IntPtr parentHwnd,
        bool promptForCredentials,
        bool negotiateSecurityLayer,
        bool redirectDynamicDrives,
        bool redirectDynamicDevices)
    {
        var pUnk = Marshal.GetIUnknownForObject(ocx);
        try
        {
            if (parentHwnd != IntPtr.Zero &&
                Marshal.QueryInterface(pUnk, in IID_NonScriptable2, out var pNs2) == 0 &&
                pNs2 != IntPtr.Zero)
            {
                try
                {
                    var vtbl = *(IntPtr**)pNs2;
                    var putParent = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtbl[Offset_PutUIParentWindowHandle / IntPtr.Size];
                    _ = putParent(pNs2, parentHwnd);
                }
                finally
                {
                    Marshal.Release(pNs2);
                }
            }

            if (Marshal.QueryInterface(pUnk, in IID_NonScriptable3, out var pNs3) == 0 && pNs3 != IntPtr.Zero)
            {
                try
                {
                    SetVtableVariantBool(pNs3, Offset_PutShowRedirWarning, false);
                    SetVtableVariantBool(pNs3, Offset_PutPromptForCredentials, promptForCredentials);
                    SetVtableVariantBool(pNs3, Offset_PutNegotiateSecurityLayer, negotiateSecurityLayer);
                    SetVtableVariantBool(pNs3, Offset_PutEnableCredSspSupport, true);
                    SetVtableVariantBool(pNs3, Offset_PutRedirectDynamicDrives, redirectDynamicDrives);
                    SetVtableVariantBool(pNs3, Offset_PutRedirectDynamicDevices, redirectDynamicDevices);
                }
                finally
                {
                    Marshal.Release(pNs3);
                }
            }

            if (Marshal.QueryInterface(pUnk, in IID_NonScriptable5, out var pNs5) == 0 && pNs5 != IntPtr.Zero)
            {
                try
                {
                    // Guaranteed non-scriptable suppression of Windows' native blue "localhost" connection bar!
                    SetVtableVariantBool(pNs5, Offset_PutDisableConnectionBar, true);
                    SetVtableVariantBool(pNs5, Offset_PutAllowPromptingForCredentials, true);
                }
                finally
                {
                    Marshal.Release(pNs5);
                }
            }
        }
        finally
        {
            Marshal.Release(pUnk);
        }
    }

    private static unsafe void SetVtableVariantBool(IntPtr pInterface, int byteOffset, bool value)
    {
        var vtbl = *(IntPtr**)pInterface;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, short, int>)vtbl[byteOffset / IntPtr.Size];
        _ = fn(pInterface, value ? (short)-1 : (short)0);
    }

    private void SyncTrackedRemoteDesktopSizeFromOcx()
    {
        if (_ocx is null) return;
        try
        {
            var dwObj = GetComProperty(_ocx, "DesktopWidth");
            var dhObj = GetComProperty(_ocx, "DesktopHeight");
            if (dwObj is not null && dhObj is not null)
            {
                var dw = Convert.ToInt32(dwObj);
                var dh = Convert.ToInt32(dhObj);
                if (dw > 64 && dh > 64)
                {
                    _remoteDesktopWidth = dw;
                    _remoteDesktopHeight = dh;
                }
            }
        }
        catch
        {
            // Keep last known dimensions
        }
    }

    /// <summary>
    /// Centers _axHost with exact aspect-ratio letterboxing whenever the remote framebuffer aspect ratio differs from the container
    /// (e.g. Basic Console 1024x768, Windows Login screen before DisplayControl channel opens, or Auto-Fit disabled),
    /// completely preventing SmartSizing from horizontally squishing/stretching the guest display!
    /// </summary>
    private void LayoutAxHostViewport()
    {
        if (_hostContainer is null || _hostContainer.IsDisposed || _axHost is null || _axHost.IsDisposed) return;

        var topHwnd = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? _parentWindowHwnd;
        _hostContainer.RefreshCornerRegions(topHwnd);

        var cw = _hostContainer.ClientSize.Width;
        var ch = _hostContainer.ClientSize.Height;
        if (cw <= 4 || ch <= 4) return;

        var (boxX, boxY, boxW, boxH) = ComputeViewportBounds(
            cw,
            ch,
            _remoteDesktopWidth,
            _remoteDesktopHeight,
            _preserveAspectRatio);

        var boundsChanged = _axHost.Left != boxX || _axHost.Top != boxY || _axHost.Width != boxW || _axHost.Height != boxH;
        if (boundsChanged)
        {
            _axHost.SetBounds(boxX, boxY, boxW, boxH);
        }

        if (_axHost.IsHandleCreated && GetClientRect(_axHost.Handle, out var axRc))
        {
            var aw = axRc.Right - axRc.Left;
            var ah = axRc.Bottom - axRc.Top;
            if (aw != boxW || ah != boxH || boundsChanged)
            {
                _ = SetWindowPos(_axHost.Handle, IntPtr.Zero, boxX, boxY, boxW, boxH, SWP_NOZORDER | SWP_NOACTIVATE);
                _axHost.PerformLayout();
            }
        }
    }

    public static (int X, int Y, int Width, int Height) ComputeViewportBounds(
        int containerWidth,
        int containerHeight,
        int remoteWidth,
        int remoteHeight,
        bool preserveAspectRatio)
    {
        if (!preserveAspectRatio || containerWidth <= 0 || containerHeight <= 0 || remoteWidth <= 0 || remoteHeight <= 0)
        {
            return (0, 0, Math.Max(1, containerWidth), Math.Max(1, containerHeight));
        }

        var containerRatio = (double)containerWidth / containerHeight;
        var remoteRatio = (double)remoteWidth / remoteHeight;

        // Within 1.8% aspect tolerance (e.g. rounding to even pixel multiples): fill 100% edge-to-edge!
        if (Math.Abs(containerRatio - remoteRatio) <= 0.018)
        {
            return (0, 0, containerWidth, containerHeight);
        }

        var uniformScale = Math.Min((double)containerWidth / remoteWidth, (double)containerHeight / remoteHeight);
        var fitW = Math.Clamp((int)Math.Round(remoteWidth * uniformScale), 1, containerWidth);
        var fitH = Math.Clamp((int)Math.Round(remoteHeight * uniformScale), 1, containerHeight);
        var offsetX = (containerWidth - fitW) / 2;
        var offsetY = (containerHeight - fitH) / 2;
        return (offsetX, offsetY, fitW, fitH);
    }

    /// <summary>
    /// Determines whether a pre-login Windows session (sitting on LogonUI.exe where DisplayControl DVC is unavailable)
    /// can safely re-negotiate crisp native DesktopWidth/DesktopHeight without triggering any interactive credential prompt.
    /// </summary>
    public static bool ShouldRenegotiatePreLoginDisplay(
        bool hadActiveSession,
        bool loginCompleted,
        bool isReconnecting,
        bool isBasicConsole,
        bool usedSilentAuth,
        int currentRemoteWidth,
        int currentRemoteHeight,
        int targetWidth,
        int targetHeight)
    {
        if (!hadActiveSession || loginCompleted || isReconnecting || isBasicConsole || !usedSilentAuth)
        {
            return false;
        }

        if (targetWidth < 320 || targetHeight < 240)
        {
            return false;
        }

        return Math.Abs(targetWidth - currentRemoteWidth) >= 48 ||
               Math.Abs(targetHeight - currentRemoteHeight) >= 48;
    }

    private void ScheduleDynamicDisplayUpdate()
    {
        if (_disposed || _ocx is null) return;
        _resizeDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _resizeDebounce.Stop();
        _resizeDebounce.Tick -= OnResizeDebounceTick;
        _resizeDebounce.Tick += OnResizeDebounceTick;
        _resizeDebounce.Start();
    }

    private void OnResizeDebounceTick(object? sender, EventArgs e)
    {
        _resizeDebounce?.Stop();
        SyncDisplayForCurrentMode();
    }

    private void SchedulePreLoginDisplayRenegotiation(int targetW, int targetH, uint scalePct)
    {
        var isBasic = _node.Transport == TransportKind.HyperVConsole && !UseEnhancedMode;
        if (!ShouldRenegotiatePreLoginDisplay(
                _hadActiveSession,
                _loginCompleted,
                _isReconnecting,
                isBasic,
                _lastConnectUsedSilentAuth,
                _remoteDesktopWidth,
                _remoteDesktopHeight,
                targetW,
                targetH))
        {
            if (_hadActiveSession && !_loginCompleted)
            {
                _onStatus(LocalizationService.Tf("Rdp.StatusAspectFitFmt", _remoteDesktopWidth, _remoteDesktopHeight, scalePct));
            }
            return;
        }

        _preLoginResizeTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
        _preLoginResizeTimer.Stop();
        _preLoginResizeTimer.Tick -= OnPreLoginResizeTick;
        _preLoginResizeTimer.Tick += OnPreLoginResizeTick;
        _preLoginResizeTimer.Start();
    }

    private void OnPreLoginResizeTick(object? sender, EventArgs e)
    {
        _preLoginResizeTimer?.Stop();
        if (_disposed || _ocx is null) return;

        var (targetW, targetH, _) = GetEffectiveTargetDimensions();
        var isBasic = _node.Transport == TransportKind.HyperVConsole && !UseEnhancedMode;
        if (!ShouldRenegotiatePreLoginDisplay(
                _hadActiveSession,
                _loginCompleted,
                _isReconnecting,
                isBasic,
                _lastConnectUsedSilentAuth,
                _remoteDesktopWidth,
                _remoteDesktopHeight,
                targetW,
                targetH))
        {
            return;
        }

        if ((DateTime.UtcNow - _lastPreLoginReconnectUtc) < TimeSpan.FromMilliseconds(950))
        {
            return;
        }

        _lastPreLoginReconnectUtc = DateTime.UtcNow;
        Reconnect();
    }

    private void ScheduleMultiStageDisplaySync()
    {
        var gen = ++_displaySyncGeneration;
        _ = Task.Run(async () =>
        {
            int[] delays = [160, 580, 1250];
            foreach (var ms in delays)
            {
                await Task.Delay(ms);
                if (_disposed || gen != _displaySyncGeneration) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_disposed && gen == _displaySyncGeneration && AutoSyncDisplaySettings)
                    {
                        SyncDisplayForCurrentMode();
                    }
                });
            }
        });
    }

    private void SyncDisplayForCurrentMode()
    {
        if (_isContainerFullScreen)
        {
            SyncToPhysicalMonitorDisplay();
        }
        else
        {
            ApplyDynamicDisplayUpdateNow();
        }
    }

    private void SyncToPhysicalMonitorDisplay()
    {
        if (_disposed || _ocx is null) return;
        LayoutAxHostViewport();
        if (_node.Transport == TransportKind.HyperVConsole && !UseEnhancedMode) return;

        var (monW, monH, scalePct) = GetPhysicalMonitorDimensions();
        try
        {
            var connectedObj = GetComProperty(_ocx, "Connected");
            var connectedState = connectedObj is not null ? Convert.ToInt32(connectedObj) : 0;
            if (connectedState != 1) return;

            _ocx.GetType().InvokeMember(
                "UpdateSessionDisplaySettings",
                BindingFlags.InvokeMethod,
                null,
                _ocx,
                [(uint)monW, (uint)monH, (uint)monW, (uint)monH, 0u, scalePct, 100u]);

            _preLoginResizeTimer?.Stop();
            _remoteDesktopWidth = monW;
            _remoteDesktopHeight = monH;
            LayoutAxHostViewport();
            _axHost?.Invalidate(true);
            _onStatus($"Full Screen · {monW}×{monH} ({scalePct}%)");
        }
        catch
        {
            // When sitting on Windows LogonUI.exe before login, DisplayControl DVC is unavailable:
            // keep aspect-accurate viewport immediately AND silently re-negotiate crisp resolution when safe!
            LayoutAxHostViewport();
            SchedulePreLoginDisplayRenegotiation(monW, monH, scalePct);
        }
    }

    private void ApplyDynamicDisplayUpdateNow()
    {
        if (_disposed || _ocx is null) return;
        LayoutAxHostViewport();
        if (_node.Transport == TransportKind.HyperVConsole && !UseEnhancedMode) return;

        var (w, h, scalePct) = GetCurrentPixelDimensions();
        try
        {
            var connectedObj = GetComProperty(_ocx, "Connected");
            var connectedState = connectedObj is not null ? Convert.ToInt32(connectedObj) : 0;
            if (connectedState != 1) return;

            _ocx.GetType().InvokeMember(
                "UpdateSessionDisplaySettings",
                BindingFlags.InvokeMethod,
                null,
                _ocx,
                [(uint)w, (uint)h, (uint)w, (uint)h, 0u, scalePct, 100u]);

            _preLoginResizeTimer?.Stop();
            _remoteDesktopWidth = w;
            _remoteDesktopHeight = h;
            LayoutAxHostViewport();
            _axHost?.Invalidate(true);
            _onStatus($"Active · {w}×{h} ({scalePct}%)");
        }
        catch
        {
            LayoutAxHostViewport();
            SchedulePreLoginDisplayRenegotiation(w, h, scalePct);
        }
    }

    private (int Width, int Height, uint ScalePercent) GetEffectiveTargetDimensions() =>
        _isContainerFullScreen ? GetPhysicalMonitorDimensions() : GetCurrentPixelDimensions();

    private (int Width, int Height, uint ScalePercent) GetPhysicalMonitorDimensions()
    {
        var screen = _hostContainer is not null && !_hostContainer.IsDisposed
            ? System.Windows.Forms.Screen.FromControl(_hostContainer)
            : System.Windows.Forms.Screen.PrimaryScreen;

        var rawW = screen?.Bounds.Width ?? 1920;
        var rawH = screen?.Bounds.Height ?? 1080;
        var monW = Math.Clamp((rawW / 2) * 2, 640, 7680);
        var monH = Math.Clamp((rawH / 2) * 2, 480, 4320);

        uint scalePct;
        if (_hostContainer is { IsHandleCreated: true })
        {
            var dpi = GetDpiForWindow(_hostContainer.Handle);
            scalePct = dpi >= 96 ? (uint)Math.Clamp((int)Math.Round(dpi * 100.0 / 96.0), 100, 300) : 100u;
        }
        else
        {
            var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
            scalePct = (uint)Math.Clamp((int)Math.Round(scale * 100.0), 100, 300);
        }

        return (monW, monH, scalePct);
    }

    private (int Width, int Height, uint ScalePercent) GetCurrentPixelDimensions()
    {
        if (_hostContainer is { IsHandleCreated: true, IsDisposed: false } hc &&
            hc.ClientSize.Width > 100 && hc.ClientSize.Height > 100)
        {
            var dpi = GetDpiForWindow(hc.Handle);
            var dpiPct = dpi >= 96 ? (uint)Math.Clamp((int)Math.Round(dpi * 100.0 / 96.0), 100, 300) : 100u;
            var hw = Math.Clamp((hc.ClientSize.Width / 2) * 2, 640, 7680);
            var hh = Math.Clamp((hc.ClientSize.Height / 2) * 2, 480, 4320);
            return (hw, hh, dpiPct);
        }

        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var rawW = Bounds.Width > 100 ? Bounds.Width * scale : 1280;
        var rawH = Bounds.Height > 100 ? Bounds.Height * scale : 800;

        var w = Math.Clamp(((int)Math.Round(rawW) / 2) * 2, 640, 7680);
        var h = Math.Clamp(((int)Math.Round(rawH) / 2) * 2, 480, 4320);
        var scalePct = (uint)Math.Clamp((int)Math.Round(scale * 100.0), 100, 300);
        return (w, h, scalePct);
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        Dispose();
        base.DestroyNativeControlCore(control);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _resizeDebounce?.Stop();
        _preLoginResizeTimer?.Stop();
        _isReconnecting = true; try { TearDownActiveOcx(); } finally { _isReconnecting = false; }

        if (_hostContainer is not null)
        {
            try { _hostContainer.Dispose(); } catch { /* ignore */ }
            _hostContainer = null;
        }
    }

    private void TearDownActiveOcx()
    {
        if (_eventConnectionPoint is not null && _eventCookie != 0)
        {
            try { _eventConnectionPoint.Unadvise(_eventCookie); } catch { /* ignore */ }
            _eventConnectionPoint = null;
            _eventCookie = 0;
            _eventSink = null;
        }

        if (_ocx is not null)
        {
            try
            {
                var connected = GetComProperty(_ocx, "Connected");
                if (connected is not null && Convert.ToInt32(connected) != 0)
                {
                    InvokeComMethod(_ocx, "Disconnect");
                }
            }
            catch { /* ignore */ }
            _ocx = null;
        }

        if (_axHost is not null)
        {
            try
            {
                _hostContainer?.Controls.Remove(_axHost);
                _axHost.Dispose();
            }
            catch { /* ignore */ }
            _axHost = null;
        }
    }

    private static object? GetComProperty(object target, string propName)
    {
        try
        {
            return target.GetType().InvokeMember(propName, BindingFlags.GetProperty, null, target, null);
        }
        catch
        {
            return null;
        }
    }

    private static void SetComProperty(object target, string propName, object? value)
    {
        try
        {
            target.GetType().InvokeMember(propName, BindingFlags.SetProperty, null, target, [value]);
        }
        catch
        {
            // Ignore unsupported property on older ActiveX versions
        }
    }

    private static void InvokeComMethod(object target, string methodName)
    {
        target.GetType().InvokeMember(methodName, BindingFlags.InvokeMethod, null, target, null);
    }

    /// <summary>
    /// Splits 'DOMAIN\user' / '.\user' into RDP Domain + UserName. Microsoft accounts ('MicrosoftAccount\x@y') and UPNs ('user@corp') stay intact.
    /// </summary>
    public static (string? Domain, string User) SplitDomainAndUser(string raw)
    {
        var trimmed = raw.Trim();
        var slash = trimmed.IndexOf('\\');
        if (slash <= 0 || slash == trimmed.Length - 1 ||
            trimmed.StartsWith("MicrosoftAccount\\", StringComparison.OrdinalIgnoreCase))
        {
            return (null, trimmed);
        }

        return (trimmed[..slash], trimmed[(slash + 1)..]);
    }

    private void ScheduleAutoLogonWatchdog()
    {
        // Only meaningful when VDesk actually supplied Vault credentials over a full RDP / Hyper-V Enhanced session.
        if (string.IsNullOrEmpty(_decryptedSecret) || string.IsNullOrWhiteSpace(_node.Username)) return;
        if (_node.Transport == TransportKind.HyperVConsole && !UseEnhancedMode) return;

        var generation = ++_logonWatchdogGeneration;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(9));
            if (_disposed || _loginCompleted || generation != _logonWatchdogGeneration) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || _loginCompleted || generation != _logonWatchdogGeneration) return;
                _onStatus(_node.Transport == TransportKind.HyperVConsole
                    ? LocalizationService.T("Vault.ConsoleNoAutoLogon")
                    : LocalizationService.T("Rdp.WatchdogDirectHint"));
            });
        });
    }

    /// <summary>
    /// Streams live JPEG frames and injects touch/mouse/keyboard events into mstscax's child IHWindowClass HWND
    /// so Tailscale mobile/web browsers can view &amp; control Windows VMs and RDP hosts with zero host cursor interference.
    /// </summary>
    private sealed class RdpRemoteScreenBridge(RdpNativeSessionView owner) : IRemoteScreenBridge
    {
        private delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct WinRect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct WinPoint { public int X, Y; }

        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out WinRect lpRect);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref WinPoint lpPoint);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, char[] lpClassName, int nMaxCount);

        [DllImport("user32.dll", EntryPoint = "PostMessageW")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private const uint PW_RENDERFULLCONTENT = 0x00000002;
        private const uint WM_ACTIVATE = 0x0006;
        private const uint WM_SETFOCUS = 0x0007;
        private const uint WM_MOUSEMOVE = 0x0200;
        private const uint WM_LBUTTONDOWN = 0x0201;
        private const uint WM_LBUTTONUP = 0x0202;
        private const uint WM_RBUTTONDOWN = 0x0204;
        private const uint WM_RBUTTONUP = 0x0205;
        private const uint WM_MOUSEWHEEL = 0x020A;
        private const uint WM_CHAR = 0x0102;
        private const int MK_LBUTTON = 0x0001;
        private const int MK_RBUTTON = 0x0002;

        private static readonly System.Drawing.Imaging.ImageCodecInfo? JpegCodec =
            System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
                .FirstOrDefault(c => string.Equals(c.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase));

        private IntPtr _cachedInputHwnd;
        private IntPtr _primedInputHwnd;
        private bool _leftButtonHeld;

        public async Task<byte[]?> CaptureJpegFrameAsync(int maxWidth, int jpegQuality, CancellationToken ct)
        {
            if (owner._disposed) return null;

            System.Drawing.Bitmap? rawBmp = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (owner._disposed) return null;
                System.Windows.Forms.Control? srcCtrl = owner._axHost is { Visible: true, IsDisposed: false, IsHandleCreated: true } ax
                    ? ax
                    : owner._hostContainer is { IsDisposed: false, IsHandleCreated: true } hc ? hc : null;

                if (srcCtrl is null) return null;
                var w = srcCtrl.ClientSize.Width;
                var h = srcCtrl.ClientSize.Height;
                if (w < 32 || h < 32) return null;

                var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    var hdc = g.GetHdc();
                    try
                    {
                        _ = PrintWindow(srcCtrl.Handle, hdc, PW_RENDERFULLCONTENT);
                    }
                    finally
                    {
                        g.ReleaseHdc(hdc);
                    }
                }
                return bmp;
            });

            if (rawBmp is null) return null;

            return await Task.Run(() =>
            {
                using (rawBmp)
                {
                    ct.ThrowIfCancellationRequested();
                    var capW = Math.Clamp(maxWidth, 320, 1920);
                    System.Drawing.Bitmap target = rawBmp;
                    System.Drawing.Bitmap? scaled = null;

                    try
                    {
                        if (rawBmp.Width > capW)
                        {
                            var ratio = (double)capW / rawBmp.Width;
                            var newH = Math.Max(180, (int)Math.Round(rawBmp.Height * ratio));
                            scaled = new System.Drawing.Bitmap(capW, newH, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                            using var sg = System.Drawing.Graphics.FromImage(scaled);
                            sg.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                            sg.DrawImage(rawBmp, 0, 0, capW, newH);
                            target = scaled;
                        }

                        using var ms = new MemoryStream(48 * 1024);
                        if (JpegCodec is not null)
                        {
                            using var ep = new System.Drawing.Imaging.EncoderParameters(1);
                            ep.Param[0] = new System.Drawing.Imaging.EncoderParameter(
                                System.Drawing.Imaging.Encoder.Quality,
                                (long)Math.Clamp(jpegQuality, 30, 92));
                            target.Save(ms, JpegCodec, ep);
                        }
                        else
                        {
                            target.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
                        }
                        return ms.ToArray();
                    }
                    finally
                    {
                        scaled?.Dispose();
                    }
                }
            }, ct);
        }

        public void SendPointerEvent(string action, double normX, double normY, int button, int wheelDelta)
        {
            if (owner._disposed) return;
            Dispatcher.UIThread.Post(async () =>
            {
                var hwnd = ResolveInputHwnd();
                if (hwnd == IntPtr.Zero || !GetClientRect(hwnd, out var rc)) return;
                EnsureInputWindowPrimed(hwnd);

                var w = Math.Max(1, rc.Right - rc.Left);
                var h = Math.Max(1, rc.Bottom - rc.Top);
                var x = Math.Clamp((int)Math.Round(Math.Clamp(normX, 0.0, 1.0) * (w - 1)), 0, w - 1);
                var y = Math.Clamp((int)Math.Round(Math.Clamp(normY, 0.0, 1.0) * (h - 1)), 0, h - 1);
                var lParam = MakeLParam(x, y);

                switch (action)
                {
                    case "move":
                        _ = PostMessage(hwnd, WM_MOUSEMOVE, new IntPtr(_leftButtonHeld ? MK_LBUTTON : 0), lParam);
                        break;
                    case "down":
                        _ = SendMessage(hwnd, WM_MOUSEMOVE, IntPtr.Zero, lParam);
                        if (button == 2)
                        {
                            _ = PostMessage(hwnd, WM_RBUTTONDOWN, new IntPtr(MK_RBUTTON), lParam);
                        }
                        else
                        {
                            _leftButtonHeld = true;
                            _ = PostMessage(hwnd, WM_LBUTTONDOWN, new IntPtr(MK_LBUTTON), lParam);
                        }
                        break;
                    case "up":
                        if (button == 2)
                        {
                            _ = PostMessage(hwnd, WM_RBUTTONUP, IntPtr.Zero, lParam);
                        }
                        else
                        {
                            _leftButtonHeld = false;
                            _ = PostMessage(hwnd, WM_LBUTTONUP, IntPtr.Zero, lParam);
                        }
                        break;
                    case "click":
                        _ = SendMessage(hwnd, WM_MOUSEMOVE, IntPtr.Zero, lParam);
                        if (button == 2)
                        {
                            _ = PostMessage(hwnd, WM_RBUTTONDOWN, new IntPtr(MK_RBUTTON), lParam);
                            await Task.Delay(22);
                            if (IsWindow(hwnd)) _ = PostMessage(hwnd, WM_RBUTTONUP, IntPtr.Zero, lParam);
                        }
                        else
                        {
                            _ = PostMessage(hwnd, WM_LBUTTONDOWN, new IntPtr(MK_LBUTTON), lParam);
                            await Task.Delay(22);
                            if (IsWindow(hwnd)) _ = PostMessage(hwnd, WM_LBUTTONUP, IntPtr.Zero, lParam);
                        }
                        break;
                    case "dblclick":
                        _ = SendMessage(hwnd, WM_MOUSEMOVE, IntPtr.Zero, lParam);
                        _ = PostMessage(hwnd, WM_LBUTTONDOWN, new IntPtr(MK_LBUTTON), lParam);
                        await Task.Delay(18);
                        if (IsWindow(hwnd)) _ = PostMessage(hwnd, WM_LBUTTONUP, IntPtr.Zero, lParam);
                        await Task.Delay(45);
                        if (IsWindow(hwnd))
                        {
                            _ = PostMessage(hwnd, WM_LBUTTONDOWN, new IntPtr(MK_LBUTTON), lParam);
                            await Task.Delay(18);
                            if (IsWindow(hwnd)) _ = PostMessage(hwnd, WM_LBUTTONUP, IntPtr.Zero, lParam);
                        }
                        break;
                    case "wheel":
                        var pt = new WinPoint { X = x, Y = y };
                        _ = ClientToScreen(hwnd, ref pt);
                        var wheelWParam = new IntPtr((Math.Clamp(wheelDelta, -1200, 1200) << 16) & unchecked((int)0xFFFF0000));
                        _ = PostMessage(hwnd, WM_MOUSEWHEEL, wheelWParam, MakeLParam(pt.X, pt.Y));
                        break;
                }
            });
        }

        public void SendKeyText(string text)
        {
            if (owner._disposed || string.IsNullOrEmpty(text)) return;
            Dispatcher.UIThread.Post(() =>
            {
                IntPtr lazyHwnd = IntPtr.Zero;
                foreach (var ch in text)
                {
                    if (TryBuildScancodeChord(ch.ToString(), ctrl: false, shift: false, alt: false, win: false, out var ku, out var kd))
                    {
                        owner.SendRawScancodeSequence(ku, kd);
                    }
                    else
                    {
                        if (lazyHwnd == IntPtr.Zero) lazyHwnd = ResolveInputHwnd();
                        if (lazyHwnd != IntPtr.Zero)
                        {
                            EnsureInputWindowPrimed(lazyHwnd);
                            _ = SendMessage(lazyHwnd, WM_CHAR, new IntPtr(ch), new IntPtr(1));
                        }
                    }
                }
            });
        }

        public void SendSpecialKey(string keyName) =>
            SendKeyChord(keyName, ctrl: false, shift: false, alt: false, win: false);

        public void SendKeyChord(string keyOrChar, bool ctrl, bool shift, bool alt, bool win)
        {
            if (owner._disposed || string.IsNullOrEmpty(keyOrChar)) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!ctrl && !shift && !alt && !win)
                {
                    switch (keyOrChar)
                    {
                        case "CtrlAltDel": owner.SendSpecialKey(RemoteSpecialKeyKind.CtrlAltDel); return;
                        case "TaskManager": owner.SendSpecialKey(RemoteSpecialKeyKind.TaskManager); return;
                        case "Win": owner.SendSpecialKey(RemoteSpecialKeyKind.WindowsStart); return;
                        case "AltTab": owner.SendSpecialKey(RemoteSpecialKeyKind.AltTab); return;
                    }
                }

                if (TryBuildScancodeChord(keyOrChar, ctrl, shift, alt, win, out var ku, out var kd))
                {
                    owner.SendRawScancodeSequence(ku, kd);
                }
                else if (keyOrChar.Length > 0)
                {
                    SendKeyText(keyOrChar);
                }
            });
        }

        private void EnsureInputWindowPrimed(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || _primedInputHwnd == hwnd) return;
            _primedInputHwnd = hwnd;
            _ = PostMessage(hwnd, WM_ACTIVATE, new IntPtr(1), IntPtr.Zero);
            _ = PostMessage(hwnd, WM_SETFOCUS, IntPtr.Zero, IntPtr.Zero);
        }

        private IntPtr ResolveInputHwnd()
        {
            if (_cachedInputHwnd != IntPtr.Zero && IsWindow(_cachedInputHwnd))
            {
                return _cachedInputHwnd;
            }
            _cachedInputHwnd = IntPtr.Zero;

            if (owner._axHost is not { IsDisposed: false, IsHandleCreated: true } ax)
            {
                return IntPtr.Zero;
            }

            IntPtr foundInput = IntPtr.Zero;
            var buf = new char[64];
            _ = EnumChildWindows(ax.Handle, (child, _) =>
            {
                var len = GetClassName(child, buf, buf.Length);
                if (len > 0)
                {
                    var cls = new string(buf, 0, len);
                    if (cls.Contains("IHWindowClass", StringComparison.OrdinalIgnoreCase))
                    {
                        foundInput = child;
                        return false;
                    }
                }
                return true;
            }, IntPtr.Zero);

            // Never cache ax.Handle prematurely before mstscax spawns IHWindowClass!
            if (foundInput != IntPtr.Zero)
            {
                _cachedInputHwnd = foundInput;
                return foundInput;
            }

            return IntPtr.Zero;
        }

        private static IntPtr MakeLParam(int loWord, int hiWord) =>
            new(((hiWord & 0xFFFF) << 16) | (loWord & 0xFFFF));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    internal static int BuildRdpKeyDataLParam(int scanCode, bool isExtended, bool isKeyUp)
    {
        var lParam = 0x0001 | ((scanCode & 0xFF) << 16);
        if (isExtended) lParam |= 0x01000000;
        if (isKeyUp) lParam |= unchecked((int)0xC0000000);
        return lParam;
    }

    /// <summary>
    /// Converts named keys, ASCII printable/control characters, and sticky modifier combinations (Ctrl/Shift/Alt/Win)
    /// into deterministic hardware XT Set-1 scancode sequences for IMsRdpClientNonScriptable::SendKeys.
    /// Works 100% in the background without requiring host focus, including on Windows LogonUI.exe!
    /// </summary>
    public static bool TryBuildScancodeChord(
        string keyOrChar,
        bool ctrl,
        bool shift,
        bool alt,
        bool win,
        out short[] keyUp,
        out int[] keyData)
    {
        keyUp = [];
        keyData = [];
        if (string.IsNullOrEmpty(keyOrChar)) return false;

        int mainScan;
        bool isExt = false;
        bool charImpliesShift = false;

        switch (keyOrChar)
        {
            case "Enter": mainScan = 0x1C; break;
            case "Backspace": mainScan = 0x0E; break;
            case "Tab": mainScan = 0x0F; break;
            case "Escape": mainScan = 0x01; break;
            case "Space": mainScan = 0x39; break;
            case "Hangul": mainScan = 0x38; isExt = true; break; // Right-Alt (Korean 101/104 한/영 toggle)
            case "Hanja": mainScan = 0x1D; isExt = true; break;  // Right-Ctrl (한자)
            case "Delete": mainScan = 0x53; isExt = true; break;
            case "Insert": mainScan = 0x52; isExt = true; break;
            case "Home": mainScan = 0x47; isExt = true; break;
            case "End": mainScan = 0x4F; isExt = true; break;
            case "PageUp": mainScan = 0x49; isExt = true; break;
            case "PageDown": mainScan = 0x51; isExt = true; break;
            case "ArrowUp": mainScan = 0x48; isExt = true; break;
            case "ArrowDown": mainScan = 0x50; isExt = true; break;
            case "ArrowLeft": mainScan = 0x4B; isExt = true; break;
            case "ArrowRight": mainScan = 0x4D; isExt = true; break;
            case "F1": mainScan = 0x3B; break;
            case "F2": mainScan = 0x3C; break;
            case "F3": mainScan = 0x3D; break;
            case "F4": mainScan = 0x3E; break;
            case "F5": mainScan = 0x3F; break;
            case "F6": mainScan = 0x40; break;
            case "F7": mainScan = 0x41; break;
            case "F8": mainScan = 0x42; break;
            case "F9": mainScan = 0x43; break;
            case "F10": mainScan = 0x44; break;
            case "F11": mainScan = 0x57; break;
            case "F12": mainScan = 0x58; break;
            default:
                if (keyOrChar.Length != 1 || !TryMapAsciiCharToXtScancode(keyOrChar[0], out mainScan, out charImpliesShift))
                {
                    return false;
                }
                break;
        }

        // When Ctrl/Alt/Win is held with a lowercase letter, don't inject Shift unless shift was explicitly requested or uppercase/shifted symbol
        var effectiveShift = shift || (charImpliesShift && !ctrl && !alt && !win) || (charImpliesShift && keyOrChar.Length == 1 && !char.IsLetter(keyOrChar[0]));
        var ups = new List<short>(10);
        var data = new List<int>(10);

        if (ctrl) { ups.Add(0); data.Add(BuildRdpKeyDataLParam(0x1D, false, false)); }
        if (alt) { ups.Add(0); data.Add(BuildRdpKeyDataLParam(0x38, false, false)); }
        if (win) { ups.Add(0); data.Add(BuildRdpKeyDataLParam(0x5B, true, false)); }
        if (effectiveShift) { ups.Add(0); data.Add(BuildRdpKeyDataLParam(0x2A, false, false)); }

        ups.Add(0);
        data.Add(BuildRdpKeyDataLParam(mainScan, isExt, false));
        ups.Add(-1);
        data.Add(BuildRdpKeyDataLParam(mainScan, isExt, true));

        if (effectiveShift) { ups.Add(-1); data.Add(BuildRdpKeyDataLParam(0x2A, false, true)); }
        if (win) { ups.Add(-1); data.Add(BuildRdpKeyDataLParam(0x5B, true, true)); }
        if (alt) { ups.Add(-1); data.Add(BuildRdpKeyDataLParam(0x38, false, true)); }
        if (ctrl) { ups.Add(-1); data.Add(BuildRdpKeyDataLParam(0x1D, false, true)); }

        keyUp = ups.ToArray();
        keyData = data.ToArray();
        return true;
    }

    private static bool TryMapAsciiCharToXtScancode(char ch, out int scanCode, out bool needsShift)
    {
        needsShift = false;
        if (ch is >= 'A' and <= 'Z')
        {
            needsShift = true;
            ch = char.ToLowerInvariant(ch);
        }

        (scanCode, var symShift) = ch switch
        {
            '\r' or '\n' => (0x1C, false),
            '\b' => (0x0E, false),
            '\t' => (0x0F, false),
            ' ' => (0x39, false),
            '`' => (0x29, false), '~' => (0x29, true),
            '1' => (0x02, false), '!' => (0x02, true),
            '2' => (0x03, false), '@' => (0x03, true),
            '3' => (0x04, false), '#' => (0x04, true),
            '4' => (0x05, false), '$' => (0x05, true),
            '5' => (0x06, false), '%' => (0x06, true),
            '6' => (0x07, false), '^' => (0x07, true),
            '7' => (0x08, false), '&' => (0x08, true),
            '8' => (0x09, false), '*' => (0x09, true),
            '9' => (0x0A, false), '(' => (0x0A, true),
            '0' => (0x0B, false), ')' => (0x0B, true),
            '-' => (0x0C, false), '_' => (0x0C, true),
            '=' => (0x0D, false), '+' => (0x0D, true),
            'q' => (0x10, false), 'w' => (0x11, false), 'e' => (0x12, false), 'r' => (0x13, false), 't' => (0x14, false),
            'y' => (0x15, false), 'u' => (0x16, false), 'i' => (0x17, false), 'o' => (0x18, false), 'p' => (0x19, false),
            '[' => (0x1A, false), '{' => (0x1A, true),
            ']' => (0x1B, false), '}' => (0x1B, true),
            '\\' => (0x2B, false), '|' => (0x2B, true),
            'a' => (0x1E, false), 's' => (0x1F, false), 'd' => (0x20, false), 'f' => (0x21, false), 'g' => (0x22, false),
            'h' => (0x23, false), 'j' => (0x24, false), 'k' => (0x25, false), 'l' => (0x26, false),
            ';' => (0x27, false), ':' => (0x27, true),
            '\'' => (0x28, false), '"' => (0x28, true),
            'z' => (0x2C, false), 'x' => (0x2D, false), 'c' => (0x2E, false), 'v' => (0x2F, false),
            'b' => (0x30, false), 'n' => (0x31, false), 'm' => (0x32, false),
            ',' => (0x33, false), '<' => (0x33, true),
            '.' => (0x34, false), '>' => (0x34, true),
            '/' => (0x35, false), '?' => (0x35, true),
            _ => (0, false)
        };

        if (scanCode == 0) return false;
        needsShift |= symShift;
        return true;
    }
}

public sealed class RdpSessionViewFactory : ISessionViewFactory
{
    public bool CanHandle(TransportKind kind) =>
        kind is TransportKind.Rdp or TransportKind.HyperVConsole;

    public ISessionControlHandle CreateSession(ConnectionNode node, string? decryptedSecret, Action<string> onStatus) =>
        new RdpNativeSessionView(node, decryptedSecret, onStatus);
}


