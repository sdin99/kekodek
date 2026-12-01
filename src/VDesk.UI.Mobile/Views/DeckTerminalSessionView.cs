using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using VDesk.Domain;
using VDesk.Transports.Ssh;
using VDesk.UI.Mobile.Controls;
using VDesk.UI.Mobile.Remote;
using VDesk.UI.Shared.Abstractions;

namespace VDesk.UI.Mobile.Views;

public sealed class DeckTerminalSessionView : UserControl, ISessionControlHandle
{
    private readonly TailscaleDeckClient _deck;
    private readonly string _nodeId;
    private readonly Action<string> _onStatus;
    private readonly VtTerminalCanvas _terminal;
    private readonly MobileTerminalKeyBar _keyBar;

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private Channel<(WebSocketMessageType Type, byte[] Data)>? _txChannel;
    private bool _disposed;

    public Control View => this;
    public bool UseEnhancedMode { get; set; } = true;
    public event Action? ExitedCleanly;

    public DeckTerminalSessionView(TailscaleDeckClient deck, string nodeId, Action<string> onStatus)
    {
        _deck = deck;
        _nodeId = nodeId;
        _onStatus = onStatus;

        Background = new SolidColorBrush(VtScreenBuffer.DefaultBg);

        _terminal = new VtTerminalCanvas
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _terminal.SetFontSize(12.5);

        _keyBar = new MobileTerminalKeyBar();
        _keyBar.Attach(_terminal);

        _terminal.UserBytesEntered += bytes =>
        {
            _txChannel?.Writer.TryWrite((WebSocketMessageType.Binary, bytes));
        };

        _terminal.TerminalGridResized += (cols, rows, _, _) =>
        {
            var msg = Encoding.UTF8.GetBytes($"\x01RESIZE:{cols},{rows}");
            _txChannel?.Writer.TryWrite((WebSocketMessageType.Text, msg));
        };

        var grid = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children = { _terminal, _keyBar }
        };
        Grid.SetRow(_terminal, 0);
        Grid.SetRow(_keyBar, 1);

        Content = grid;
        _ = ConnectLoopAsync();
    }

    public void SetBlinkCursor(bool blink) => _terminal.BlinkCursor = blink;

    public void Reconnect()
    {
        if (_disposed) return;
        _ = ConnectLoopAsync();
    }

    public void FitResolution() => _terminal.SyncGridToBounds();

    private async Task ConnectLoopAsync()
    {
        await DisconnectInternalAsync();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _txChannel = Channel.CreateBounded<(WebSocketMessageType, byte[])>(256);

        try
        {
            _ws = await _deck.ConnectTerminalSocketAsync(_nodeId, ct);
            _onStatus($"Deck PTY · {_nodeId}");

            // Immediately sync initial grid size
            var initResize = Encoding.UTF8.GetBytes($"\x01RESIZE:{_terminal.Buffer.Cols},{_terminal.Buffer.Rows}");
            _txChannel.Writer.TryWrite((WebSocketMessageType.Text, initResize));

            var ws = _ws;
            var txReader = _txChannel.Reader;
            var txTask = Task.Run(async () =>
            {
                await foreach (var (msgType, payload) in txReader.ReadAllAsync(ct))
                {
                    if (ws.State != WebSocketState.Open) break;
                    await ws.SendAsync(payload, msgType, endOfMessage: true, ct);
                }
            }, ct);

            var rxBuf = new byte[16384];
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var res = await ws.ReceiveAsync(rxBuf, ct);
                if (res.MessageType == WebSocketMessageType.Close)
                {
                    ExitedCleanly?.Invoke();
                    break;
                }
                if (res.Count > 0)
                {
                    _terminal.EnqueueUtf8Bytes(rxBuf.AsSpan(0, res.Count));
                }
            }

            _txChannel.Writer.TryComplete();
            try { await txTask; } catch { }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            var redacted = SecurityValidator.RedactSensitiveText(ex.Message);
            _terminal.EnqueueText($"\r\n\x1b[31m[Deck Disconnected] {redacted}\x1b[0m\r\n");
            _onStatus(redacted);
        }
    }

    private async Task DisconnectInternalAsync()
    {
        _txChannel?.Writer.TryComplete();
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _terminal.StopTimers();
        _ = DisconnectInternalAsync();
    }
}
