using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using VDesk.Application.Localization;
using VDesk.UI.Shared.Remote;

namespace VDesk.UI.Mobile.Remote;

/// <summary>
/// Native mobile client for Desktop Kekodek's <see cref="TailscaleRemoteWebGateway"/>.
/// Enforces strict Tailscale CGNAT (100.64.0.0/10, fd7a:115c:a1e0::/48) or loopback (127.0.0.1 / ::1)
/// endpoint validation before transmitting PINs or session cookies.
/// </summary>
public sealed class TailscaleDeckClient : IDisposable
{
    private const string CookieName = "kekodek_ts_sess";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private Uri? _baseHttpUri;
    private Uri? _baseWsUri;
    private string? _originHeader;
    private string? _sessionCookieValue;
    private bool _disposed;

    public bool IsAuthenticated => _baseHttpUri is not null && !string.IsNullOrEmpty(_sessionCookieValue);
    public string? ConnectedEndpoint => _baseHttpUri?.Authority;

    public TailscaleDeckClient(HttpMessageHandler? customHandler = null)
    {
        var handler = customHandler ?? new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(8)
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public static (Uri HttpBase, Uri WsBase, string Origin) ParseAndValidateEndpoint(string rawEndpoint)
    {
        if (string.IsNullOrWhiteSpace(rawEndpoint))
        {
            throw new ArgumentException(LocalizationService.T("Mobile.DeckErrNotTailscale"), nameof(rawEndpoint));
        }

        var trimmed = rawEndpoint.Trim();
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException(LocalizationService.T("Mobile.DeckErrNotTailscale"), nameof(rawEndpoint));
        }

        var port = uri.IsDefaultPort ? 9470 : uri.Port;
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(rawEndpoint), "Invalid TCP port.");
        }

        var host = uri.IdnHost.Trim('[', ']');
        if (!IsPermittedTailscaleOrLoopbackHost(host))
        {
            throw new InvalidOperationException(LocalizationService.T("Mobile.DeckErrNotTailscale"));
        }

        var formattedHost = host.Contains(':', StringComparison.Ordinal) ? $"[{host}]" : host;
        var wsScheme = string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws";
        var httpBase = new Uri($"{uri.Scheme}://{formattedHost}:{port}/");
        var wsBase = new Uri($"{wsScheme}://{formattedHost}:{port}/");
        var origin = $"{uri.Scheme}://{formattedHost}:{port}";

        return (httpBase, wsBase, origin);
    }

    public static bool IsPermittedTailscaleOrLoopbackHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out var ip))
        {
            return false;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            // RFC 6598 Tailscale CGNAT: 100.64.0.0/10 -> 100.64.0.0 .. 100.127.255.255
            return b[0] == 100 && b[1] >= 64 && b[1] <= 127;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            // Tailscale ULA prefix: fd7a:115c:a1e0::/48
            return b[0] == 0xfd && b[1] == 0x7a &&
                   b[2] == 0x11 && b[3] == 0x5c &&
                   b[4] == 0xa1 && b[5] == 0xe0;
        }

        return false;
    }

    public async Task AuthenticateAsync(string rawEndpoint, string pin, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (httpBase, wsBase, origin) = ParseAndValidateEndpoint(rawEndpoint);
        var cleanPin = (pin ?? string.Empty).Trim();

        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(httpBase, "api/auth"));
        req.Headers.TryAddWithoutValidation("Origin", origin);
        req.Content = new StringContent(
            JsonSerializer.Serialize(new { pin = cleanPin }),
            Encoding.UTF8,
            "application/json");

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            var errMsg = TryReadErrorField(body) ?? $"HTTP {(int)resp.StatusCode}";
            throw new InvalidOperationException(errMsg);
        }

        string? extractedCookie = null;
        if (resp.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (var sc in setCookies)
            {
                extractedCookie = TryExtractCookieToken(sc);
                if (!string.IsNullOrEmpty(extractedCookie)) break;
            }
        }

        if (string.IsNullOrEmpty(extractedCookie))
        {
            throw new InvalidOperationException("Session cookie was not issued by Desktop Deck.");
        }

        _baseHttpUri = httpBase;
        _baseWsUri = wsBase;
        _originHeader = origin;
        _sessionCookieValue = extractedCookie;
    }

    public async Task<RemoteHostStateDto> GetStateAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(_baseHttpUri!, "api/state"));
        AttachSessionHeaders(req, includeCsrf: false);

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(TryReadErrorField(body) ?? $"HTTP {(int)resp.StatusCode}");
        }

        return JsonSerializer.Deserialize<RemoteHostStateDto>(body, JsonOpts)
               ?? throw new InvalidOperationException("Empty state payload from Desktop Deck.");
    }

    public async Task<string> ExecutePowerActionAsync(string nodeId, string action, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseHttpUri!, "api/power"));
        AttachSessionHeaders(req, includeCsrf: true);
        req.Content = new StringContent(
            JsonSerializer.Serialize(new { id = nodeId, action }),
            Encoding.UTF8,
            "application/json");

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(TryReadErrorField(body) ?? $"HTTP {(int)resp.StatusCode}");
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var msgEl))
            {
                return msgEl.GetString() ?? "OK";
            }
        }
        catch { }

        return "OK";
    }

    public async Task<ClientWebSocket> ConnectTerminalSocketAsync(string nodeId, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var ws = CreateAuthenticatedWebSocket();
        var target = new Uri(_baseWsUri!, $"ws/term?id={Uri.EscapeDataString(nodeId)}");
        try
        {
            await ws.ConnectAsync(target, ct);
            return ws;
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    public async Task<ClientWebSocket> ConnectScreenSocketAsync(string nodeId, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var ws = CreateAuthenticatedWebSocket();
        var target = new Uri(_baseWsUri!, $"ws/screen?id={Uri.EscapeDataString(nodeId)}");
        try
        {
            await ws.ConnectAsync(target, ct);
            return ws;
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        if (_baseHttpUri is not null && !string.IsNullOrEmpty(_sessionCookieValue))
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseHttpUri, "api/logout"));
                AttachSessionHeaders(req, includeCsrf: true);
                using var _ = await _http.SendAsync(req, ct);
            }
            catch { /* Best-effort logout */ }
        }

        _sessionCookieValue = null;
        _baseHttpUri = null;
        _baseWsUri = null;
        _originHeader = null;
    }

    private ClientWebSocket CreateAuthenticatedWebSocket()
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", _originHeader!);
        ws.Options.SetRequestHeader("Cookie", $"{CookieName}={_sessionCookieValue}");
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        return ws;
    }

    private void AttachSessionHeaders(HttpRequestMessage req, bool includeCsrf)
    {
        req.Headers.TryAddWithoutValidation("Origin", _originHeader!);
        req.Headers.TryAddWithoutValidation("Cookie", $"{CookieName}={_sessionCookieValue}");
        if (includeCsrf)
        {
            req.Headers.TryAddWithoutValidation("X-Kekodek-Request", "1");
        }
    }

    private void EnsureAuthenticated()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsAuthenticated)
        {
            throw new InvalidOperationException("Not connected to Desktop Deck.");
        }
    }

    private static string? TryExtractCookieToken(string setCookieHeader)
    {
        var prefix = CookieName + "=";
        var idx = setCookieHeader.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var rest = setCookieHeader[(idx + prefix.Length)..];
        var semi = rest.IndexOf(';');
        return (semi >= 0 ? rest[..semi] : rest).Trim();
    }

    private static string? TryReadErrorField(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                return err.GetString();
            }
        }
        catch { }
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sessionCookieValue = null;
        _http.Dispose();
    }
}
