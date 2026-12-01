using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using VDesk.Application.Localization;
using VDesk.Domain;
using VDesk.UI.Mobile.Remote;
using VDesk.UI.Shared.Abstractions;

namespace VDesk.UI.Mobile.Views;

public sealed class DeckScreenSessionView : UserControl, ISessionControlHandle
{
    private readonly TailscaleDeckClient _deck;
    private readonly string _nodeId;
    private readonly Action<string> _onStatus;
    private readonly Image _screenImage;
    private readonly TextBlock _overlayStatus;
    private readonly TextBox _quickTextBox;
    private readonly Button _modeBtn;
    private readonly SemaphoreSlim _txLock = new(1, 1);

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private Bitmap? _currentFrame;
    private bool _trackpadMode;
    private double _cursorNormX = 0.5;
    private double _cursorNormY = 0.5;
    private Point? _lastDragPos;
    private bool _dragMoved;
    private bool _disposed;

    public Control View => this;
    public bool UseEnhancedMode { get; set; } = true;
    public event Action? ExitedCleanly { add { } remove { } }

    public DeckScreenSessionView(TailscaleDeckClient deck, string nodeId, Action<string> onStatus)
    {
        _deck = deck;
        _nodeId = nodeId;
        _onStatus = onStatus;

        Background = new SolidColorBrush(Color.Parse("#0B0D14"));

        _screenImage = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _screenImage.PointerPressed += OnScreenPointerPressed;
        _screenImage.PointerMoved += OnScreenPointerMoved;
        _screenImage.PointerReleased += OnScreenPointerReleased;

        _overlayStatus = new TextBlock
        {
            Text = "...",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#94A3B8")),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        _modeBtn = MakeBarButton(LocalizationService.T("Mobile.DirectTouchMode"));
        _modeBtn.Click += (_, _) =>
        {
            _trackpadMode = !_trackpadMode;
            _modeBtn.Content = _trackpadMode
                ? LocalizationService.T("Mobile.TrackpadMode")
                : LocalizationService.T("Mobile.DirectTouchMode");
        };

        var rightClickBtn = MakeBarButton(LocalizationService.T("Mobile.RightClick"));
        rightClickBtn.Click += async (_, _) => await SendPointerPacketAsync("click", _cursorNormX, _cursorNormY, button: 2);

        var winBtn = MakeBarButton("Win");
        winBtn.Click += async (_, _) => await SendSpecialKeyAsync("LWin");

        var escBtn = MakeBarButton("Esc");
        escBtn.Click += async (_, _) => await SendSpecialKeyAsync("Escape");

        var cadBtn = MakeBarButton("Ctrl+Alt+Del");
        cadBtn.Click += async (_, _) => await SendChordAsync("Delete", ctrl: true, shift: false, alt: true, win: false);

        _quickTextBox = new TextBox
        {
            PlaceholderText = LocalizationService.T("Mobile.SendTextHint"),
            FontSize = 12,
            MinWidth = 160,
            Classes = { "clean" }
        };
        _quickTextBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter) await FlushQuickTextAsync();
        };

        var sendBtn = MakeBarButton(LocalizationService.T("Mobile.SendBtn"), primary: true);
        sendBtn.Click += async (_, _) => await FlushQuickTextAsync();

