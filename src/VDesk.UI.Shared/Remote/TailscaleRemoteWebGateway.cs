using System.Buffers;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VDesk.Application.Localization;
using VDesk.Domain;
using VDesk.UI.Shared.Abstractions;

namespace VDesk.UI.Shared.Remote;

public sealed record RemoteNodeSummaryDto(
    string Id,
    string Name,
    string Protocol,
    string StateText,
    bool IsRunning,
    bool IsManagedRuntime,
    bool CanOpenTerminal,
    bool CanOpenScreen,
    string MetricText,
    string DetailText);

public sealed record RemoteFolderGroupDto(
    string Id,
    string Name,
    IReadOnlyList<RemoteNodeSummaryDto> Items,
    IReadOnlyList<RemoteFolderGroupDto> SubFolders);

public sealed record RemoteHostStateDto(
    string HostName,
    string CpuSummary,
    string CpuHealthText,
    string RamSummary,
    string RamHealthText,
    double RamPercent,
    bool HasBatchStopTargets,
    IReadOnlyList<RemoteFolderGroupDto> Folders,
    IReadOnlyList<RemoteNodeSummaryDto> Nodes);

/// <summary>
/// Zero-dependency, Tailscale-only (100.64.0.0/10 + fd7a:115c:a1e0::/48 + 127.0.0.1) embedded web/mobile console:
/// - Hierarchical 2-level folder tree matching VDesk Desktop
/// - Real-time VT100/ANSI canvas terminal (vim/htop/colors/Tab completion)
/// - Live Windows RDP &amp; Hyper-V VM screen streaming + touch/mouse/keyboard control
/// Runs under standard user token (asInvoker) with CSPRNG 6-digit PIN, brute-force lockout, and HMAC-SHA256 HttpOnly cookies.
/// </summary>
public sealed class TailscaleRemoteWebGateway : IDisposable
{
    private const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const string CookieName = "kekodek_ts_sess";
    private const int MaxConcurrentWebSockets = 6;

    private readonly object _authLock = new();
    private readonly List<TcpListener> _listeners = [];
    private CancellationTokenSource? _cts;
    private byte[] _hmacKey = RandomNumberGenerator.GetBytes(32);
    private string _accessPin = GenerateSixDigitPin();
    private int _failedAttempts;
    private int _lockoutEscalationTier;
    private DateTimeOffset _lockoutUntil = DateTimeOffset.MinValue;
    private int _activeWebSockets;
    private bool _disposed;

    public Func<Task<RemoteHostStateDto>>? StateSnapshotProvider { get; set; }
    public Func<string, string, Task<string>>? PowerActionHandler { get; set; }
    public Func<string, CancellationToken, Task<IRemoteTerminalBridge>>? TerminalBridgeFactory { get; set; }
    public Func<string, CancellationToken, Task<IRemoteScreenBridge>>? ScreenBridgeFactory { get; set; }

    public bool IsRunning { get; private set; }
    public int BoundPort { get; private set; }
    public string? DetectedTailscaleIp { get; private set; }
    public string AccessPin
    {
        get { lock (_authLock) return _accessPin; }
    }

    public string PrimaryAccessUrl =>
        !IsRunning
            ? string.Empty
            : !string.IsNullOrWhiteSpace(DetectedTailscaleIp)
                ? $"http://{DetectedTailscaleIp}:{BoundPort}"
                : $"http://127.0.0.1:{BoundPort}";

    public string RegeneratePin()
    {
        lock (_authLock)
        {
            _accessPin = GenerateSixDigitPin();
            _hmacKey = RandomNumberGenerator.GetBytes(32);
            _failedAttempts = 0;
            _lockoutEscalationTier = 0;
            _lockoutUntil = DateTimeOffset.MinValue;
            return _accessPin;
        }
    }

