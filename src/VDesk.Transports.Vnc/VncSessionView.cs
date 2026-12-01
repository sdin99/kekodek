using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using VDesk.Application.Localization;
using VDesk.Domain;
using VDesk.UI.Shared.Abstractions;

namespace VDesk.Transports.Vnc;

public sealed class VncSessionView : UserControl, ISessionControlHandle
{
    private const int MaxFramebufferDimension = 8192;

    private readonly ConnectionNode _node;
    private readonly string? _vaultSecret;
    private readonly Action<string> _onStatus;

    private readonly Border _authBanner;
    private readonly TextBox _passwordBox;
    private readonly Image _displayImage;
    private readonly TextBlock _overlayMessage;

    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private WriteableBitmap? _bitmap;
    private CancellationTokenSource? _loopCts;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private int _fbWidth;
    private int _fbHeight;
    private ushort _lastX;
    private ushort _lastY;
    private byte _pointerMask;
    private string? _interactivePassword;
    private bool _wasInteractiveAttempt;
    private bool _disposed;

    public Control View => this;
    public bool UseEnhancedMode { get; set; } = true;
    public event Action? ExitedCleanly { add { } remove { } }
    public event Action<SessionErrorDiagnostic?>? ErrorDiagnosticReported;
    public event Action<VerifiedInteractiveLogin>? InteractiveLoginSucceeded;