        var inputGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 6,
            Children = { _quickTextBox, sendBtn }
        };
        Grid.SetColumn(_quickTextBox, 0);
        Grid.SetColumn(sendBtn, 1);

        var toolbar = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#10141F")),
            BorderBrush = new SolidColorBrush(Color.Parse("#22293B")),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(8, 6),
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new ScrollViewer
                    {
                        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden,
                        VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                        Content = new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 6,
                            Children = { _modeBtn, rightClickBtn, winBtn, escBtn, cadBtn }
                        }
                    },
                    inputGrid
                }
            }
        };

        var viewport = new Grid { Children = { _overlayStatus, _screenImage } };
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children = { viewport, toolbar }
        };
        Grid.SetRow(viewport, 0);
        Grid.SetRow(toolbar, 1);

        Content = root;
        _ = ConnectLoopAsync();
    }

    public void Reconnect()
    {
        if (_disposed) return;
        _ = ConnectLoopAsync();
    }

    public void FitResolution() => _screenImage.InvalidateVisual();

    private async Task FlushQuickTextAsync()
    {
        var txt = _quickTextBox.Text;
        if (string.IsNullOrEmpty(txt)) return;
        _quickTextBox.Text = string.Empty;
        await SendJsonPacketAsync(new { t = "txt", v = txt });
    }

    private void OnScreenPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var pos = e.GetPosition(_screenImage);
        _lastDragPos = pos;
        _dragMoved = false;

        if (!_trackpadMode)
        {
            UpdateNormalizedFromDirectTouch(pos);
        }
    }

    private async void OnScreenPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_lastDragPos is not { } prev) return;
        var cur = e.GetPosition(_screenImage);
        var dx = cur.X - prev.X;
        var dy = cur.Y - prev.Y;
        if (Math.Abs(dx) > 3 || Math.Abs(dy) > 3) _dragMoved = true;
        _lastDragPos = cur;

        if (_trackpadMode && _screenImage.Bounds.Width > 10 && _screenImage.Bounds.Height > 10)
        {
            _cursorNormX = Math.Clamp(_cursorNormX + dx / _screenImage.Bounds.Width * 1.35, 0.0, 1.0);
            _cursorNormY = Math.Clamp(_cursorNormY + dy / _screenImage.Bounds.Height * 1.35, 0.0, 1.0);
            await SendPointerPacketAsync("move", _cursorNormX, _cursorNormY, button: 0);
        }
        else if (!_trackpadMode && _dragMoved)
        {
            UpdateNormalizedFromDirectTouch(cur);
            await SendPointerPacketAsync("move", _cursorNormX, _cursorNormY, button: 0);
        }
    }

    private async void OnScreenPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var cur = e.GetPosition(_screenImage);
        if (!_trackpadMode)
        {
            UpdateNormalizedFromDirectTouch(cur);
            await SendPointerPacketAsync("click", _cursorNormX, _cursorNormY, button: 0);
        }
        else if (!_dragMoved)
        {
            await SendPointerPacketAsync("click", _cursorNormX, _cursorNormY, button: 0);
        }
        _lastDragPos = null;
        _dragMoved = false;
    }

    private void UpdateNormalizedFromDirectTouch(Point p)
    {
        if (_screenImage.Bounds.Width <= 1 || _screenImage.Bounds.Height <= 1) return;
        _cursorNormX = Math.Clamp(p.X / _screenImage.Bounds.Width, 0.0, 1.0);
        _cursorNormY = Math.Clamp(p.Y / _screenImage.Bounds.Height, 0.0, 1.0);
    }

    private Task SendPointerPacketAsync(string action, double nx, double ny, int button) =>
        SendJsonPacketAsync(new { t = "ptr", a = action, x = Math.Round(nx, 4), y = Math.Round(ny, 4), b = button, w = 0 });

    private Task SendSpecialKeyAsync(string key) =>
        SendJsonPacketAsync(new { t = "key", k = key });

    private Task SendChordAsync(string key, bool ctrl, bool shift, bool alt, bool win) =>
        SendJsonPacketAsync(new { t = "key", k = key, c = ctrl, s = shift, a = alt, w = win });

    private async Task SendJsonPacketAsync<T>(T payload)
    {
        if (_ws is not { State: WebSocketState.Open }) return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        try
        {
            await _txLock.WaitAsync();
            try
            {
                if (_ws is { State: WebSocketState.Open })
                {
                    await _ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
                }
            }
            finally
            {
                _txLock.Release();
            }
        }
        catch { }
    }

    private async Task ConnectLoopAsync()
    {
        await DisconnectInternalAsync();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        try
        {
            _ws = await _deck.ConnectScreenSocketAsync(_nodeId, ct);
            _onStatus($"Live Screen · {_nodeId}");

            using var frameAccumulator = new MemoryStream(131072);
            var buf = new byte[32768];
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                frameAccumulator.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await _ws.ReceiveAsync(buf, ct);
                    if (res.MessageType == WebSocketMessageType.Close) return;
                    if (res.Count > 0)
                    {
                        frameAccumulator.Write(buf, 0, res.Count);
                    }
                    if (frameAccumulator.Length > 8 * 1024 * 1024)
                    {
                        throw new InvalidOperationException("Frame exceeded safety limit.");
                    }
                } while (!res.EndOfMessage);

                if (res.MessageType == WebSocketMessageType.Binary && frameAccumulator.Length > 0)
                {
                    frameAccumulator.Position = 0;
                    var decoded = new Bitmap(frameAccumulator);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (_disposed)
                        {
                            decoded.Dispose();
                            return;
                        }
                        var old = _currentFrame;
                        _currentFrame = decoded;
                        _screenImage.Source = decoded;
                        _overlayStatus.IsVisible = false;
                        old?.Dispose();
                    });
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            var msg = SecurityValidator.RedactSensitiveText(ex.Message);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _overlayStatus.Text = msg;
                _overlayStatus.IsVisible = true;
            });
            _onStatus(msg);
        }
    }

    private async Task DisconnectInternalAsync()
    {
        if (_cts is not null)
        {
            try { await _cts.CancelAsync(); } catch { }
            _cts.Dispose();
            _cts = null;
        }
        if (_ws is not null)
        {
            try
            {
                if (_ws.State == WebSocketState.Open)
                {
                    await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None);
                }
            }
            catch { }
            _ws.Dispose();
            _ws = null;
        }
    }

    private static Button MakeBarButton(string label, bool primary = false) => new()
    {
        Content = label,
        FontSize = 11.5,
        Foreground = Brushes.White,
        Background = new SolidColorBrush(Color.Parse(primary ? "#4F74F3" : "#1A2030")),
        BorderBrush = new SolidColorBrush(Color.Parse(primary ? "#4F74F3" : "#283148")),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 5)
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ = DisconnectInternalAsync();
        _screenImage.Source = null;
        _currentFrame?.Dispose();
        _currentFrame = null;
        _txLock.Dispose();
    }
}