    public void Start(int port = 9470, bool loopbackOnlyForTest = false)
    {
        Stop();
        if (port != 0 && (port < 1024 || port > 65535))
        {
            throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 1024 and 65535.");
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        var lo = new TcpListener(IPAddress.Loopback, port);
        lo.Start();
        BoundPort = ((IPEndPoint)lo.LocalEndpoint).Port;
        _listeners.Add(lo);
        _ = AcceptLoopAsync(lo, ct);

        DetectedTailscaleIp = loopbackOnlyForTest ? null : DetectTailscaleIpv4()?.ToString();
        if (!loopbackOnlyForTest && DetectTailscaleIpv4() is { } tsIp && !IPAddress.IsLoopback(tsIp))
        {
            try
            {
                var tsListener = new TcpListener(tsIp, BoundPort);
                tsListener.Start();
                _listeners.Add(tsListener);
                _ = AcceptLoopAsync(tsListener, ct);
            }
            catch
            {
                // Fallback safely to loopback if adapter transitioned mid-bind
            }
        }

        IsRunning = true;
    }

    public void Stop()
    {
        IsRunning = false;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;

        foreach (var l in _listeners)
        {
            try { l.Stop(); } catch { }
        }
        _listeners.Clear();
    }

    public static IPAddress? DetectTailscaleIpv4()
    {
        try
        {
            IPAddress? fallbackCgnat = null;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                var isNamedTailscale = nic.Name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
                                       nic.Description.Contains("Tailscale", StringComparison.OrdinalIgnoreCase);

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && IsTailscaleCgnatIpv4(ua.Address))
                    {
                        if (isNamedTailscale) return ua.Address;
                        fallbackCgnat ??= ua.Address;
                    }
                }
            }
            return fallbackCgnat;
        }
        catch
        {
            return null;
        }
    }

    public static bool IsAllowedClientAddress(IPAddress? address)
    {
        if (address is null) return false;
        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (IPAddress.IsLoopback(ip)) return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return IsTailscaleCgnatIpv4(ip);
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            Span<byte> b = stackalloc byte[16];
            if (ip.TryWriteBytes(b, out _) &&
                b[0] == 0xfd && b[1] == 0x7a && b[2] == 0x11 && b[3] == 0x5c && b[4] == 0xa1 && b[5] == 0xe0)
            {
                return true; // Tailscale fd7a:115c:a1e0::/48 ULA
            }
        }

        return false;
    }

    private static bool IsTailscaleCgnatIpv4(IPAddress ipv4)
    {
        Span<byte> b = stackalloc byte[4];
        return ipv4.TryWriteBytes(b, out _) && b[0] == 100 && (b[1] & 0xC0) == 64; // 100.64.0.0/10
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
                var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                if (!IsAllowedClientAddress(remoteIp))
                {
                    client.Dispose();
                    continue;
                }

                client.NoDelay = true;
                _ = HandleConnectionAsync(client, ct);
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                break;
            }
            catch
            {
                client?.Dispose();
                if (ct.IsCancellationRequested) break;
            }
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                await using var stream = client.GetStream();
                using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerTimeout.CancelAfter(TimeSpan.FromSeconds(8));

                var req = await ReadHttpRequestAsync(stream, headerTimeout.Token);
                if (req is null) return;

                var (method, rawTarget, headers, body) = req.Value;

                // 1. Strict Host Header Allowlist: blocks DNS Rebinding attacks against 127.0.0.1 / Tailscale CGNAT!
                if (!IsAllowedHostHeader(headers))
                {
                    await WriteJsonAsync(stream, 403, """{"error":"Forbidden Host header"}""", null, ct);
                    return;
                }

                var qIdx = rawTarget.IndexOf('?');
                var path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
                var query = qIdx >= 0 ? rawTarget[(qIdx + 1)..] : string.Empty;

                // 2. Strict Same-Origin verification on all POST mutations and WebSocket upgrades (blocks CSWSH & cross-origin POST!)
                if ((method == "POST" || path.StartsWith("/ws/", StringComparison.Ordinal)) && !IsAllowedSameOrigin(headers))
                {
                    await WriteJsonAsync(stream, 403, """{"error":"Cross-Origin request rejected"}""", null, ct);
                    return;
                }

                if (method == "GET" && path == "/")
                {
                    var renderedHtml = MobileHtmlPage.Replace("__HOST_LANG__", LocalizationService.Current.CurrentCode, StringComparison.Ordinal);
                    await WriteResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(renderedHtml), extraHeader: null, ct);
                    return;
                }

                if (method == "POST" && path == "/api/auth")
                {
                    await HandleAuthPostAsync(stream, body, ct);
                    return;
                }

                if (method == "POST" && path == "/api/logout")
                {
                    var clearCookie = $"Set-Cookie: {CookieName}=; HttpOnly; SameSite=Strict; Path=/; Max-Age=0";
                    await WriteJsonAsync(stream, 200, """{"ok":true}""", clearCookie, ct);
                    return;
                }

                if (!ValidateSessionCookie(headers))
                {
                    await WriteJsonAsync(stream, 401, """{"error":"Unauthorized"}""", null, ct);
                    return;
                }

                if (method == "GET" && path == "/api/state")
                {
                    if (StateSnapshotProvider is null)
                    {
                        await WriteJsonAsync(stream, 503, """{"error":"Unavailable"}""", null, ct);
                        return;
                    }
                    var state = await StateSnapshotProvider();
                    var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                    await WriteJsonAsync(stream, 200, json, null, ct);
                    return;
                }

                if (method == "POST" && path == "/api/power")
                {
                    var hasCsrf = (headers.TryGetValue("x-kekodek-request", out var csrf) && csrf == "1")
                               || (headers.TryGetValue("x-vdesk-request", out var legacyCsrf) && legacyCsrf == "1");
                    if (!hasCsrf)
                    {
                        await WriteJsonAsync(stream, 403, """{"error":"Missing CSRF header"}""", null, ct);
                        return;
                    }
                    if (PowerActionHandler is null)
                    {
                        await WriteJsonAsync(stream, 503, """{"error":"Unavailable"}""", null, ct);
                        return;
                    }

                    using var doc = JsonDocument.Parse(body);
                    var nodeId = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                    var action = doc.RootElement.TryGetProperty("action", out var actEl) ? actEl.GetString() ?? "" : "";
                    var msg = await PowerActionHandler(nodeId, action);
                    var payload = JsonSerializer.Serialize(new { ok = true, message = msg });
                    await WriteJsonAsync(stream, 200, payload, null, ct);
                    return;
                }

                if (method == "GET" && (path == "/ws/term" || path == "/ws/screen"))
                {
                    if (Interlocked.Increment(ref _activeWebSockets) > MaxConcurrentWebSockets)
                    {
                        Interlocked.Decrement(ref _activeWebSockets);
                        await WriteJsonAsync(stream, 429, """{"error":"Too many active remote streams"}""", null, ct);
                        return;
                    }

                    try
                    {
                        if (path == "/ws/term")
                        {
                            await HandleWebSocketTerminalAsync(stream, query, headers, ct);
                        }
                        else
                        {
                            await HandleWebSocketScreenAsync(stream, query, headers, ct);
                        }
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _activeWebSockets);
                    }
                    return;
                }

                await WriteJsonAsync(stream, 404, """{"error":"Not Found"}""", null, ct);
            }
            catch
            {
                // Connection closed or malformed request
            }
        }
    }

    private async Task HandleAuthPostAsync(NetworkStream stream, string body, CancellationToken ct)
    {
        string submittedPin = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("pin", out var p))
            {
                submittedPin = p.GetString()?.Trim() ?? string.Empty;
            }
        }
        catch
        {
            await WriteJsonAsync(stream, 400, """{"error":"Invalid JSON"}""", null, ct);
            return;
        }

        string? issuedToken = null;
        var lockedOut = false;
        var remainingLockSec = 60;

        lock (_authLock)
        {
            var now = DateTimeOffset.UtcNow;
            if (now < _lockoutUntil)
            {
                lockedOut = true;
                remainingLockSec = Math.Max(1, (int)Math.Ceiling((_lockoutUntil - now).TotalSeconds));
            }
            else
            {
                var expectedBytes = Encoding.UTF8.GetBytes(_accessPin);
                var actualBytes = Encoding.UTF8.GetBytes(submittedPin);
                var match = expectedBytes.Length == actualBytes.Length &&
                            CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);

                if (match)
                {
                    _failedAttempts = 0;
                    _lockoutEscalationTier = 0;
                    issuedToken = MintSessionTokenLocked(now.AddHours(12));
                }
                else
                {
                    _failedAttempts++;
                    if (_failedAttempts >= 5)
                    {
                        _lockoutEscalationTier = Math.Min(_lockoutEscalationTier + 1, 4);
                        var lockSec = _lockoutEscalationTier switch
                        {
                            1 => 60,
                            2 => 300,
                            3 => 900,
                            _ => 3600
                        };
                        _lockoutUntil = now.AddSeconds(lockSec);
                        _failedAttempts = 0;
                        lockedOut = true;
                        remainingLockSec = lockSec;
                    }
                }
            }
        }

        var lang = LocalizationService.Current.CurrentCode;
        if (lockedOut)
        {
            var lockText = lang switch
            {
                "ko" => $"PIN 입력 횟수 초과로 {remainingLockSec}초간 잠겼습니다.",
                "ja" => $"PIN の試行回数を超過したため {remainingLockSec} 秒間ロックされています。",
                "zh" => $"PIN 输入错误次数过多，已锁定 {remainingLockSec} 秒。",
                _ => $"Too many failed PIN attempts. Locked for {remainingLockSec}s."
            };
            var errMsg = JsonSerializer.Serialize(new { error = lockText });
            await WriteJsonAsync(stream, 429, errMsg, null, ct);
            return;
        }

        if (issuedToken is null)
        {
            var pinErr = lang switch
            {
                "ko" => "PIN 번호가 일치하지 않습니다.",
                "ja" => "PIN が一致しません。",
                "zh" => "PIN 码不正确。",
                _ => "Invalid 6-digit PIN."
            };
            await WriteJsonAsync(stream, 401, JsonSerializer.Serialize(new { error = pinErr }), null, ct);
            return;
        }

        var setCookie = $"Set-Cookie: {CookieName}={issuedToken}; HttpOnly; SameSite=Strict; Path=/; Max-Age=43200";
        await WriteJsonAsync(stream, 200, """{"ok":true}""", setCookie, ct);
    }

    private static string ParseIdFromQuery(string query, string defaultValue)
    {
        foreach (var kv in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = kv.IndexOf('=');
            if (eq > 0 && kv[..eq] == "id")
            {
                return Uri.UnescapeDataString(kv[(eq + 1)..]);
            }
        }
        return defaultValue;
    }

    private static async Task<WebSocket?> UpgradeToWebSocketAsync(
        NetworkStream stream,
        Dictionary<string, string> headers,
        CancellationToken ct)
    {
        if (!headers.TryGetValue("sec-websocket-key", out var wsKey) || string.IsNullOrWhiteSpace(wsKey))
        {
            await WriteJsonAsync(stream, 400, """{"error":"WebSocket upgrade required"}""", null, ct);
            return null;
        }

        var acceptKey = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(wsKey.Trim() + WsGuid)));
        var handshake =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake), ct);
        await stream.FlushAsync(ct);

        return WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
        {
            IsServer = true,
            KeepAliveInterval = TimeSpan.FromSeconds(20)
        });
    }

    private async Task HandleWebSocketTerminalAsync(
        NetworkStream stream,
        string query,
        Dictionary<string, string> headers,
        CancellationToken ct)
    {
        if (TerminalBridgeFactory is null)
        {
            await WriteJsonAsync(stream, 503, """{"error":"Terminal unavailable"}""", null, ct);
            return;
        }

        using var ws = await UpgradeToWebSocketAsync(stream, headers, ct);
        if (ws is null) return;

        var targetId = ParseIdFromQuery(query, "__host_ps__");
        IRemoteTerminalBridge? bridge = null;
        using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            bridge = await TerminalBridgeFactory(targetId, pumpCts.Token);

            var rxFromPtyTask = Task.Run(async () =>
            {
                var buf = new byte[16384];
                while (!pumpCts.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    var n = await bridge.ReadOutputAsync(buf, pumpCts.Token);
                    if (n <= 0) break;
                    await ws.SendAsync(buf.AsMemory(0, n), WebSocketMessageType.Binary, endOfMessage: true, pumpCts.Token);
                }
            }, pumpCts.Token);

            var rxFromWsBuf = new byte[8192];
            while (!pumpCts.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var res = await ws.ReceiveAsync(rxFromWsBuf, pumpCts.Token);
                if (res.MessageType == WebSocketMessageType.Close) break;
                if (res.Count > 0)
                {
                    // Resize control frame prefix: "\x01RESIZE:cols,rows"
                    if (res.MessageType == WebSocketMessageType.Text && rxFromWsBuf[0] == 1)
                    {
                        var cmdText = Encoding.UTF8.GetString(rxFromWsBuf, 1, res.Count - 1);
                        if (cmdText.StartsWith("RESIZE:", StringComparison.Ordinal))
                        {
                            var dims = cmdText["RESIZE:".Length..].Split(',');
                            if (dims.Length == 2 && int.TryParse(dims[0], out var cols) && int.TryParse(dims[1], out var rows))
                            {
                                bridge.Resize(Math.Clamp(cols, 20, 240), Math.Clamp(rows, 8, 120));
                            }
                        }
                        continue;
                    }

                    await bridge.WriteInputAsync(rxFromWsBuf.AsMemory(0, res.Count), pumpCts.Token);
                }
            }

            await pumpCts.CancelAsync();
            try { await rxFromPtyTask; } catch { }
        }
        catch (Exception ex)
        {
            if (ws.State == WebSocketState.Open)
            {
                var errBytes = Encoding.UTF8.GetBytes($"\r\n\x1b[31m[Remote Terminal Error] {SecurityValidator.RedactSensitiveText(ex.Message)}\x1b[0m\r\n");
                try { await ws.SendAsync(errBytes, WebSocketMessageType.Binary, true, CancellationToken.None); } catch { }
            }
        }
        finally
        {
            if (bridge is not null)
            {
                try { await bridge.DisposeAsync(); } catch { }
            }
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None); } catch { }
            }
        }
    }

    private async Task HandleWebSocketScreenAsync(
        NetworkStream stream,
        string query,
        Dictionary<string, string> headers,
        CancellationToken ct)
    {
        if (ScreenBridgeFactory is null)
        {
            await WriteJsonAsync(stream, 503, """{"error":"Screen bridge unavailable"}""", null, ct);
            return;
        }

        using var ws = await UpgradeToWebSocketAsync(stream, headers, ct);
        if (ws is null) return;

        var targetId = ParseIdFromQuery(query, string.Empty);
        IRemoteScreenBridge? bridge = null;
        using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            bridge = await ScreenBridgeFactory(targetId, pumpCts.Token);

            var frameTxTask = Task.Run(async () =>
            {
                byte[]? lastHash = null;
                var unchangedTicks = 0;
                while (!pumpCts.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    var jpeg = await bridge.CaptureJpegFrameAsync(maxWidth: 1280, jpegQuality: 68, pumpCts.Token);
                    if (jpeg is { Length: > 0 })
                    {
                        var curHash = SHA256.HashData(jpeg);
                        if (lastHash is null || !curHash.AsSpan().SequenceEqual(lastHash) || unchangedTicks >= 12)
                        {
                            lastHash = curHash;
                            unchangedTicks = 0;
                            await ws.SendAsync(jpeg, WebSocketMessageType.Binary, endOfMessage: true, pumpCts.Token);
                        }
                        else
                        {
                            unchangedTicks++;
                        }
                    }
                    await Task.Delay(90, pumpCts.Token);
                }
            }, pumpCts.Token);

            var rxBuf = new byte[4096];
            while (!pumpCts.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var res = await ws.ReceiveAsync(rxBuf, pumpCts.Token);
                if (res.MessageType == WebSocketMessageType.Close) break;
                if (res.MessageType == WebSocketMessageType.Text && res.Count > 0)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(rxBuf.AsMemory(0, res.Count));
                        var root = doc.RootElement;
                        var kind = root.TryGetProperty("t", out var tEl) ? tEl.GetString() : null;
                        if (kind == "ptr")
                        {
                            var act = root.TryGetProperty("a", out var aEl) ? aEl.GetString() ?? "click" : "click";
                            var nx = root.TryGetProperty("x", out var xEl) ? xEl.GetDouble() : 0.5;
                            var ny = root.TryGetProperty("y", out var yEl) ? yEl.GetDouble() : 0.5;
                            var btn = root.TryGetProperty("b", out var bEl) ? bEl.GetInt32() : 0;
                            var wheel = root.TryGetProperty("w", out var wEl) ? wEl.GetInt32() : 0;
                            bridge.SendPointerEvent(act, nx, ny, btn, wheel);
                        }
                        else if (kind == "txt")
                        {
                            var val = root.TryGetProperty("v", out var vEl) ? vEl.GetString() : null;
                            if (!string.IsNullOrEmpty(val)) bridge.SendKeyText(val);
                        }
                        else if (kind == "key")
                        {
                            var key = root.TryGetProperty("k", out var kEl) ? kEl.GetString() : null;
                            if (!string.IsNullOrEmpty(key))
                            {
                                var ctrl = root.TryGetProperty("c", out var cEl) && cEl.ValueKind == JsonValueKind.True;
                                var shift = root.TryGetProperty("s", out var sEl) && sEl.ValueKind == JsonValueKind.True;
                                var alt = root.TryGetProperty("a", out var aEl) && aEl.ValueKind == JsonValueKind.True;
                                var win = root.TryGetProperty("w", out var wEl) && wEl.ValueKind == JsonValueKind.True;
                                if (ctrl || shift || alt || win)
                                {
                                    bridge.SendKeyChord(key, ctrl, shift, alt, win);
                                }
                                else
                                {
                                    bridge.SendSpecialKey(key);
                                }
                            }
                        }
                    }
                    catch
                    {
                        // Ignore malformed input packet
                    }
                }
            }

            await pumpCts.CancelAsync();
            try { await frameTxTask; } catch { }
        }
        catch (Exception ex)
        {
            if (ws.State == WebSocketState.Open)
            {
                var errJson = JsonSerializer.Serialize(new { error = SecurityValidator.RedactSensitiveText(ex.Message) });
                try { await ws.SendAsync(Encoding.UTF8.GetBytes(errJson), WebSocketMessageType.Text, true, CancellationToken.None); } catch { }
            }
        }
        finally
        {
            if (bridge is not null)
            {
                try { await bridge.DisposeAsync(); } catch { }
            }
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None); } catch { }
            }
        }
    }

    private string MintSessionTokenLocked(DateTimeOffset expiresUtc)
    {
        var exp = expiresUtc.ToUnixTimeSeconds();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        var payload = $"{exp}.{nonce}";
        var sig = Convert.ToHexString(HMACSHA256.HashData(_hmacKey, Encoding.ASCII.GetBytes(payload)));
        return $"{payload}.{sig}";
    }

    private bool ValidateSessionCookie(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("cookie", out var cookieHeader) || string.IsNullOrWhiteSpace(cookieHeader))
        {
            return false;
        }

        string? token = null;
        foreach (var pair in cookieHeader.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0 && pair[..eq] == CookieName)
            {
                token = pair[(eq + 1)..];
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(token)) return false;
        var parts = token.Split('.');
        if (parts.Length != 3 || !long.TryParse(parts[0], out var expUnix)) return false;
        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expUnix) return false;

        byte[] actualSig;
        try { actualSig = Convert.FromHexString(parts[2]); }
        catch { return false; }

        var payloadBytes = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        lock (_authLock)
        {
            var expectedSig = HMACSHA256.HashData(_hmacKey, payloadBytes);
            return CryptographicOperations.FixedTimeEquals(expectedSig, actualSig);
        }
    }

    private static async Task<(string Method, string Target, Dictionary<string, string> Headers, string Body)?> ReadHttpRequestAsync(
        NetworkStream stream,
        CancellationToken ct)
    {
        var buf = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            var total = 0;
            var headerEnd = -1;
            while (total < 8192)
            {
                var n = await stream.ReadAsync(buf.AsMemory(total, 8192 - total), ct);
                if (n <= 0) return null;
                total += n;
                headerEnd = FindHeaderEnd(buf.AsSpan(0, total));
                if (headerEnd >= 0) break;
            }
            if (headerEnd < 0) return null;

            var headerText = Encoding.ASCII.GetString(buf, 0, headerEnd);
            var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return null;

            var reqLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (reqLine.Length < 2) return null;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 1; i < lines.Length; i++)
            {
                var colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                }
            }

            var bodyStart = headerEnd + 4;
            var contentLength = headers.TryGetValue("content-length", out var clStr) && int.TryParse(clStr, out var cl)
                ? Math.Clamp(cl, 0, 8192)
                : 0;

            while (total - bodyStart < contentLength)
            {
                var n = await stream.ReadAsync(buf.AsMemory(total, contentLength - (total - bodyStart)), ct);
                if (n <= 0) break;
                total += n;
            }

            var body = contentLength > 0
                ? Encoding.UTF8.GetString(buf, bodyStart, Math.Min(contentLength, total - bodyStart))
                : string.Empty;

            return (reqLine[0].ToUpperInvariant(), reqLine[1], headers, body);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> span)
    {
        for (var i = 0; i <= span.Length - 4; i++)
        {
            if (span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static Task WriteJsonAsync(NetworkStream stream, int statusCode, string json, string? extraHeader, CancellationToken ct) =>
        WriteResponseAsync(stream, statusCode, statusCode == 200 ? "OK" : "Error", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), extraHeader, ct);

    public static bool IsAllowedHostHeader(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("host", out var rawHost) || string.IsNullOrWhiteSpace(rawHost))
        {
            return false;
        }

        var hostOnly = ExtractHostWithoutPort(rawHost.Trim());
        if (string.Equals(hostOnly, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(hostOnly, out var ip) && IsAllowedClientAddress(ip);
    }

    public static bool IsAllowedSameOrigin(Dictionary<string, string> headers)
    {
        // Non-browser CLI/unit-test clients that omit Origin are permitted ONLY if Host passed IsAllowedHostHeader;
        // every browser POST and WebSocket upgrade attaches Origin, which must match Host!
        if (!headers.TryGetValue("origin", out var rawOrigin) || string.IsNullOrWhiteSpace(rawOrigin))
        {
            return true;
        }

        if (!headers.TryGetValue("host", out var rawHost) || string.IsNullOrWhiteSpace(rawHost))
        {
            return false;
        }

        if (!Uri.TryCreate(rawOrigin.Trim(), UriKind.Absolute, out var originUri) ||
            (originUri.Scheme != "http" && originUri.Scheme != "https"))
        {
            return false;
        }

        var expectedAuthority = rawHost.Trim();
        var actualAuthority = originUri.IsDefaultPort
            ? originUri.Host
            : $"{originUri.Host}:{originUri.Port}";

        return string.Equals(actualAuthority, expectedAuthority, StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractHostWithoutPort(string authority)
    {
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']');
            return close > 1 ? authority[1..close] : authority;
        }

        var colon = authority.LastIndexOf(':');
        return colon > 0 ? authority[..colon] : authority;
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string contentType,
        byte[] bodyBytes,
        string? extraHeader,
        CancellationToken ct)
    {
        var sb = new StringBuilder(460);
        sb.Append($"HTTP/1.1 {statusCode} {reason}\r\n");
        sb.Append($"Content-Type: {contentType}\r\n");
        sb.Append($"Content-Length: {bodyBytes.Length}\r\n");
        sb.Append("Connection: close\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        sb.Append("X-Frame-Options: DENY\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("Referrer-Policy: no-referrer\r\n");
        sb.Append("Permissions-Policy: camera=(), microphone=(), geolocation=()\r\n");
        sb.Append("Content-Security-Policy: default-src 'self'; img-src 'self' blob: data:; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self' ws: wss:; frame-ancestors 'none';\r\n");
        if (!string.IsNullOrWhiteSpace(extraHeader))
        {
            sb.Append(extraHeader).Append("\r\n");
        }
        sb.Append("\r\n");

        var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct);
        if (bodyBytes.Length > 0)
        {
            await stream.WriteAsync(bodyBytes, ct);
        }
        await stream.FlushAsync(ct);
    }

    private static string GenerateSixDigitPin() =>
        RandomNumberGenerator.GetInt32(100_000, 1_000_000).ToString("D6");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private const string MobileHtmlPage = """
<!DOCTYPE html>
<html lang="ko">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover,interactive-widget=resizes-content" />
<title>Kekodek Remote Console</title>
<style>
  :root { --bg:#090B10; --card:#121622; --sub:#181E2E; --line:#252D42; --fg:#ECEFF5; --muted:#8A94A8; --pri:#4F74F3; --ok:#22C55E; --warn:#F59E0B; --err:#EF4444; }
  * { box-sizing:border-box; -webkit-tap-highlight-color:transparent; }
  body { margin:0; font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Pretendard,sans-serif; background:var(--bg); color:var(--fg); padding:14px 14px 40px; max-width:920px; margin-inline:auto; overscroll-behavior:none; }
  .hdr { display:flex; align-items:center; justify-content:space-between; margin-bottom:14px; }
  .brand { display:flex; align-items:center; gap:9px; font-weight:700; font-size:16px; }
  .logo { width:28px; height:28px; display:grid; place-items:center; flex-shrink:0; }
  .pill { font-size:11px; padding:3px 9px; border-radius:99px; background:#1E293B; color:var(--muted); font-family:monospace; }
  .pill.ok { background:rgba(34,197,94,.16); color:#4ADE80; font-family:inherit; font-weight:600; }
  .pill.warn { background:rgba(245,158,11,.18); color:#FBBF24; font-family:inherit; font-weight:600; }
  .pill.err { background:rgba(239,68,68,.18); color:#F87171; font-family:inherit; font-weight:600; }
  .card { background:var(--card); border:1px solid var(--line); border-radius:14px; padding:14px; margin-bottom:12px; }
  .row { display:flex; align-items:center; justify-content:space-between; gap:8px; }
  .muted { color:var(--muted); font-size:12px; }
  .bar { height:8px; background:#0C0F17; border-radius:99px; overflow:hidden; margin-top:8px; }
  .fill { height:100%; background:var(--pri); transition:width .25s; }
  button { border:1px solid var(--line); background:var(--sub); color:var(--fg); border-radius:8px; padding:7px 11px; font-size:12px; font-weight:600; cursor:pointer; user-select:none; }
  button:active { opacity:.82; }
  button.pri { background:var(--pri); border-color:var(--pri); color:#fff; }
  button.scr { background:#1D2E52; border-color:#3B5998; color:#BFDBFE; }
  button.danger { color:#F87171; border-color:#452229; background:#241419; }
  button.active-mod { background:var(--pri); border-color:#93C5FD; color:#fff; box-shadow:0 0 0 1px rgba(147,197,253,.4); }
  input.pin { width:100%; background:#0D1018; border:1px solid var(--line); color:var(--fg); border-radius:10px; padding:11px 12px; font-size:18px; text-align:center; letter-spacing:6px; font-family:monospace; }
  input.search { width:100%; background:#0D1018; border:1px solid var(--line); color:var(--fg); border-radius:9px; padding:8px 11px; font-size:13px; margin-top:10px; }
  .folder-grp { margin-top:12px; }
  .folder-hdr { display:flex; align-items:center; justify-content:space-between; padding:6px 8px; border-radius:8px; cursor:pointer; user-select:none; color:var(--muted); font-weight:600; font-size:12.5px; }
  .folder-hdr:hover { background:rgba(255,255,255,.04); color:var(--fg); }
  .sub-grp { margin-left:14px; padding-left:10px; border-left:1px solid var(--line); margin-top:6px; }
  .node { background:var(--sub); border:1px solid var(--line); border-radius:11px; padding:11px; margin-top:7px; }
  .actions { display:flex; flex-wrap:wrap; gap:6px; margin-top:9px; }
  .dot { width:8px; height:8px; border-radius:50%; display:inline-block; margin-right:6px; }
  .modal { display:none; position:fixed; left:0; top:0; width:100%; height:100dvh; background:#07090E; z-index:80; flex-direction:column; overflow:hidden; }
  .mtop { display:flex; align-items:center; justify-content:space-between; gap:6px; padding:6px 10px; background:var(--card); border-bottom:1px solid var(--line); flex-shrink:0; }
  .mtop-title { font-size:12.5px; font-weight:700; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; max-width:36vw; }
  .mtop-btns { display:flex; align-items:center; gap:5px; flex-shrink:0; }
  .mtop-btns button { padding:5px 9px; font-size:11.5px; }
  .keybar { display:flex; gap:5px; overflow-x:auto; padding:6px 8px calc(6px + env(safe-area-inset-bottom, 0px)); background:var(--card); border-top:1px solid var(--line); flex-shrink:0; scrollbar-width:none; }
  .keybar::-webkit-scrollbar { display:none; }
  .modal.kb-open .keybar { padding-bottom:6px; border-top-color:#3B5998; background:#151B2B; }
  .keybar button { padding:6px 10px; font-family:'Cascadia Mono',Consolas,monospace; font-size:12px; flex-shrink:0; touch-action:manipulation; }
  .keybar .sep { width:1px; background:var(--line); margin:2px 2px; flex-shrink:0; }
  #termWrap { flex:1; min-height:80px; position:relative; overflow:hidden; background:#0B0D12; cursor:text; }
  #termCanvas { display:block; width:100%; height:100%; }
  .hidden-ime { position:fixed; left:50%; bottom:2px; width:1px; height:1px; opacity:.01; border:0; padding:0; margin:0; background:transparent; color:transparent; caret-color:transparent; font-size:16px; pointer-events:none; z-index:-1; }
  #screenWrap { flex:1; min-height:80px; overflow:hidden; background:#06080C; position:relative; touch-action:none; user-select:none; }
  #screenStage { position:absolute; left:0; top:0; transform-origin:0 0; }
  #screenCanvas { display:block; width:100%; height:100%; background:#0D1018; pointer-events:none; }
  #remoteCursor { position:absolute; left:50%; top:50%; width:20px; height:20px; pointer-events:none; z-index:4; filter:drop-shadow(0 1px 2px rgba(0,0,0,.85)); transform:translate(0,0); }
  #tapRipple { position:absolute; width:22px; height:22px; margin:-11px 0 0 -11px; border:2px solid #60A5FA; border-radius:50%; pointer-events:none; opacity:0; z-index:3; transition:transform .22s ease-out, opacity .22s ease-out; }
</style>
</head>
<body>
  <div class="hdr">
    <div class="brand">
      <div class="logo">
        <svg viewBox="0 0 64 64" width="26" height="26" fill="none">
          <rect x="6" y="8" width="52" height="48" rx="14" fill="#4F74F3"/>
          <path d="M 16.5 23.5 L 25.5 32.5 M 25.5 23.5 L 16.5 32.5" stroke="#FFFFFF" stroke-width="4.8" stroke-linecap="round"/>
          <path d="M 35.5 23 L 44.5 28 L 35.5 33" stroke="#60DAFF" stroke-width="5" stroke-linecap="round" stroke-linejoin="round"/>
          <line x1="27" y1="42" x2="46.5" y2="42" stroke="#FFFFFF" stroke-width="4.8" stroke-linecap="round"/>
        </svg>
      </div>
      <span>Kekodek Remote</span>
    </div>
    <span class="pill" id="hostBadge">Tailscale Guard</span>
  </div>

  <div class="card" id="loginCard">
    <div id="i18nLoginTitle" style="font-weight:600;margin-bottom:4px;">Tailscale 원격 콘솔 인증</div>
    <div id="i18nLoginSub" class="muted" style="margin-bottom:12px;">데스크톱 Kekodek 설정 화면에 표시된 6자리 PIN을 입력하세요.</div>
    <input class="pin" id="pinBox" type="password" inputmode="numeric" maxlength="6" placeholder="••••••" onkeydown="if(event.key==='Enter')doLogin()" />
    <div id="loginErr" style="color:#F87171;font-size:12px;margin-top:8px;display:none;"></div>
    <button id="i18nLoginBtn" class="pri" style="width:100%;margin-top:12px;padding:11px;" onclick="doLogin()">잠금 해제 및 연결</button>
  </div>

  <div id="appBody" style="display:none;">
    <div class="card">
      <div class="row">
        <div>
          <div class="muted"><span id="i18nCpuLbl">호스트 CPU 부하</span> <span class="pill ok" id="cpuHealth" style="margin-left:4px;">원활</span></div>
          <div style="font-size:16px;font-weight:700;margin-top:4px;" id="cpuTxt">CPU --%</div>
        </div>
        <div style="text-align:right;">
          <div class="muted"><span class="pill ok" id="ramHealth" style="margin-right:4px;">원활</span> <span id="i18nRamLbl">물리 메모리</span></div>
          <div style="font-size:14px;font-weight:600;margin-top:4px;" id="ramTxt">-- / -- GB</div>
        </div>
      </div>
      <div class="bar"><div class="fill" id="ramFill" style="width:0%"></div></div>
      <div class="actions" style="margin-top:12px;">
        <button id="i18nHostPs" class="pri" onclick="openTerm('__host_ps__','Host PowerShell')">호스트 PowerShell</button>
        <button class="danger" id="batchStopBtn" style="display:none;" onclick="sendPower('','batch-stop')">빠른 일괄 종료</button>
        <button id="i18nRefresh" onclick="refreshState()">새로고침</button>
      </div>
    </div>

    <div class="card">
      <div class="row">
        <div id="i18nTreeTitle" style="font-weight:600;font-size:13.5px;">연결 트리 (폴더별 호스트 · VM)</div>
        <span class="muted" id="nodeCountTxt"></span>
      </div>
      <input class="search" id="searchBox" type="search" placeholder="이름, 프로토콜, 주소 필터..." oninput="renderLastState()" />
      <div id="toast" class="muted" style="color:#4ADE80;margin-top:6px;display:none;"></div>
      <div id="treeRoot"></div>
    </div>
  </div>

  <!-- Interactive VT100/ANSI Terminal Modal (VisualViewport Keyboard-Docked) -->
  <div class="modal" id="termModal">
    <div class="mtop" onpointerdown="if(event.target.tagName==='BUTTON')event.preventDefault()">
      <strong class="mtop-title" id="termTitle">Terminal</strong>
      <div class="mtop-btns">
        <button id="termKbBtn" onclick="toggleTermKeyboard()">키보드 ⌨</button>
        <button id="i18nTermClose" class="danger" onclick="closeTerm()">닫기</button>
      </div>
    </div>
    <div id="termWrap" onclick="focusTermIme()">
      <canvas id="termCanvas"></canvas>
      <textarea class="hidden-ime" id="termIme" autocapitalize="off" autocomplete="off" autocorrect="off" spellcheck="false"></textarea>
    </div>
    <div class="keybar" id="termKeybar">
      <button id="ctrlModBtn" onclick="toggleTermMod('ctrl')">Ctrl</button>
      <button id="shiftModBtn" onclick="toggleTermMod('shift')">Shift</button>
      <button id="altModBtn" onclick="toggleTermMod('alt')">Alt</button>
      <div class="sep"></div>
      <button onclick="sendTermStr('\x1b')">Esc</button>
      <button onclick="sendTermTab()">Tab</button>
      <button onclick="sendTermStr('\x03')">Ctrl+C</button>
      <button onclick="sendTermStr('\x04')">Ctrl+D</button>
      <button onclick="sendTermArrow('A')">↑</button>
      <button onclick="sendTermArrow('B')">↓</button>
      <button onclick="sendTermArrow('D')">←</button>
      <button onclick="sendTermArrow('C')">→</button>
      <button onclick="sendTermStr('/')">/</button>
      <button onclick="sendTermStr('-')">-</button>
      <button onclick="sendTermStr('|')">|</button>
      <button onclick="sendTermStr('~')">~</button>
      <button id="i18nTermPaste" onclick="pasteToTerm()">붙여넣기</button>
    </div>
  </div>

  <!-- Live Windows / VM Remote Screen Modal (VisualViewport Keyboard-Docked + Trackpad/Touch + Zoom/Pan) -->
  <div class="modal" id="screenModal">
    <div class="mtop" onpointerdown="if(event.target.tagName==='BUTTON')event.preventDefault()">
      <strong class="mtop-title" id="screenTitle">Windows 화면 제어</strong>
      <div class="mtop-btns">
        <button id="ptrModeBtn" onclick="togglePointerMode()">트랙패드</button>
        <button id="rclickBtn" onclick="toggleRightClickMode()">우클릭</button>
        <button id="zoomBtn" onclick="toggleScreenZoom()">1x 맞춤</button>
        <button id="scrKbBtn" onclick="toggleScreenKeyboard()">키보드 ⌨</button>
        <button id="i18nScrClose" class="danger" onclick="closeScreen()">닫기</button>
      </div>
    </div>
    <div id="screenWrap">
      <div id="screenStage">
        <canvas id="screenCanvas" width="1280" height="800"></canvas>
        <div id="tapRipple"></div>
        <div id="remoteCursor">
          <svg width="20" height="20" viewBox="0 0 20 20" fill="none" xmlns="http://www.w3.org/2000/svg">
            <path d="M1.5 1.2L1.5 15.6L5.4 11.8L8.2 17.8L10.7 16.6L7.9 10.7L13.3 10.7L1.5 1.2Z" fill="#FFFFFF" stroke="#0B0F19" stroke-width="1.4" stroke-linejoin="round"/>
          </svg>
        </div>
      </div>
      <input class="hidden-ime" id="screenIme" type="text" autocapitalize="off" autocomplete="off" autocorrect="off" spellcheck="false" />
    </div>
    <div class="keybar" id="screenKeybar">
      <button id="winCtrlBtn" onclick="toggleWinMod('ctrl')">Ctrl</button>
      <button id="winShiftBtn" onclick="toggleWinMod('shift')">Shift</button>
      <button id="winAltBtn" onclick="toggleWinMod('alt')">Alt</button>
      <button id="winMetaBtn" onclick="toggleWinMod('win')">Win</button>
      <div class="sep"></div>
      <button id="i18nImeToggle" onclick="sendScreenKey('Hangul')">한/영</button>
      <button onclick="sendScreenKey('Escape')">Esc</button>
      <button onclick="sendScreenKey('Tab')">Tab</button>
      <button onclick="sendScreenKey('Backspace')">⌫</button>
      <button onclick="sendScreenKey('Enter')">Enter</button>
      <button onclick="sendScreenKey('ArrowLeft')">←</button>
      <button onclick="sendScreenKey('ArrowDown')">↓</button>
      <button onclick="sendScreenKey('ArrowUp')">↑</button>
      <button onclick="sendScreenKey('ArrowRight')">→</button>
      <div class="sep"></div>
      <button id="i18nScrPaste" onclick="pasteToScreen()">붙여넣기</button>
      <button id="i18nStartMenu" onclick="sendScreenDirectSpecial('Win')">시작 메뉴</button>
      <button onclick="sendScreenDirectSpecial('AltTab')">Alt+Tab</button>
      <button id="i18nTaskMgr" onclick="sendScreenDirectSpecial('TaskManager')">작업관리자</button>
      <button onclick="sendScreenDirectSpecial('CtrlAltDel')">Ctrl+Alt+Del</button>
    </div>
  </div>

<script>
const HOST_LANG = '__HOST_LANG__';
const M_I18N = {
  ko: { loginTitle:'Tailscale 원격 콘솔 인증', loginSub:'데스크톱 Kekodek 설정 화면에 표시된 6자리 PIN을 입력하세요.', loginBtn:'잠금 해제 및 연결', authFail:'인증 실패', cpu:'호스트 CPU 부하', ram:'물리 메모리', good:'원활', hostPs:'호스트 PowerShell', batchStop:'빠른 일괄 종료', refresh:'새로고침', treeTitle:'연결 트리 (폴더별 호스트 · VM)', searchPh:'이름, 프로토콜, 주소 필터...', kb:'키보드 ⌨', close:'닫기', paste:'붙여넣기', screenTitle:'Windows 화면 제어', trackpad:'트랙패드', directTouch:'직접 터치', rclick:'우클릭', rclickWait:'우클릭 대기', fit1x:'1x 맞춤', zoomSuffix:'x 확대', ime:'한/영', startMenu:'시작 메뉴', taskMgr:'작업관리자', openScreen:'화면 제어', openTerm:'터미널 열기', start:'기동', save:'상태 저장', restart:'재시작', shutdown:'정상 종료', totalFmt:'총 {0}개', sending:'명령 전달 중...', done:'완료', closed:'[세션 연결이 종료되었습니다]', streaming:'원격 Windows 세션을 준비 및 스트리밍 연결 중...' },
  en: { loginTitle:'Tailscale Remote Console Auth', loginSub:'Enter the 6-digit PIN shown in Desktop Kekodek Settings.', loginBtn:'Unlock & Connect', authFail:'Authentication failed', cpu:'Host CPU Load', ram:'Physical Memory', good:'Healthy', hostPs:'Host PowerShell', batchStop:'Batch Stop', refresh:'Refresh', treeTitle:'Connection Tree (Folders & Hosts)', searchPh:'Filter by name, protocol, address...', kb:'Keyboard ⌨', close:'Close', paste:'Paste', screenTitle:'Windows Screen Control', trackpad:'Trackpad', directTouch:'Direct Touch', rclick:'Right Click', rclickWait:'R-Click Armed', fit1x:'1x Fit', zoomSuffix:'x Zoom', ime:'IME', startMenu:'Start Menu', taskMgr:'Task Mgr', openScreen:'Screen', openTerm:'Terminal', start:'Start', save:'Save State', restart:'Restart', shutdown:'Shut Down', totalFmt:'{0} total', sending:'Sending command...', done:'Done', closed:'[Session disconnected]', streaming:'Preparing & streaming remote Windows session...' },
  ja: { loginTitle:'Tailscale リモートコンソール認証', loginSub:'デスクトップ Kekodek 設定画面の6桁 PIN を入力してください。', loginBtn:'ロック解除して接続', authFail:'認証失敗', cpu:'ホスト CPU 負荷', ram:'物理メモリ', good:'良好', hostPs:'ホスト PowerShell', batchStop:'一括停止', refresh:'更新', treeTitle:'接続ツリー (フォルダ・ホスト)', searchPh:'名前・プロトコル・アドレス検索...', kb:'キーボード ⌨', close:'閉じる', paste:'貼り付け', screenTitle:'Windows 画面制御', trackpad:'トラックパッド', directTouch:'直接タッチ', rclick:'右クリック', rclickWait:'右クリック待機', fit1x:'1x 全体', zoomSuffix:'x 拡大', ime:'かな/英', startMenu:'スタート', taskMgr:'タスク管理', openScreen:'画面制御', openTerm:'ターミナル', start:'起動', save:'状態保存', restart:'再起動', shutdown:'シャットダウン', totalFmt:'計 {0} 件', sending:'送信中...', done:'完了', closed:'[セッションが切断されました]', streaming:'リモート Windows セッションを接続中...' },
  zh: { loginTitle:'Tailscale 远程控制台认证', loginSub:'请输入桌面端 Kekodek 设置页面显示的 6 位 PIN。', loginBtn:'解锁并连接', authFail:'认证失败', cpu:'宿主机 CPU 负载', ram:'物理内存', good:'良好', hostPs:'宿主机 PowerShell', batchStop:'快速批量停止', refresh:'刷新', treeTitle:'连接树（文件夹与主机）', searchPh:'按名称、协议、地址筛选...', kb:'键盘 ⌨', close:'关闭', paste:'粘贴', screenTitle:'Windows 屏幕控制', trackpad:'触控板', directTouch:'直接触控', rclick:'右键', rclickWait:'等待右键', fit1x:'1x 适配', zoomSuffix:'x 缩放', ime:'中/英', startMenu:'开始菜单', taskMgr:'任务管理器', openScreen:'屏幕控制', openTerm:'打开终端', start:'启动', save:'保存状态', restart:'重启', shutdown:'正常关机', totalFmt:'共 {0} 项', sending:'正在发送命令...', done:'完成', closed:'[会话已断开]', streaming:'正在准备并连接远程 Windows 会话...' }
};
const activeLang = M_I18N[HOST_LANG] ? HOST_LANG : ((navigator.language || 'en').slice(0, 2) in M_I18N ? (navigator.language || 'en').slice(0, 2) : 'en');
const L = M_I18N[activeLang] || M_I18N.en;
document.documentElement.lang = activeLang;
document.getElementById('i18nLoginTitle').textContent = L.loginTitle;
document.getElementById('i18nLoginSub').textContent = L.loginSub;
document.getElementById('i18nLoginBtn').textContent = L.loginBtn;
document.getElementById('i18nCpuLbl').textContent = L.cpu;
document.getElementById('i18nRamLbl').textContent = L.ram;
document.getElementById('cpuHealth').textContent = L.good;
document.getElementById('ramHealth').textContent = L.good;
document.getElementById('i18nHostPs').textContent = L.hostPs;
document.getElementById('batchStopBtn').textContent = L.batchStop;
document.getElementById('i18nRefresh').textContent = L.refresh;
document.getElementById('i18nTreeTitle').textContent = L.treeTitle;
document.getElementById('searchBox').placeholder = L.searchPh;
document.getElementById('termKbBtn').textContent = L.kb;
document.getElementById('scrKbBtn').textContent = L.kb;
document.getElementById('i18nTermClose').textContent = L.close;
document.getElementById('i18nScrClose').textContent = L.close;
document.getElementById('i18nTermPaste').textContent = L.paste;
document.getElementById('i18nScrPaste').textContent = L.paste;
document.getElementById('screenTitle').textContent = L.screenTitle;
document.getElementById('rclickBtn').textContent = L.rclick;
document.getElementById('zoomBtn').textContent = L.fit1x;
document.getElementById('i18nImeToggle').textContent = L.ime;
document.getElementById('i18nStartMenu').textContent = L.startMenu;
document.getElementById('i18nTaskMgr').textContent = L.taskMgr;

let pollTimer = null, lastState = null;
const collapsedFolders = new Set();
const enc = new TextEncoder();
const dec = new TextDecoder('utf-8', { fatal: false });

function applyHealthPill(el, text) {
  el.textContent = text || L.good;
  const high = ['혼잡','High Load','高負荷','高负载'].includes(text);
  const mod = ['보통','Moderate','普通','适中'].includes(text);
  el.className = 'pill ' + (high ? 'err' : (mod ? 'warn' : 'ok'));
}

async function doLogin() {
  const pin = document.getElementById('pinBox').value;
  const r = await fetch('/api/auth', { method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify({pin}) });
  const j = await r.json();
  if (!r.ok) {
    const el = document.getElementById('loginErr');
    el.textContent = j.error || L.authFail;
    el.style.display = 'block';
    return;
  }
  document.getElementById('loginCard').style.display = 'none';
  document.getElementById('appBody').style.display = 'block';
  await refreshState();
  pollTimer = setInterval(refreshState, 3500);
}

async function refreshState() {
  const r = await fetch('/api/state');
  if (r.status === 401) {
    clearInterval(pollTimer);
    document.getElementById('appBody').style.display = 'none';
    document.getElementById('loginCard').style.display = 'block';
    return;
  }
  if (!r.ok) return;
  lastState = await r.json();
  renderLastState();
}

function matchesFilter(node, q) {
  if (!q) return true;
  return (node.name && node.name.toLowerCase().includes(q)) ||
         (node.protocol && node.protocol.toLowerCase().includes(q)) ||
         (node.detailText && node.detailText.toLowerCase().includes(q));
}

function buildNodeCard(n) {
  const div = document.createElement('div');
  div.className = 'node';
  const dotCol = n.isRunning ? '#22C55E' : (n.isManagedRuntime ? '#64748B' : '#4F74F3');
  const top = document.createElement('div');
  top.className = 'row';
  const left = document.createElement('div');
  left.innerHTML = `<span class="dot" style="background:${dotCol}"></span><strong></strong> <span class="muted"></span>`;
  left.querySelector('strong').textContent = n.name;
  left.querySelector('.muted').textContent = `· ${n.protocol}`;
  const right = document.createElement('span');
  right.className = 'pill';
  right.textContent = n.metricText && n.metricText !== '—' ? `${n.stateText} · ${n.metricText}` : n.stateText;
  top.append(left, right);
  div.appendChild(top);

  const acts = document.createElement('div');
  acts.className = 'actions';
  if (n.canOpenScreen) {
    const sb = document.createElement('button');
    sb.className = 'scr';
    sb.textContent = L.openScreen;
    sb.onclick = () => openScreen(n.id, n.name);
    acts.appendChild(sb);
  }
  if (n.canOpenTerminal) {
    const tb = document.createElement('button');
    tb.className = 'pri';
    tb.textContent = L.openTerm;
    tb.onclick = () => openTerm(n.id, n.name);
    acts.appendChild(tb);
  }
  if (n.isManagedRuntime) {
    if (!n.isRunning) {
      const b = document.createElement('button');
      b.textContent = L.start;
      b.onclick = () => sendPower(n.id, 'start');
      acts.appendChild(b);
    } else {
      for (const [act, lbl, cls] of [['save',L.save,''],['restart',L.restart,''],['shutdown',L.shutdown,'danger']]) {
        const b = document.createElement('button');
        if (cls) b.className = cls;
        b.textContent = lbl;
        b.onclick = () => sendPower(n.id, act);
        acts.appendChild(b);
      }
    }
  }
  if (acts.childNodes.length > 0) div.appendChild(acts);
  return div;
}

function renderFolderGroup(folder, q, isSub) {
  const items = (folder.items || []).filter(n => matchesFilter(n, q));
  const subEls = [];
  for (const sub of (folder.subFolders || [])) {
    const el = renderFolderGroup(sub, q, true);
    if (el) subEls.push(el);
  }
  if (q && items.length === 0 && subEls.length === 0) return null;

  const wrap = document.createElement('div');
  wrap.className = isSub ? 'sub-grp' : 'folder-grp';
  const totalCount = items.length + (folder.subFolders || []).reduce((a, s) => a + (s.items || []).filter(n => matchesFilter(n, q)).length, 0);
  const isCollapsed = !q && collapsedFolders.has(folder.id);

  const hdr = document.createElement('div');
  hdr.className = 'folder-hdr';
  const titleSpan = document.createElement('span');
  titleSpan.textContent = (isSub ? '📁 ' : '') + folder.name;
  const metaSpan = document.createElement('span');
  metaSpan.textContent = `${totalCount}  ${isCollapsed ? '▸' : '▾'}`;
  hdr.append(titleSpan, metaSpan);
  hdr.onclick = () => {
    if (collapsedFolders.has(folder.id)) collapsedFolders.delete(folder.id);
    else collapsedFolders.add(folder.id);
    renderLastState();
  };
  wrap.appendChild(hdr);

  if (!isCollapsed) {
    for (const n of items) wrap.appendChild(buildNodeCard(n));
    for (const se of subEls) wrap.appendChild(se);
  }
  return wrap;
}

function renderLastState() {
  if (!lastState) return;
  const s = lastState;
  document.getElementById('hostBadge').textContent = s.hostName;
  document.getElementById('cpuTxt').textContent = s.cpuSummary;
  document.getElementById('ramTxt').textContent = s.ramSummary;
  applyHealthPill(document.getElementById('cpuHealth'), s.cpuHealthText);
  applyHealthPill(document.getElementById('ramHealth'), s.ramHealthText);
  document.getElementById('ramFill').style.width = Math.min(100, Math.max(0, s.ramPercent)) + '%';
  document.getElementById('batchStopBtn').style.display = s.hasBatchStopTargets ? 'inline-block' : 'none';
  document.getElementById('nodeCountTxt').textContent = L.totalFmt.replace('{0}', String((s.nodes || []).length));

  const q = (document.getElementById('searchBox').value || '').trim().toLowerCase();
  const root = document.getElementById('treeRoot');
  root.innerHTML = '';
  if (s.folders && s.folders.length > 0) {
    for (const f of s.folders) {
      const el = renderFolderGroup(f, q, false);
      if (el) root.appendChild(el);
    }
  } else {
    for (const n of (s.nodes || []).filter(x => matchesFilter(x, q))) root.appendChild(buildNodeCard(n));
  }
}

async function sendPower(id, action) {
  const toast = document.getElementById('toast');
  toast.textContent = L.sending;
  toast.style.display = 'block';
  const r = await fetch('/api/power', {
    method:'POST',
    headers:{'Content-Type':'application/json','X-Kekodek-Request':'1'},
    body:JSON.stringify({id, action})
  });
  const j = await r.json();
  toast.textContent = j.message || L.done;
  await refreshState();
  setTimeout(() => { toast.style.display = 'none'; }, 3000);
}

/* ==================== REAL INTERACTIVE VT100/ANSI CANVAS TERMINAL ==================== */
const PALETTE16 = ['#0B0D12','#EF4444','#22C55E','#F59E0B','#4F74F3','#C084FC','#22D3EE','#E2E8F0','#64748B','#F87171','#4ADE80','#FBBF24','#93C5FD','#D8B4FE','#67E8F9','#FFFFFF'];
function color256(idx) {
  if (idx < 16) return PALETTE16[idx];
  if (idx < 232) {
    const n = idx - 16, r = Math.floor(n / 36), g = Math.floor((n % 36) / 6), b = n % 6;
    const v = c => c === 0 ? 0 : 55 + c * 40;
    return `rgb(${v(r)},${v(g)},${v(b)})`;
  }
  const gray = 8 + (idx - 232) * 10;
  return `rgb(${gray},${gray},${gray})`;
}

class VtTerm {
  constructor(cols, rows) {
    this.fgDef = '#E5E9F0'; this.bgDef = '#0B0D12';
    this.reset(cols, rows);
  }
  makeGrid(c, r) {
    const g = new Array(r);
    for (let y = 0; y < r; y++) g[y] = this.makeRow(c);
    return g;
  }
  makeRow(c) {
    const row = new Array(c);
    for (let x = 0; x < c; x++) row[x] = { ch:' ', fg:this.fgDef, bg:this.bgDef, b:false };
    return row;
  }
  reset(cols, rows) {
    this.cols = cols; this.rows = rows;
    this.mainGrid = this.makeGrid(cols, rows);
    this.altGrid = this.makeGrid(cols, rows);
    this.grid = this.mainGrid;
    this.cx = 0; this.cy = 0; this.savedX = 0; this.savedY = 0;
    this.fg = this.fgDef; this.bg = this.bgDef; this.bold = false; this.inv = false;
    this.scrollTop = 0; this.scrollBot = rows - 1;
    this.state = 0; this.csi = ''; this.osc = '';
  }
  resize(cols, rows) {
    if (cols === this.cols && rows === this.rows) return;
    const isAlt = this.grid === this.altGrid;
    const shiftMain = !isAlt && this.cy >= rows ? (this.cy - rows + 1) : 0;
    const copyGrid = (old, yOff) => {
      const ng = this.makeGrid(cols, rows);
      const mr = Math.min(rows, Math.max(0, old.length - yOff)), mc = Math.min(cols, old[0]?.length || 0);
      for (let y = 0; y < mr; y++) for (let x = 0; x < mc; x++) ng[y][x] = old[y + yOff][x];
      return ng;
    };
    this.mainGrid = copyGrid(this.mainGrid, shiftMain);
    this.altGrid = copyGrid(this.altGrid, 0);
    this.grid = isAlt ? this.altGrid : this.mainGrid;
    this.cols = cols; this.rows = rows;
    this.scrollTop = 0; this.scrollBot = rows - 1;
    this.cx = Math.min(this.cx, cols - 1);
    this.cy = Math.max(0, Math.min(this.cy - (isAlt ? 0 : shiftMain), rows - 1));
  }
  scrollUp() {
    this.grid.splice(this.scrollTop, 1);
    this.grid.splice(this.scrollBot, 0, this.makeRow(this.cols));
  }
  scrollDown() {
    this.grid.splice(this.scrollBot, 1);
    this.grid.splice(this.scrollTop, 0, this.makeRow(this.cols));
  }
  putChar(ch) {
    const w = ch.charCodeAt(0) > 0x2E80 ? 2 : 1;
    if (this.cx + w > this.cols) { this.cx = 0; this.lineFeed(); }
    const fg = this.inv ? this.bg : this.fg;
    const bg = this.inv ? this.fg : this.bg;
    this.grid[this.cy][this.cx] = { ch, fg, bg, b:this.bold };
    if (w === 2 && this.cx + 1 < this.cols) this.grid[this.cy][this.cx + 1] = { ch:'', fg, bg, b:this.bold };
    this.cx = Math.min(this.cols, this.cx + w);
  }
  lineFeed() {
    if (this.cy === this.scrollBot) this.scrollUp();
    else if (this.cy < this.rows - 1) this.cy++;
  }
  feed(str) {
    for (let i = 0; i < str.length; i++) {
      const ch = str[i], code = ch.charCodeAt(0);
      if (this.state === 0) {
        if (code === 27) { this.state = 1; continue; }
        if (ch === '\r') { this.cx = 0; continue; }
        if (ch === '\n' || code === 11 || code === 12) { this.lineFeed(); continue; }
        if (code === 8) { if (this.cx > 0) this.cx--; continue; }
        if (ch === '\t') { this.cx = Math.min(this.cols - 1, (Math.floor(this.cx / 8) + 1) * 8); continue; }
        if (code < 32) continue;
        this.putChar(ch);
      } else if (this.state === 1) {
        if (ch === '[') { this.state = 2; this.csi = ''; }
        else if (ch === ']') { this.state = 3; this.osc = ''; }
        else if (ch === 'M') { if (this.cy === this.scrollTop) this.scrollDown(); else if (this.cy > 0) this.cy--; this.state = 0; }
        else if (ch === '7') { this.savedX = this.cx; this.savedY = this.cy; this.state = 0; }
        else if (ch === '8') { this.cx = this.savedX; this.cy = this.savedY; this.state = 0; }
        else if (ch === '(' || ch === ')') { i++; this.state = 0; }
        else { this.state = 0; }
      } else if (this.state === 2) {
        if (code >= 0x40 && code <= 0x7E) { this.execCsi(this.csi, ch); this.state = 0; }
        else if (this.csi.length < 64) this.csi += ch;
        else this.state = 0;
      } else if (this.state === 3) {
        if (code === 7) this.state = 0;
        else if (code === 27 && str[i + 1] === '\\') { i++; this.state = 0; }
      }
    }
  }
  execCsi(raw, cmd) {
    const priv = raw.startsWith('?');
    const clean = priv ? raw.slice(1) : raw;
    const parts = clean.length ? clean.split(';').map(x => parseInt(x || '0', 10)) : [0];
    const p0 = parts[0] || 0, p1 = parts[1] || 0;
    if (priv) {
      if ((p0 === 1049 || p0 === 47 || p0 === 1047) && cmd === 'h') {
        this.savedX = this.cx; this.savedY = this.cy;
        this.altGrid = this.makeGrid(this.cols, this.rows);
        this.grid = this.altGrid; this.cx = 0; this.cy = 0;
      } else if ((p0 === 1049 || p0 === 47 || p0 === 1047) && cmd === 'l') {
        this.grid = this.mainGrid;
        this.cx = Math.min(this.cols - 1, this.savedX); this.cy = Math.min(this.rows - 1, this.savedY);
      }
      return;
    }
    switch (cmd) {
      case 'A': this.cy = Math.max(0, this.cy - Math.max(1, p0)); break;
      case 'B': this.cy = Math.min(this.rows - 1, this.cy + Math.max(1, p0)); break;
      case 'C': this.cx = Math.min(this.cols - 1, this.cx + Math.max(1, p0)); break;
      case 'D': this.cx = Math.max(0, this.cx - Math.max(1, p0)); break;
      case 'G': this.cx = Math.min(this.cols - 1, Math.max(0, (p0 || 1) - 1)); break;
      case 'd': this.cy = Math.min(this.rows - 1, Math.max(0, (p0 || 1) - 1)); break;
      case 'H': case 'f':
        this.cy = Math.min(this.rows - 1, Math.max(0, (p0 || 1) - 1));
        this.cx = Math.min(this.cols - 1, Math.max(0, (p1 || 1) - 1));
        break;
      case 'J':
        if (p0 === 2 || p0 === 3) { for (let y = 0; y < this.rows; y++) this.grid[y] = this.makeRow(this.cols); }
        else if (p0 === 0) {
          for (let x = this.cx; x < this.cols; x++) this.grid[this.cy][x] = { ch:' ', fg:this.fgDef, bg:this.bgDef, b:false };
          for (let y = this.cy + 1; y < this.rows; y++) this.grid[y] = this.makeRow(this.cols);
        }
        break;
      case 'K':
        if (p0 === 0) for (let x = Math.min(this.cx, this.cols - 1); x < this.cols; x++) this.grid[this.cy][x] = { ch:' ', fg:this.fgDef, bg:this.bgDef, b:false };
        else if (p0 === 1) for (let x = 0; x <= Math.min(this.cx, this.cols - 1); x++) this.grid[this.cy][x] = { ch:' ', fg:this.fgDef, bg:this.bgDef, b:false };
        else if (p0 === 2) this.grid[this.cy] = this.makeRow(this.cols);
        break;
      case 'P': {
        const cnt = Math.max(1, p0);
        this.grid[this.cy].splice(this.cx, cnt);
        while (this.grid[this.cy].length < this.cols) this.grid[this.cy].push({ ch:' ', fg:this.fgDef, bg:this.bgDef, b:false });
        break;
      }
      case 'r':
        this.scrollTop = Math.max(0, (p0 || 1) - 1);
        this.scrollBot = Math.min(this.rows - 1, (p1 || this.rows) - 1);
        this.cx = 0; this.cy = 0;
        break;
      case 'm': this.execSgr(parts); break;
    }
  }
  execSgr(ps) {
    for (let i = 0; i < ps.length; i++) {
      const p = ps[i];
      if (p === 0) { this.fg = this.fgDef; this.bg = this.bgDef; this.bold = false; this.inv = false; }
      else if (p === 1) this.bold = true;
      else if (p === 22) this.bold = false;
      else if (p === 7) this.inv = true;
      else if (p === 27) this.inv = false;
      else if (p >= 30 && p <= 37) this.fg = PALETTE16[p - 30 + (this.bold ? 8 : 0)];
      else if (p === 39) this.fg = this.fgDef;
      else if (p >= 40 && p <= 47) this.bg = PALETTE16[p - 40];
      else if (p === 49) this.bg = this.bgDef;
      else if (p >= 90 && p <= 97) this.fg = PALETTE16[p - 90 + 8];
      else if (p >= 100 && p <= 107) this.bg = PALETTE16[p - 100 + 8];
      else if ((p === 38 || p === 48) && ps[i + 1] === 5 && ps[i + 2] !== undefined) {
        const col = color256(ps[i + 2]); if (p === 38) this.fg = col; else this.bg = col; i += 2;
      } else if ((p === 38 || p === 48) && ps[i + 1] === 2 && ps[i + 4] !== undefined) {
        const col = `rgb(${ps[i+2]},${ps[i+3]},${ps[i+4]})`; if (p === 38) this.fg = col; else this.bg = col; i += 4;
      }
    }
  }
}

/* ==================== VISUAL VIEWPORT KEYBOARD DOCKING (RIDES FLUSH ABOVE SOFT KEYBOARD!) ==================== */
for (const kbId of ['termKeybar', 'screenKeybar']) {
  document.getElementById(kbId).addEventListener('pointerdown', e => e.preventDefault());
}

let maxObservedViewportH = window.innerHeight || 700;
let wasSoftKeyboardOpen = false;

function isAnyModalOpen() {
  return document.getElementById('termModal').style.display === 'flex' ||
         document.getElementById('screenModal').style.display === 'flex';
}

function syncModalVisualViewport() {
  const vv = window.visualViewport;
  const vw = vv ? Math.round(vv.width) : window.innerWidth;
  const vh = vv ? Math.round(vv.height) : window.innerHeight;
  const vtop = vv ? Math.round(vv.offsetTop) : 0;
  const vleft = vv ? Math.round(vv.offsetLeft) : 0;

  if (vh > maxObservedViewportH) maxObservedViewportH = vh;
  const kbOpen = (maxObservedViewportH - vh) > 105;

  const tm = document.getElementById('termModal');
  const sm = document.getElementById('screenModal');

  if (tm.style.display === 'flex') {
    tm.style.left = vleft + 'px';
    tm.style.top = vtop + 'px';
    tm.style.width = vw + 'px';
    tm.style.height = vh + 'px';
    tm.classList.toggle('kb-open', kbOpen);
    document.getElementById('termKbBtn').classList.toggle('active-mod', kbOpen);
    measureAndFitTerm();
  }

  if (sm.style.display === 'flex') {
    sm.style.left = vleft + 'px';
    sm.style.top = vtop + 'px';
    sm.style.width = vw + 'px';
    sm.style.height = vh + 'px';
    sm.classList.toggle('kb-open', kbOpen);
    document.getElementById('scrKbBtn').classList.toggle('active-mod', kbOpen);
    if (kbOpen && !wasSoftKeyboardOpen && zoomScale > 1.02) {
      centerPanOnCursor();
    }
    layoutScreenStage();
  }

  wasSoftKeyboardOpen = kbOpen;
}

if (window.visualViewport) {
  window.visualViewport.addEventListener('resize', syncModalVisualViewport);
  window.visualViewport.addEventListener('scroll', syncModalVisualViewport);
}
window.addEventListener('orientationchange', () => {
  maxObservedViewportH = 0;
  setTimeout(() => { maxObservedViewportH = window.visualViewport ? Math.round(window.visualViewport.height) : window.innerHeight; syncModalVisualViewport(); }, 180);
});
window.addEventListener('resize', syncModalVisualViewport);

/* ==================== TERMINAL STICKY MODIFIERS & SENTINEL-SPACE MOBILE IME ==================== */
let termWs = null, vt = null, termDirty = false, termComposing = false;
let termMods = { ctrl: false, shift: false, alt: false };
const termCanvas = document.getElementById('termCanvas');
const termCtx = termCanvas.getContext('2d');
const termIme = document.getElementById('termIme');
let cellW = 8, cellH = 17;

function resetSentinel(el) {
  el.value = ' ';
  try { el.setSelectionRange(1, 1); } catch { }
}

function measureAndFitTerm() {
  const wrap = document.getElementById('termWrap');
  const w = wrap.clientWidth || 360, h = wrap.clientHeight || 320;
  const dpr = window.devicePixelRatio || 1;
  termCanvas.width = Math.floor(w * dpr);
  termCanvas.height = Math.floor(h * dpr);
  termCtx.setTransform(dpr, 0, 0, dpr, 0, 0);
  const fontPx = w < 520 ? 12.5 : 13.5;
  termCtx.font = `${fontPx}px "Cascadia Mono",Consolas,Menlo,monospace`;
  cellW = Math.max(6.5, termCtx.measureText('M').width);
  cellH = Math.ceil(fontPx * 1.38);
  const cols = Math.max(24, Math.floor((w - 10) / cellW));
  const rows = Math.max(6, Math.floor((h - 10) / cellH));
  if (!vt) vt = new VtTerm(cols, rows);
  else vt.resize(cols, rows);
  if (termWs && termWs.readyState === 1) termWs.send(`\x01RESIZE:${cols},${rows}`);
  paintTerm();
}

function paintTerm() {
  termDirty = false;
  if (!vt) return;
  const wrap = document.getElementById('termWrap');
  termCtx.fillStyle = '#0B0D12';
  termCtx.fillRect(0, 0, wrap.clientWidth, wrap.clientHeight);
  const fontPx = (wrap.clientWidth || 360) < 520 ? 12.5 : 13.5;
  termCtx.textBaseline = 'top';
  for (let y = 0; y < vt.rows; y++) {
    const row = vt.grid[y], py = 5 + y * cellH;
    for (let x = 0; x < vt.cols; x++) {
      const cell = row[x], px = 5 + x * cellW;
      if (cell.bg !== '#0B0D12') {
        termCtx.fillStyle = cell.bg;
        termCtx.fillRect(px, py, Math.ceil(cellW + 0.5), cellH);
      }
      if (cell.ch && cell.ch !== ' ') {
        termCtx.font = `${cell.b ? 'bold ' : ''}${fontPx}px "Cascadia Mono",Consolas,Menlo,monospace`;
        termCtx.fillStyle = cell.fg;
        termCtx.fillText(cell.ch, px, py + 1);
      }
    }
  }
  const curX = 5 + Math.min(vt.cx, vt.cols - 1) * cellW, curY = 5 + vt.cy * cellH;
  termCtx.fillStyle = 'rgba(79,116,243,0.75)';
  termCtx.fillRect(curX, curY, cellW, cellH);
}

function requestTermPaint() {
  if (!termDirty) { termDirty = true; requestAnimationFrame(paintTerm); }
}

function focusTermIme() {
  resetSentinel(termIme);
  termIme.focus({ preventScroll: true });
}

function toggleTermKeyboard() {
  if (document.activeElement === termIme && wasSoftKeyboardOpen) termIme.blur();
  else focusTermIme();
}

function syncTermModButtons() {
  document.getElementById('ctrlModBtn').classList.toggle('active-mod', termMods.ctrl);
  document.getElementById('shiftModBtn').classList.toggle('active-mod', termMods.shift);
  document.getElementById('altModBtn').classList.toggle('active-mod', termMods.alt);
}

function toggleTermMod(mod) {
  termMods[mod] = !termMods[mod];
  syncTermModButtons();
}

function clearTermMods() {
  if (termMods.ctrl || termMods.shift || termMods.alt) {
    termMods = { ctrl: false, shift: false, alt: false };
    syncTermModButtons();
  }
}

function sendTermTab() {
  const seq = termMods.shift ? '\x1b[Z' : '\t';
  clearTermMods();
  if (termWs && termWs.readyState === 1) termWs.send(enc.encode(seq));
}

function sendTermArrow(dir) {
  let modCode = 1 + (termMods.shift ? 1 : 0) + (termMods.alt ? 2 : 0) + (termMods.ctrl ? 4 : 0);
  const seq = modCode > 1 ? `\x1b[1;${modCode}${dir}` : `\x1b[${dir}`;
  clearTermMods();
  if (termWs && termWs.readyState === 1) termWs.send(enc.encode(seq));
}

function sendTermStr(str) {
  if (!termWs || termWs.readyState !== 1 || !str) return;
  if (str.length === 1) {
    if (termMods.shift) str = str.toUpperCase();
    if (termMods.ctrl) {
      const c = str.toUpperCase().charCodeAt(0);
      if (c >= 64 && c <= 95) str = String.fromCharCode(c - 64);
    }
    if (termMods.alt) str = '\x1b' + str;
  }
  clearTermMods();
  termWs.send(enc.encode(str));
}

termIme.addEventListener('compositionstart', () => { termComposing = true; });
termIme.addEventListener('compositionend', e => {
  termComposing = false;
  if (e.data) sendTermStr(e.data);
  resetSentinel(termIme);
});
termIme.addEventListener('input', () => {
  if (termComposing) return;
  const val = termIme.value;
  if (val.length === 0) {
    sendTermStr('\x7f');
    resetSentinel(termIme);
    return;
  }
  const added = val.startsWith(' ') ? val.slice(1) : val;
  if (added) sendTermStr(added);
  resetSentinel(termIme);
});
termIme.addEventListener('keydown', e => {
  if (termComposing) return;
  if (e.ctrlKey && !e.altKey && !e.metaKey && e.key.length === 1) {
    const c = e.key.toUpperCase().charCodeAt(0);
    if (c >= 65 && c <= 90) {
      if (e.key.toLowerCase() === 'v') return;
      e.preventDefault();
      sendTermStr(String.fromCharCode(c - 64));
      return;
    }
  }
  const map = {
    Enter:'\r', Backspace:'\x7f', Tab:'\t', Escape:'\x1b',
    ArrowUp:'\x1b[A', ArrowDown:'\x1b[B', ArrowRight:'\x1b[C', ArrowLeft:'\x1b[D',
    Home:'\x1b[H', End:'\x1b[F', Delete:'\x1b[3~', PageUp:'\x1b[5~', PageDown:'\x1b[6~'
  };
  if (map[e.key]) {
    e.preventDefault();
    if (e.key === 'Tab' && (e.shiftKey || termMods.shift)) { sendTermTab(); resetSentinel(termIme); return; }
    sendTermStr(map[e.key]);
    resetSentinel(termIme);
  }
});
termIme.addEventListener('paste', e => {
  const txt = e.clipboardData?.getData('text');
  if (txt) { e.preventDefault(); sendTermStr(txt); resetSentinel(termIme); }
});

async function pasteToTerm() {
  try {
    const txt = await navigator.clipboard.readText();
    if (txt) sendTermStr(txt);
  } catch { }
}

function openTerm(id, title) {
  document.getElementById('termTitle').textContent = title;
  document.getElementById('termModal').style.display = 'flex';
  document.body.style.overflow = 'hidden';
  vt = null;
  clearTermMods();
  syncModalVisualViewport();
  const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
  termWs = new WebSocket(`${proto}//${location.host}/ws/term?id=${encodeURIComponent(id)}`);
  termWs.binaryType = 'arraybuffer';
  termWs.onopen = () => { measureAndFitTerm(); };
  termWs.onmessage = ev => {
    const text = typeof ev.data === 'string' ? ev.data : dec.decode(ev.data, { stream: true });
    vt.feed(text);
    requestTermPaint();
  };
  termWs.onclose = () => { if (vt) { vt.feed(`\r\n\x1b[90m${L.closed}\x1b[0m\r\n`); requestTermPaint(); } };
}

function closeTerm() {
  if (termWs) { termWs.close(); termWs = null; }
  termIme.blur();
  document.getElementById('termModal').style.display = 'none';
  if (!isAnyModalOpen()) document.body.style.overflow = '';
}

/* ==================== LIVE WINDOWS / RDP MOBILE SCREEN CONTROLLER ==================== */
const isCoarsePointer = window.matchMedia && window.matchMedia('(pointer: coarse)').matches;
let screenWs = null, rightClickMode = false, trackpadMode = isCoarsePointer;
let cursorNormX = 0.5, cursorNormY = 0.5;
let zoomScale = 1.0, panX = 0, panY = 0;
let scrComposing = false;
let winMods = { ctrl: false, shift: false, alt: false, win: false };

const screenWrap = document.getElementById('screenWrap');
const screenStage = document.getElementById('screenStage');
const screenCanvas = document.getElementById('screenCanvas');
const screenCtx = screenCanvas.getContext('2d');
const remoteCursor = document.getElementById('remoteCursor');
const tapRipple = document.getElementById('tapRipple');
const screenIme = document.getElementById('screenIme');

function syncPointerModeButton() {
  const b = document.getElementById('ptrModeBtn');
  b.textContent = trackpadMode ? L.trackpad : L.directTouch;
  b.classList.toggle('scr', trackpadMode);
}
syncPointerModeButton();

function togglePointerMode() {
  trackpadMode = !trackpadMode;
  syncPointerModeButton();
}

function updateCursorVisual(showRipple = false) {
  remoteCursor.style.left = (cursorNormX * 100) + '%';
  remoteCursor.style.top = (cursorNormY * 100) + '%';
  if (showRipple) {
    tapRipple.style.transition = 'none';
    tapRipple.style.left = (cursorNormX * 100) + '%';
    tapRipple.style.top = (cursorNormY * 100) + '%';
    tapRipple.style.transform = 'scale(0.45)';
    tapRipple.style.opacity = '0.95';
    requestAnimationFrame(() => {
      tapRipple.style.transition = 'transform .24s ease-out, opacity .24s ease-out';
      tapRipple.style.transform = 'scale(1.55)';
      tapRipple.style.opacity = '0';
    });
  }
}

function getStageBaseSize() {
  const ww = Math.max(80, screenWrap.clientWidth || 360);
  const wh = Math.max(80, screenWrap.clientHeight || 280);
  const aspect = (screenCanvas.width || 1280) / Math.max(1, screenCanvas.height || 800);
  let bw = ww, bh = ww / aspect;
  if (bh > wh) { bh = wh; bw = wh * aspect; }
  return { ww, wh, bw, bh };
}

function layoutScreenStage() {
  const { ww, wh, bw, bh } = getStageBaseSize();
  const dw = bw * zoomScale, dh = bh * zoomScale;
  const maxPX = Math.max(0, (dw - ww) / 2);
  const maxPY = Math.max(0, (dh - wh) / 2);
  panX = Math.max(-maxPX, Math.min(maxPX, panX));
  panY = Math.max(-maxPY, Math.min(maxPY, panY));

  screenStage.style.width = dw + 'px';
  screenStage.style.height = dh + 'px';
  screenStage.style.left = ((ww - dw) / 2 + panX) + 'px';
  screenStage.style.top = ((wh - dh) / 2 + panY) + 'px';

  const zb = document.getElementById('zoomBtn');
  const zoomed = zoomScale > 1.05;
  zb.textContent = zoomed ? `${zoomScale.toFixed(1)}${L.zoomSuffix}` : L.fit1x;
  zb.classList.toggle('active-mod', zoomed);
  updateCursorVisual(false);
}

function centerPanOnCursor() {
  const { bw, bh } = getStageBaseSize();
  const dw = bw * zoomScale, dh = bh * zoomScale;
  panX = (0.5 - cursorNormX) * dw;
  panY = (0.5 - cursorNormY) * dh;
}

function toggleScreenZoom() {
  if (zoomScale > 1.05) {
    zoomScale = 1.0;
    panX = 0; panY = 0;
  } else {
    zoomScale = 2.0;
    centerPanOnCursor();
  }
  layoutScreenStage();
}

function stageNormFromClient(clientX, clientY) {
  const r = screenStage.getBoundingClientRect();
  if (r.width < 2 || r.height < 2) return { x: cursorNormX, y: cursorNormY };
  return {
    x: Math.max(0, Math.min(1, (clientX - r.left) / r.width)),
    y: Math.max(0, Math.min(1, (clientY - r.top) / r.height))
  };
}

function sendPtrNorm(a, nx, ny, b = 0, w = 0) {
  cursorNormX = Math.max(0, Math.min(1, nx));
  cursorNormY = Math.max(0, Math.min(1, ny));
  updateCursorVisual(a === 'click' || a === 'dblclick' || (a === 'down' && !trackpadMode));
  if (screenWs && screenWs.readyState === 1) {
    screenWs.send(JSON.stringify({ t:'ptr', a, x:cursorNormX, y:cursorNormY, b, w }));
  }
}

// Unified Multi-Touch Gesture Engine (Trackpad / Direct Touch / Pinch-Zoom / 2-Finger Scroll & Pan / Long-Press Right-Click / Double-Tap)
const activePointers = new Map();
let gestureStartX = 0, gestureStartY = 0, lastMoveX = 0, lastMoveY = 0;
let gestureMoved = false, gestureStartTime = 0, multiFingerUsed = false, directDragDown = false;
let lastPinchDist = 0, lastTwoMidX = 0, lastTwoMidY = 0, twoFingerScrollAccum = 0;
let lastSingleTapTime = 0, lastSingleTapX = 0, lastSingleTapY = 0;
let longPressTimer = null;

function cancelLongPress() {
  if (longPressTimer) { clearTimeout(longPressTimer); longPressTimer = null; }
}

screenWrap.addEventListener('pointerdown', e => {
  // Prevent default so tapping the Windows canvas NEVER blurs screenIme or closes the soft keyboard!
  e.preventDefault();
  try { screenWrap.setPointerCapture(e.pointerId); } catch { }
  activePointers.set(e.pointerId, { x: e.clientX, y: e.clientY });

  if (activePointers.size === 1) {
    multiFingerUsed = false;
    gestureMoved = false;
    directDragDown = false;
    gestureStartTime = performance.now();
    gestureStartX = lastMoveX = e.clientX;
    gestureStartY = lastMoveY = e.clientY;

    if (e.pointerType === 'mouse') {
      const p = stageNormFromClient(e.clientX, e.clientY);
      const btn = e.button === 2 || rightClickMode ? 2 : 0;
      directDragDown = true;
      sendPtrNorm('down', p.x, p.y, btn);
      return;
    }

    if (!trackpadMode) {
      const p = stageNormFromClient(e.clientX, e.clientY);
      cursorNormX = p.x; cursorNormY = p.y;
      updateCursorVisual(false);
      cancelLongPress();
      longPressTimer = setTimeout(() => {
        longPressTimer = null;
        if (!gestureMoved && activePointers.size === 1) {
          gestureMoved = true;
          if (navigator.vibrate) navigator.vibrate(18);
          sendPtrNorm('click', cursorNormX, cursorNormY, 2);
        }
      }, 480);
    }
  } else if (activePointers.size === 2) {
    cancelLongPress();
    multiFingerUsed = true;
    if (directDragDown) {
      sendPtrNorm('up', cursorNormX, cursorNormY, 0);
      directDragDown = false;
    }
    const pts = Array.from(activePointers.values());
    lastPinchDist = Math.hypot(pts[1].x - pts[0].x, pts[1].y - pts[0].y);
    lastTwoMidX = (pts[0].x + pts[1].x) / 2;
    lastTwoMidY = (pts[0].y + pts[1].y) / 2;
    twoFingerScrollAccum = 0;
  }
});

screenWrap.addEventListener('pointermove', e => {
  if (e.pointerType === 'mouse' && activePointers.size === 0) {
    const p = stageNormFromClient(e.clientX, e.clientY);
    sendPtrNorm('move', p.x, p.y, 0);
    return;
  }
  if (!activePointers.has(e.pointerId)) return;
  e.preventDefault();
  activePointers.set(e.pointerId, { x: e.clientX, y: e.clientY });

  if (activePointers.size === 2) {
    const pts = Array.from(activePointers.values());
    const dist = Math.hypot(pts[1].x - pts[0].x, pts[1].y - pts[0].y);
    const midX = (pts[0].x + pts[1].x) / 2;
    const midY = (pts[0].y + pts[1].y) / 2;
    const dMidX = midX - lastTwoMidX;
    const dMidY = midY - lastTwoMidY;

    if (lastPinchDist > 20 && Math.abs(dist - lastPinchDist) > 3.5) {
      const nextZoom = Math.max(1.0, Math.min(3.5, zoomScale * (dist / lastPinchDist)));
      zoomScale = nextZoom;
      panX += dMidX;
      panY += dMidY;
      layoutScreenStage();
      gestureMoved = true;
    } else if (zoomScale > 1.04) {
      panX += dMidX;
      panY += dMidY;
      layoutScreenStage();
      if (Math.hypot(dMidX, dMidY) > 3) gestureMoved = true;
    } else {
      twoFingerScrollAccum += dMidY;
      if (Math.abs(twoFingerScrollAccum) >= 24) {
        const steps = Math.trunc(twoFingerScrollAccum / 24);
        twoFingerScrollAccum -= steps * 24;
        sendPtrNorm('wheel', cursorNormX, cursorNormY, 0, steps * 120);
        gestureMoved = true;
      }
    }
    lastPinchDist = dist;
    lastTwoMidX = midX;
    lastTwoMidY = midY;
    return;
  }

  if (activePointers.size === 1 && !multiFingerUsed) {
    const totalMove = Math.hypot(e.clientX - gestureStartX, e.clientY - gestureStartY);
    if (totalMove > 7) {
      gestureMoved = true;
      cancelLongPress();
    }

    if (e.pointerType === 'mouse') {
      const p = stageNormFromClient(e.clientX, e.clientY);
      sendPtrNorm('move', p.x, p.y, 0);
    } else if (trackpadMode) {
      const r = screenStage.getBoundingClientRect();
      const dx = e.clientX - lastMoveX;
      const dy = e.clientY - lastMoveY;
      const speed = 1.35;
      const nx = cursorNormX + (dx * speed) / Math.max(120, r.width);
      const ny = cursorNormY + (dy * speed) / Math.max(90, r.height);
      sendPtrNorm('move', nx, ny, 0);
      if (zoomScale > 1.04) {
        // Auto-pan stage smoothly when cursor nears edge while zoomed!
        const wrapR = screenWrap.getBoundingClientRect();
        const curClientX = r.left + cursorNormX * r.width;
        const curClientY = r.top + cursorNormY * r.height;
        const pad = 28;
        if (curClientX < wrapR.left + pad) { panX += (wrapR.left + pad - curClientX); layoutScreenStage(); }
        else if (curClientX > wrapR.right - pad) { panX -= (curClientX - (wrapR.right - pad)); layoutScreenStage(); }
        if (curClientY < wrapR.top + pad) { panY += (wrapR.top + pad - curClientY); layoutScreenStage(); }
        else if (curClientY > wrapR.bottom - pad) { panY -= (curClientY - (wrapR.bottom - pad)); layoutScreenStage(); }
      }
    } else if (gestureMoved) {
      const p = stageNormFromClient(e.clientX, e.clientY);
      if (!directDragDown) {
        directDragDown = true;
        sendPtrNorm('down', cursorNormX, cursorNormY, rightClickMode ? 2 : 0);
      }
      sendPtrNorm('move', p.x, p.y, 0);
    }

    lastMoveX = e.clientX;
    lastMoveY = e.clientY;
  }
});

function finishPointer(e) {
  cancelLongPress();
  if (!activePointers.has(e.pointerId)) return;
  activePointers.delete(e.pointerId);

  if (e.pointerType === 'mouse') {
    if (directDragDown) {
      const p = stageNormFromClient(e.clientX, e.clientY);
      const btn = e.button === 2 || rightClickMode ? 2 : 0;
      directDragDown = false;
      sendPtrNorm('up', p.x, p.y, btn);
      if (rightClickMode) toggleRightClickMode();
    }
    return;
  }

  if (multiFingerUsed) {
    // 2-finger quick tap -> Right-Click at cursor!
    if (activePointers.size === 0 && !gestureMoved && (performance.now() - gestureStartTime) < 280) {
      sendPtrNorm('click', cursorNormX, cursorNormY, 2);
    }
    return;
  }

  if (directDragDown) {
    const p = stageNormFromClient(e.clientX, e.clientY);
    directDragDown = false;
    sendPtrNorm('up', p.x, p.y, rightClickMode ? 2 : 0);
    if (rightClickMode) toggleRightClickMode();
    return;
  }

  if (!gestureMoved) {
    if (!trackpadMode) {
      const p = stageNormFromClient(e.clientX, e.clientY);
      cursorNormX = p.x; cursorNormY = p.y;
    }
    if (rightClickMode) {
      sendPtrNorm('click', cursorNormX, cursorNormY, 2);
      toggleRightClickMode();
      return;
    }
    const now = performance.now();
    if ((now - lastSingleTapTime) < 320 && Math.hypot(e.clientX - lastSingleTapX, e.clientY - lastSingleTapY) < 28) {
      lastSingleTapTime = 0;
      sendPtrNorm('dblclick', cursorNormX, cursorNormY, 0);
    } else {
      lastSingleTapTime = now;
      lastSingleTapX = e.clientX;
      lastSingleTapY = e.clientY;
      sendPtrNorm('click', cursorNormX, cursorNormY, 0);
    }
  }
}

screenWrap.addEventListener('pointerup', finishPointer);
screenWrap.addEventListener('pointercancel', finishPointer);
screenWrap.addEventListener('dblclick', e => {
  e.preventDefault();
  if (e.pointerType === 'mouse' || e.pointerType === undefined) {
    const p = stageNormFromClient(e.clientX, e.clientY);
    sendPtrNorm('dblclick', p.x, p.y, 0);
  }
});
screenWrap.addEventListener('contextmenu', e => e.preventDefault());
screenWrap.addEventListener('wheel', e => {
  e.preventDefault();
  const p = stageNormFromClient(e.clientX, e.clientY);
  sendPtrNorm('wheel', p.x, p.y, 0, e.deltaY < 0 ? 120 : -120);
}, { passive: false });

function toggleRightClickMode() {
  rightClickMode = !rightClickMode;
  const b = document.getElementById('rclickBtn');
  b.textContent = rightClickMode ? L.rclickWait : L.rclick;
  b.classList.toggle('active-mod', rightClickMode);
}

/* ==================== WINDOWS STICKY MODIFIERS & SENTINEL-SPACE MOBILE KEYBOARD ==================== */
function syncWinModButtons() {
  document.getElementById('winCtrlBtn').classList.toggle('active-mod', winMods.ctrl);
  document.getElementById('winShiftBtn').classList.toggle('active-mod', winMods.shift);
  document.getElementById('winAltBtn').classList.toggle('active-mod', winMods.alt);
  document.getElementById('winMetaBtn').classList.toggle('active-mod', winMods.win);
}

function toggleWinMod(mod) {
  winMods[mod] = !winMods[mod];
  syncWinModButtons();
}

function clearWinMods() {
  if (winMods.ctrl || winMods.shift || winMods.alt || winMods.win) {
    winMods = { ctrl: false, shift: false, alt: false, win: false };
    syncWinModButtons();
  }
}

function focusScreenIme() {
  resetSentinel(screenIme);
  screenIme.focus({ preventScroll: true });
}

function toggleScreenKeyboard() {
  if (document.activeElement === screenIme && wasSoftKeyboardOpen) screenIme.blur();
  else focusScreenIme();
}

function sendScreenDirectSpecial(k) {
  clearWinMods();
  if (screenWs && screenWs.readyState === 1) screenWs.send(JSON.stringify({ t:'key', k }));
}

function sendScreenKey(k) {
  if (!screenWs || screenWs.readyState !== 1) return;
  const pkt = { t:'key', k, c:winMods.ctrl, s:winMods.shift, a:winMods.alt, w:winMods.win };
  clearWinMods();
  screenWs.send(JSON.stringify(pkt));
}

function sendScreenTextWithMods(text) {
  if (!screenWs || screenWs.readyState !== 1 || !text) return;
  if ((winMods.ctrl || winMods.shift || winMods.alt || winMods.win) && text.length === 1) {
    sendScreenKey(text);
    return;
  }
  clearWinMods();
  screenWs.send(JSON.stringify({ t:'txt', v:text }));
}

screenIme.addEventListener('compositionstart', () => { scrComposing = true; });
screenIme.addEventListener('compositionend', e => {
  scrComposing = false;
  if (e.data) sendScreenTextWithMods(e.data);
  resetSentinel(screenIme);
});
screenIme.addEventListener('input', () => {
  if (scrComposing) return;
  const v = screenIme.value;
  if (v.length === 0) {
    sendScreenKey('Backspace');
    resetSentinel(screenIme);
    return;
  }
  const added = v.startsWith(' ') ? v.slice(1) : v;
  if (added) sendScreenTextWithMods(added);
  resetSentinel(screenIme);
});
screenIme.addEventListener('keydown', e => {
  if (scrComposing) return;
  if ((e.ctrlKey || e.altKey || e.metaKey) && e.key.length === 1) {
    if (e.ctrlKey && !e.altKey && e.key.toLowerCase() === 'v') return; // allow paste event
    e.preventDefault();
    if (screenWs && screenWs.readyState === 1) {
      screenWs.send(JSON.stringify({ t:'key', k:e.key, c:e.ctrlKey, s:e.shiftKey, a:e.altKey, w:e.metaKey }));
    }
    resetSentinel(screenIme);
    return;
  }
  const keys = ['Enter','Backspace','Tab','Escape','Delete','Insert','Home','End','PageUp','PageDown','ArrowUp','ArrowDown','ArrowLeft','ArrowRight','HangulMode','KanaMode','F1','F2','F3','F4','F5','F6','F7','F8','F9','F10','F11','F12'];
  if (keys.includes(e.key)) {
    e.preventDefault();
    const mapped = (e.key === 'HangulMode' || e.key === 'KanaMode') ? 'Hangul' : e.key;
    if (e.ctrlKey || e.shiftKey || e.altKey || e.metaKey) {
      if (screenWs && screenWs.readyState === 1) {
        screenWs.send(JSON.stringify({ t:'key', k:mapped, c:e.ctrlKey || winMods.ctrl, s:e.shiftKey || winMods.shift, a:e.altKey || winMods.alt, w:e.metaKey || winMods.win }));
      }
      clearWinMods();
    } else {
      sendScreenKey(mapped);
    }
    resetSentinel(screenIme);
  }
});
screenIme.addEventListener('paste', e => {
  const txt = e.clipboardData?.getData('text');
  if (txt) { e.preventDefault(); sendScreenTextWithMods(txt); resetSentinel(screenIme); }
});

async function pasteToScreen() {
  try {
    const txt = await navigator.clipboard.readText();
    if (txt) sendScreenTextWithMods(txt);
  } catch { }
}

function openScreen(id, title) {
  document.getElementById('screenTitle').textContent = title;
  document.getElementById('screenModal').style.display = 'flex';
  document.body.style.overflow = 'hidden';
  zoomScale = 1.0; panX = 0; panY = 0;
  cursorNormX = 0.5; cursorNormY = 0.5;
  clearWinMods();
  syncModalVisualViewport();

  screenCtx.fillStyle = '#0D1018';
  screenCtx.fillRect(0, 0, screenCanvas.width, screenCanvas.height);
  screenCtx.fillStyle = '#94A3B8';
  screenCtx.font = '15px sans-serif';
  screenCtx.fillText(L.streaming, 36, 52);

  const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
  screenWs = new WebSocket(`${proto}//${location.host}/ws/screen?id=${encodeURIComponent(id)}`);
  screenWs.binaryType = 'blob';
  screenWs.onmessage = async ev => {
    if (typeof ev.data === 'string') return;
    try {
      const bmp = await createImageBitmap(ev.data);
      const sizeChanged = screenCanvas.width !== bmp.width || screenCanvas.height !== bmp.height;
      if (sizeChanged) {
        screenCanvas.width = bmp.width;
        screenCanvas.height = bmp.height;
        layoutScreenStage();
      }
      screenCtx.drawImage(bmp, 0, 0);
      bmp.close();
    } catch { }
  };
}

function closeScreen() {
  if (screenWs) { screenWs.close(); screenWs = null; }
  screenIme.blur();
  document.getElementById('screenModal').style.display = 'none';
  if (!isAnyModalOpen()) document.body.style.overflow = '';
}
</script>
</body>
</html>
""";
}