    public VncSessionView(ConnectionNode node, string? decryptedSecret, Action<string> onStatus)
    {
        _node = node;
        _vaultSecret = decryptedSecret;
        _onStatus = onStatus;

        Background = new SolidColorBrush(Color.Parse("#0B0D12"));

        _passwordBox = new TextBox
        {
            PasswordChar = '●',
            PlaceholderText = $"VNC Password ({node.Host}:{node.Port})",
            Width = 240,
            Classes = { "clean" }
        };
        _passwordBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) ConnectFromPrompt();
        };

        var connectBtn = new Button { Content = LocalizationService.T("Action.Connect"), Classes = { "primary" } };
        connectBtn.Click += (_, _) => ConnectFromPrompt();

        _authBanner = new Border
        {
            IsVisible = string.IsNullOrEmpty(_vaultSecret),
            Background = new SolidColorBrush(Color.Parse("#171B26")),
            BorderBrush = new SolidColorBrush(Color.Parse("#242A3A")),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 8),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"VNC {node.Host}:{(node.Port > 0 ? node.Port : 5900)}",
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    _passwordBox,
                    connectBtn
                }
            }
        };

        _displayImage = new Image
        {
            Stretch = Stretch.Uniform,
            Focusable = true
        };
        _displayImage.PointerMoved += OnImagePointerMoved;
        _displayImage.PointerPressed += OnImagePointerPressed;
        _displayImage.PointerReleased += OnImagePointerReleased;
        _displayImage.KeyDown += (_, e) => SendKeyEvent(e, down: true);
        _displayImage.KeyUp += (_, e) => SendKeyEvent(e, down: false);

        _overlayMessage = new TextBlock
        {
            Text = string.IsNullOrEmpty(_vaultSecret)
                ? LocalizationService.T("Vnc.PromptEnterPwd")
                : LocalizationService.T("Vnc.ConnectingOverlay"),
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#8A93A6")),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var viewport = new Grid { Children = { _overlayMessage, _displayImage } };
        Grid.SetRow(viewport, 1);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            Children = { _authBanner, viewport }
        };
        Grid.SetRow(_authBanner, 0);

        Content = root;

        if (!string.IsNullOrEmpty(_vaultSecret))
        {
            _ = ConnectAsync(_vaultSecret);
        }
    }

    public void Reconnect()
    {
        if (_vaultSecret is not null || _interactivePassword is not null)
        {
            _ = ConnectAsync(_vaultSecret ?? _interactivePassword ?? string.Empty);
        }
        else
        {
            _authBanner.IsVisible = true;
        }
    }

    public void FitResolution() => _displayImage.InvalidateVisual();

    public async Task SendRightClickAtLastPointerAsync()
    {
        if (_stream is null || _fbWidth <= 0 || _fbHeight <= 0) return;
        await SendRawPointerPacketAsync(4, _lastX, _lastY);
        await Task.Delay(35);
        await SendRawPointerPacketAsync(0, _lastX, _lastY);
    }

    public async Task SendCtrlAltDelAsync()
    {
        if (_stream is null) return;
        await SendRawKeysymAsync(0xFFE3, down: true); // LeftCtrl
        await SendRawKeysymAsync(0xFFE9, down: true); // LeftAlt
        await SendRawKeysymAsync(0xFFFF, down: true); // Delete
        await Task.Delay(35);
        await SendRawKeysymAsync(0xFFFF, down: false);
        await SendRawKeysymAsync(0xFFE9, down: false);
        await SendRawKeysymAsync(0xFFE3, down: false);
    }

    public async Task SendTextAsync(string text)
    {
        if (_stream is null || string.IsNullOrEmpty(text)) return;
        foreach (var ch in text)
        {
            uint keysym = ch switch
            {
                '\r' or '\n' => 0xFF0D,
                '\t' => 0xFF09,
                >= ' ' and <= '~' => ch,
                _ => 0
            };
            if (keysym == 0) continue;
            await SendRawKeysymAsync(keysym, down: true);
            await SendRawKeysymAsync(keysym, down: false);
        }
    }

    private async Task SendRawPointerPacketAsync(byte mask, ushort x, ushort y)
    {
        if (_stream is null) return;
        var msg = new byte[6];
        msg[0] = 5;
        msg[1] = mask;
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(2, 2), x);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(4, 2), y);
        try
        {
            await _writeLock.WaitAsync();
            try { await _stream.WriteAsync(msg); }
            finally { _writeLock.Release(); }
        }
        catch { }
    }

    private async Task SendRawKeysymAsync(uint keysym, bool down)
    {
        if (_stream is null) return;
        var msg = new byte[8];
        msg[0] = 4;
        msg[1] = down ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(4, 4), keysym);
        try
        {
            await _writeLock.WaitAsync();
            try { await _stream.WriteAsync(msg); }
            finally { _writeLock.Release(); }
        }
        catch { }
    }

    private void ConnectFromPrompt()
    {
        _interactivePassword = _passwordBox.Text ?? string.Empty;
        _wasInteractiveAttempt = true;
        _passwordBox.Text = string.Empty;
        _authBanner.IsVisible = false;
        _ = ConnectAsync(_interactivePassword);
    }

    private async Task ConnectAsync(string password)
    {
        await DisconnectInternalAsync();
        _overlayMessage.IsVisible = true;
        _overlayMessage.Text = $"Connecting RFB 3.8 to {_node.Host}:{(_node.Port > 0 ? _node.Port : 5900)}...";
        _onStatus("Connecting VNC...");

        _loopCts = new CancellationTokenSource();
        var ct = _loopCts.Token;

        try
        {
            var port = _node.Port > 0 ? _node.Port : 5900;
            _tcp = new TcpClient { NoDelay = true };
            await _tcp.ConnectAsync(_node.Host.Trim(), port, ct);
            _stream = _tcp.GetStream();

            // 1. RFB Version Handshake (12 bytes)
            var verBytes = await ReadExactAsync(_stream, 12, ct);
            var verStr = Encoding.ASCII.GetString(verBytes);
            if (!verStr.StartsWith("RFB ", StringComparison.Ordinal))
            {
                throw new InvalidDataException("Target endpoint is not a valid RFB/VNC server.");
            }

            var is33 = verStr.Contains("003.003", StringComparison.Ordinal);
            var replyVer = is33 ? "RFB 003.003\n"u8.ToArray() : "RFB 003.008\n"u8.ToArray();
            await _stream.WriteAsync(replyVer, ct);

            // 2. Security Negotiation
            if (is33)
            {
                var secType = BinaryPrimitives.ReadUInt32BigEndian(await ReadExactAsync(_stream, 4, ct));
                await PerformSecurityAuthAsync(_stream, (byte)secType, password, is38: false, ct);
            }
            else
            {
                var countBuf = await ReadExactAsync(_stream, 1, ct);
                if (countBuf[0] == 0)
                {
                    var errLen = (int)BinaryPrimitives.ReadUInt32BigEndian(await ReadExactAsync(_stream, 4, ct));
                    var errTxt = Encoding.UTF8.GetString(await ReadExactAsync(_stream, Math.Clamp(errLen, 0, 1024), ct));
                    throw new InvalidOperationException($"VNC server rejected connection: {errTxt}");
                }

                var types = await ReadExactAsync(_stream, countBuf[0], ct);
                byte chosen = types.Contains((byte)2) ? (byte)2 : types.Contains((byte)1) ? (byte)1 : (byte)0;
                if (chosen == 0)
                {
                    throw new NotSupportedException("VNC server requires an unsupported proprietary security type.");
                }

                await _stream.WriteAsync(new[] { chosen }, ct);
                await PerformSecurityAuthAsync(_stream, chosen, password, is38: true, ct);
            }

            // 3. ClientInit (Shared = 1) & ServerInit
            await _stream.WriteAsync(new byte[] { 1 }, ct);
            var initHdr = await ReadExactAsync(_stream, 24, ct);
            _fbWidth = BinaryPrimitives.ReadUInt16BigEndian(initHdr.AsSpan(0, 2));
            _fbHeight = BinaryPrimitives.ReadUInt16BigEndian(initHdr.AsSpan(2, 2));
            if (_fbWidth <= 0 || _fbHeight <= 0 || _fbWidth > MaxFramebufferDimension || _fbHeight > MaxFramebufferDimension)
            {
                throw new InvalidDataException($"Invalid VNC framebuffer size {_fbWidth}×{_fbHeight}.");
            }

            var nameLen = (int)BinaryPrimitives.ReadUInt32BigEndian(initHdr.AsSpan(20, 4));
            if (nameLen is > 0 and <= 4096)
            {
                _ = await ReadExactAsync(_stream, nameLen, ct);
            }

            // 4. Request BGRA32 Pixel Format + Raw(0), CopyRect(1), DesktopSize(-223) Encodings
            await _stream.WriteAsync(RfbProtocolCrypto.BuildSetBgra32PixelFormatMessage(), ct);
            var encMsg = new byte[4 + 3 * 4];
            encMsg[0] = 2; // SetEncodings
            BinaryPrimitives.WriteUInt16BigEndian(encMsg.AsSpan(2, 2), 3);
            BinaryPrimitives.WriteInt32BigEndian(encMsg.AsSpan(4, 4), 1);    // CopyRect
            BinaryPrimitives.WriteInt32BigEndian(encMsg.AsSpan(8, 4), 0);    // Raw
            BinaryPrimitives.WriteInt32BigEndian(encMsg.AsSpan(12, 4), -223); // DesktopSize
            await _stream.WriteAsync(encMsg, ct);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _bitmap = new WriteableBitmap(new PixelSize(_fbWidth, _fbHeight), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                _displayImage.Source = _bitmap;
                _overlayMessage.IsVisible = false;
                _displayImage.Focus();
                _onStatus($"VNC Active · {_fbWidth}×{_fbHeight}");
            });

            await SendFramebufferUpdateRequestAsync(incremental: false, ct);
            ErrorDiagnosticReported?.Invoke(null);
            if (_wasInteractiveAttempt && string.IsNullOrEmpty(_vaultSecret) && !string.IsNullOrEmpty(password))
            {
                _wasInteractiveAttempt = false;
                InteractiveLoginSucceeded?.Invoke(new VerifiedInteractiveLogin(_node.Username, password));
            }
            _ = ReceiveLoopAsync(_stream, ct);
        }
        catch (Exception ex)
        {
            var safe = SecurityValidator.RedactSensitiveText(ex.Message);
            _overlayMessage.IsVisible = true;
            _overlayMessage.Text = $"VNC Error: {safe}";
            _onStatus($"VNC disconnected: {safe}");
            _authBanner.IsVisible = string.IsNullOrEmpty(_vaultSecret);
            ErrorDiagnosticReported?.Invoke(SessionErrorDiagnostic.FromException(LocalizationService.T("Vnc.ConnErrorTitle"), _node, ex));
        }
    }

    private static async Task PerformSecurityAuthAsync(NetworkStream stream, byte secType, string password, bool is38, CancellationToken ct)
    {
        if (secType == 2) // VNC DES Challenge-Response
        {
            var challenge = await ReadExactAsync(stream, 16, ct);
            var response = RfbProtocolCrypto.ComputeVncAuthResponse(challenge, password);
            await stream.WriteAsync(response, ct);
        }

        if (secType == 2 || is38)
        {
            var status = BinaryPrimitives.ReadUInt32BigEndian(await ReadExactAsync(stream, 4, ct));
            if (status != 0)
            {
                throw new UnauthorizedAccessException("VNC authentication failed.");
            }
        }
    }

    private async Task ReceiveLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var msgTypeBuf = await ReadExactAsync(stream, 1, ct);
                switch (msgTypeBuf[0])
                {
                    case 0: // FramebufferUpdate
                        _ = await ReadExactAsync(stream, 1, ct); // padding
                        var rectCount = BinaryPrimitives.ReadUInt16BigEndian(await ReadExactAsync(stream, 2, ct));
                        for (var i = 0; i < rectCount; i++)
                        {
                            var hdr = await ReadExactAsync(stream, 12, ct);
                            var rx = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(0, 2));
                            var ry = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(2, 2));
                            var rw = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(4, 2));
                            var rh = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(6, 2));
                            var enc = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(8, 4));

                            if (enc == -223) // DesktopSize pseudo-encoding
                            {
                                if (rw is > 0 and <= MaxFramebufferDimension && rh is > 0 and <= MaxFramebufferDimension)
                                {
                                    _fbWidth = rw;
                                    _fbHeight = rh;
                                    await Dispatcher.UIThread.InvokeAsync(() =>
                                    {
                                        _bitmap?.Dispose();
                                        _bitmap = new WriteableBitmap(new PixelSize(_fbWidth, _fbHeight), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                                        _displayImage.Source = _bitmap;
                                    });
                                }
                                continue;
                            }

                            RfbProtocolCrypto.ValidateRectangleBounds(rx, ry, rw, rh, _fbWidth, _fbHeight);

                            if (enc == 0) // Raw BGRA32
                            {
                                var byteCount = rw * rh * 4;
                                var rawPixels = await ReadExactAsync(stream, byteCount, ct);
                                await Dispatcher.UIThread.InvokeAsync(() => BlitRawRectangle(rx, ry, rw, rh, rawPixels));
                            }
                            else if (enc == 1) // CopyRect
                            {
                                var srcPos = await ReadExactAsync(stream, 4, ct);
                                var sx = BinaryPrimitives.ReadUInt16BigEndian(srcPos.AsSpan(0, 2));
                                var sy = BinaryPrimitives.ReadUInt16BigEndian(srcPos.AsSpan(2, 2));
                                RfbProtocolCrypto.ValidateRectangleBounds(sx, sy, rw, rh, _fbWidth, _fbHeight);
                                await Dispatcher.UIThread.InvokeAsync(() => CopyRectangle(sx, sy, rx, ry, rw, rh));
                            }
                        }

                        await Dispatcher.UIThread.InvokeAsync(() => _displayImage.InvalidateVisual());
                        await SendFramebufferUpdateRequestAsync(incremental: true, ct);
                        break;

                    case 1: // SetColourMapEntries (skip)
                        _ = await ReadExactAsync(stream, 3, ct);
                        var numColors = BinaryPrimitives.ReadUInt16BigEndian(await ReadExactAsync(stream, 2, ct));
                        _ = await ReadExactAsync(stream, numColors * 6, ct);
                        break;

                    case 2: // Bell
                        break;

                    case 3: // ServerCutText
                        _ = await ReadExactAsync(stream, 3, ct);
                        var cutLen = (int)BinaryPrimitives.ReadUInt32BigEndian(await ReadExactAsync(stream, 4, ct));
                        if (cutLen is > 0 and <= 1_048_576)
                        {
                            _ = await ReadExactAsync(stream, cutLen, ct);
                        }
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal close
        }
        catch (Exception ex)
        {
            var safe = SecurityValidator.RedactSensitiveText(ex.Message);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _overlayMessage.IsVisible = true;
                _overlayMessage.Text = $"VNC Disconnected: {safe}";
                _onStatus($"VNC disconnected: {safe}");
            });
        }
    }

    private void BlitRawRectangle(int rx, int ry, int rw, int rh, byte[] srcBgra)
    {
        if (_bitmap is null) return;
        using var fb = _bitmap.Lock();
        var rowBytes = rw * 4;
        for (var row = 0; row < rh; row++)
        {
            var destPtr = fb.Address + (ry + row) * fb.RowBytes + rx * 4;
            Marshal.Copy(srcBgra, row * rowBytes, destPtr, rowBytes);
        }
    }

    private void CopyRectangle(int sx, int sy, int dx, int dy, int rw, int rh)
    {
        if (_bitmap is null) return;
        using var fb = _bitmap.Lock();
        var rowBytes = rw * 4;
        var temp = new byte[rw * rh * 4];
        for (var row = 0; row < rh; row++)
        {
            Marshal.Copy(fb.Address + (sy + row) * fb.RowBytes + sx * 4, temp, row * rowBytes, rowBytes);
        }
        for (var row = 0; row < rh; row++)
        {
            Marshal.Copy(temp, row * rowBytes, fb.Address + (dy + row) * fb.RowBytes + dx * 4, rowBytes);
        }
    }

    private async Task SendFramebufferUpdateRequestAsync(bool incremental, CancellationToken ct)
    {
        if (_stream is null) return;
        var msg = new byte[10];
        msg[0] = 3;
        msg[1] = incremental ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(6, 2), (ushort)_fbWidth);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(8, 2), (ushort)_fbHeight);

        await _writeLock.WaitAsync(ct);
        try
        {
            await _stream.WriteAsync(msg, ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void OnImagePointerMoved(object? sender, PointerEventArgs e) => SendPointerState(e);

    private void OnImagePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _displayImage.Focus();
        UpdateMaskFromPoint(e);
        SendPointerState(e);
    }

    private void OnImagePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        UpdateMaskFromPoint(e);
        SendPointerState(e);
    }

    private void UpdateMaskFromPoint(PointerEventArgs e)
    {
        var p = e.GetCurrentPoint(_displayImage).Properties;
        byte m = 0;
        if (p.IsLeftButtonPressed) m |= 1;
        if (p.IsMiddleButtonPressed) m |= 2;
        if (p.IsRightButtonPressed) m |= 4;
        _pointerMask = m;
    }

    private async void SendPointerState(PointerEventArgs e)
    {
        if (_stream is null || _fbWidth <= 0 || _fbHeight <= 0 || _displayImage.Bounds.Width <= 1 || _displayImage.Bounds.Height <= 1)
        {
            return;
        }

        var pos = e.GetPosition(_displayImage);
        var x = (ushort)Math.Clamp((int)Math.Round(pos.X / _displayImage.Bounds.Width * _fbWidth), 0, _fbWidth - 1);
        var y = (ushort)Math.Clamp((int)Math.Round(pos.Y / _displayImage.Bounds.Height * _fbHeight), 0, _fbHeight - 1);
        _lastX = x;
        _lastY = y;

        var msg = new byte[6];
        msg[0] = 5;
        msg[1] = _pointerMask;
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(2, 2), x);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(4, 2), y);

        try
        {
            await _writeLock.WaitAsync();
            try { await _stream.WriteAsync(msg); }
            finally { _writeLock.Release(); }
        }
        catch { /* ignore transient send error */ }
    }

    private async void SendKeyEvent(KeyEventArgs e, bool down)
    {
        if (_stream is null) return;
        var keysym = MapToX11Keysym(e.Key, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        if (keysym == 0) return;

        var msg = new byte[8];
        msg[0] = 4;
        msg[1] = down ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(4, 4), keysym);

        try
        {
            await _writeLock.WaitAsync();
            try { await _stream.WriteAsync(msg); }
            finally { _writeLock.Release(); }
            e.Handled = true;
        }
        catch { /* ignore */ }
    }

    private static uint MapToX11Keysym(Key key, bool shift) => key switch
    {
        Key.Back => 0xFF08,
        Key.Tab => 0xFF09,
        Key.Enter => 0xFF0D,
        Key.Escape => 0xFF1B,
        Key.Insert => 0xFF63,
        Key.Delete => 0xFFFF,
        Key.Home => 0xFF50,
        Key.Left => 0xFF51,
        Key.Up => 0xFF52,
        Key.Right => 0xFF53,
        Key.Down => 0xFF54,
        Key.PageUp => 0xFF55,
        Key.PageDown => 0xFF56,
        Key.End => 0xFF57,
        Key.LeftShift => 0xFFE1,
        Key.RightShift => 0xFFE2,
        Key.LeftCtrl => 0xFFE3,
        Key.RightCtrl => 0xFFE4,
        Key.LeftAlt => 0xFFE9,
        Key.RightAlt => 0xFFEA,
        Key.Space => 0x0020,
        >= Key.A and <= Key.Z => (uint)((shift ? 'A' : 'a') + (key - Key.A)),
        >= Key.D0 and <= Key.D9 => (uint)('0' + (key - Key.D0)),
        _ => 0
    };

    private static async Task<byte[]> ReadExactAsync(NetworkStream stream, int count, CancellationToken ct)
    {
        var buf = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buf.AsMemory(offset, count - offset), ct);
            if (read == 0) throw new EndOfStreamException("VNC server closed the connection.");
            offset += read;
        }
        return buf;
    }

    private async Task DisconnectInternalAsync()
    {
        if (_loopCts is not null)
        {
            await _loopCts.CancelAsync();
            _loopCts.Dispose();
            _loopCts = null;
        }
        _stream?.Dispose();
        _stream = null;
        _tcp?.Dispose();
        _tcp = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _loopCts?.Cancel();
        _loopCts?.Dispose();
        _stream?.Dispose();
        _tcp?.Dispose();
        _bitmap?.Dispose();
        _writeLock.Dispose();
    }
}

public sealed class VncSessionViewFactory : ISessionViewFactory
{
    public bool CanHandle(TransportKind kind) => kind == TransportKind.Vnc;

    public ISessionControlHandle CreateSession(ConnectionNode node, string? decryptedSecret, Action<string> onStatus) =>
        new VncSessionView(node, decryptedSecret, onStatus);
}

