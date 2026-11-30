using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using VDesk.Domain;
using VDesk.UI.Shared.ViewModels;

namespace VDesk.App.Desktop;

public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll", EntryPoint = "SetWindowTextW", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowText(IntPtr hWnd, string lpString);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SW_MINIMIZE = 6;

    private bool _forceExitConfirmed;
    private bool _resumeFullScreenOnRestore;
    private WindowState _stateBeforeFullScreen = WindowState.Normal;
    private CitrixVdiOverlayWindow? _vdiOverlay;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnMainWindowDataContextChanged;

        Activated += (_, _) =>
        {
            if (_vdiOverlay is { IsVisible: true } && WindowState == WindowState.FullScreen)
            {
                _vdiOverlay.Topmost = true;
                _vdiOverlay.CollapseIfUnpinned();
            }
        };

        Deactivated += (_, _) =>
        {
            if (_vdiOverlay is { IsVisible: true, IsActive: false })
            {
                _vdiOverlay.Topmost = false;
            }
        };
    }

    public void MinimizeFromFullScreen()
    {
        _resumeFullScreenOnRestore = true;
        if (_vdiOverlay is { IsVisible: true })
        {
            _vdiOverlay.Topmost = false;
            _vdiOverlay.Hide();
        }

        // Exit WS_POPUP fullscreen style first so Win32 taskbar minimize (WS_MINIMIZEBOX) succeeds reliably!
        if (WindowState == WindowState.FullScreen)
        {
            WindowState = _stateBeforeFullScreen == WindowState.FullScreen
                ? WindowState.Normal
                : _stateBeforeFullScreen;
        }

        WindowState = WindowState.Minimized;
        if (TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero)
        {
            _ = ShowWindow(hwnd, SW_MINIMIZE);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty &&
            _resumeFullScreenOnRestore &&
            change.OldValue is WindowState.Minimized &&
            WindowState != WindowState.Minimized)
        {
            _resumeFullScreenOnRestore = false;
            if (DataContext is MainWorkbenchViewModel { IsImmersiveFullScreen: true })
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (WindowState != WindowState.FullScreen)
                    {
                        WindowState = WindowState.FullScreen;
                    }
                    if (_vdiOverlay is not null)
                    {
                        if (!_vdiOverlay.IsVisible) _vdiOverlay.Show(this);
                        _vdiOverlay.Topmost = true;
                        _vdiOverlay.MeasureAndPositionAtTopEdge();
                    }
                });
            }
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero)
        {
            // Set native Win32 Taskbar & Alt-Tab title without triggering Avalonia's WindowDrawnDecorations left-side title overlay!
            _ = SetWindowText(hwnd, AppBranding.DisplayName);
        }
    }

    private void OnMainWindowDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is MainWorkbenchViewModel vm)
        {
            vm.ConfirmedWindowExitRequested += () =>
            {
                _forceExitConfirmed = true;
                Close();
            };

            vm.VdiOverlayStateChanged += () => _vdiOverlay?.RefreshSessionContent();
            vm.EnsureHostWindowRestoredCallback = () =>
            {
                if (WindowState == WindowState.Minimized)
                {
                    WindowState = WindowState.Normal;
                }
            };

            vm.ImmersiveFullScreenChanged += fullScreen =>
            {
                if (fullScreen)
                {
                    _resumeFullScreenOnRestore = false;
                    if (WindowState != WindowState.FullScreen)
                    {
                        _stateBeforeFullScreen = WindowState == WindowState.Minimized
                            ? WindowState.Normal
                            : WindowState;
                        WindowState = WindowState.FullScreen;
                    }

                    _vdiOverlay ??= new CitrixVdiOverlayWindow(this, vm);
                    if (!_vdiOverlay.IsVisible)
                    {
                        _vdiOverlay.Show(this);
                    }
                    _vdiOverlay.Topmost = true;
                    _vdiOverlay.ShowExpandedBriefly();
                }
                else
                {
                    _resumeFullScreenOnRestore = false;
                    if (_vdiOverlay is { IsVisible: true })
                    {
                        _vdiOverlay.Topmost = false;
                        _vdiOverlay.Hide();
                    }
                    if (WindowState == WindowState.FullScreen)
                    {
                        WindowState = _stateBeforeFullScreen;
                    }
                }
            };
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_forceExitConfirmed &&
            DataContext is MainWorkbenchViewModel { ShouldInterceptWindowClose: true } vm)
        {
            e.Cancel = true;
            if (vm.IsImmersiveFullScreen) vm.ExitImmersiveFullScreenCommand.Execute(null);
            vm.RequestExitConfirmation();
            return;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        try { _vdiOverlay?.Close(); } catch { /* ignore */ }
        _vdiOverlay = null;
        if (DataContext is MainWorkbenchViewModel vm)
        {
            vm.Dispose();
        }
        base.OnClosed(e);
    }
}
