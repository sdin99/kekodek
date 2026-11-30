using System.Text;
using Avalonia.Controls;
using VDesk.Domain;

namespace VDesk.UI.Shared.Abstractions;

public sealed record RemoteHostTelemetry(
    double CpuPercent,
    double UsedMemoryGb,
    double TotalMemoryGb);

public sealed record VerifiedInteractiveLogin(
    string? Username,
    string Secret,
    string? PrivateKeyPath = null);

public interface IRemoteTerminalBridge : IAsyncDisposable
{
    Task WriteInputAsync(ReadOnlyMemory<byte> utf8Bytes, CancellationToken ct);
    Task<int> ReadOutputAsync(Memory<byte> buffer, CancellationToken ct);
    void Resize(int cols, int rows);
}

public interface IRemoteScreenBridge : IAsyncDisposable
{
    Task<byte[]?> CaptureJpegFrameAsync(int maxWidth, int jpegQuality, CancellationToken ct);
    void SendPointerEvent(string action, double normX, double normY, int button, int wheelDelta);
    void SendKeyText(string text);
    void SendSpecialKey(string keyName);
    void SendKeyChord(string keyOrChar, bool ctrl, bool shift, bool alt, bool win) =>
        SendSpecialKey(keyOrChar);
}

public enum SessionViewportSlot
{
    Hidden = 0,
    Full = 1,
    SplitLeft = 2,
    SplitRight = 3
}

public sealed record SessionErrorDiagnostic(
    DateTimeOffset Timestamp,
    string Title,
    string EndpointSummary,
    string ShortMessage,
    string DetailedLog)
{
    public static SessionErrorDiagnostic FromException(
        string title,
        ConnectionNode node,
        Exception ex,
        string? extraContext = null)
    {
        var now = DateTimeOffset.Now;
        var shortMsg = SecurityValidator.RedactSensitiveText(ex.Message);
        var endpoint = $"{node.Transport.ToString().ToUpperInvariant()} · {(string.IsNullOrWhiteSpace(node.Username) ? string.Empty : node.Username + "@")}{node.Host}:{node.Port}";

        var sb = new StringBuilder(512);
        sb.AppendLine($"[{now:yyyy-MM-dd HH:mm:ss.fff zzz}] {title}");
        sb.AppendLine($"Target    : {node.Name} ({endpoint})");
        sb.AppendLine($"Transport : {node.Transport} (Security: {node.SecurityPolicy.Preset})");
        if (!string.IsNullOrWhiteSpace(extraContext))
        {
            sb.AppendLine($"Context   : {SecurityValidator.RedactSensitiveText(extraContext)}");
        }
        sb.AppendLine($"Exception : {ex.GetType().FullName}");
        sb.AppendLine($"Message   : {shortMsg}");

        var inner = ex.InnerException;
        var depth = 1;
        while (inner is not null && depth <= 4)
        {
            sb.AppendLine($"Inner[{depth}]  : {inner.GetType().FullName}: {SecurityValidator.RedactSensitiveText(inner.Message)}");
            inner = inner.InnerException;
            depth++;
        }

        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            sb.AppendLine("--- Diagnostic Trace ---");
            sb.AppendLine(SecurityValidator.RedactSensitiveText(ex.StackTrace.Trim()));
        }

        return new SessionErrorDiagnostic(now, title, endpoint, shortMsg, sb.ToString().TrimEnd());
    }
}

public enum RemoteSpecialKeyKind
{
    CtrlAltDel,
    TaskManager,
    WindowsStart,
    AltTab
}

public interface ISessionControlHandle : IDisposable
{
    Control View { get; }
    bool UseEnhancedMode { get; set; }
    bool AutoSyncDisplaySettings
    {
        get => true;
        set { }
    }
    bool PreserveAspectRatio
    {
        get => true;
        set { }
    }
    bool RemoteKeyboardShortcutsEnabled
    {
        get => true;
        set { }
    }
    bool SupportsSpecialKeys => false;
    bool SupportsDeviceRedirection => false;
    event Action? ExitedCleanly;
    event Action<bool>? EnhancedModeChanged
    {
        add { }
        remove { }
    }
    event Action<RemoteHostTelemetry>? RemoteTelemetryUpdated
    {
        add { }
        remove { }
    }
    event Action<SessionErrorDiagnostic?>? ErrorDiagnosticReported
    {
        add { }
        remove { }
    }
    event Action<VerifiedInteractiveLogin>? InteractiveLoginSucceeded
    {
        add { }
        remove { }
    }
    void Reconnect();
    void FitResolution();
    void SendSpecialKey(RemoteSpecialKeyKind key) { }
    void ApplyUpdatedNodePolicy(ConnectionNode updatedNode, bool reconnectNow) { }
    IRemoteScreenBridge? CreateRemoteScreenBridge() => null;
    bool TryEnterNativeFullScreen() => false;
    void SetContainerFullScreen(bool isFullScreen) { }
}

public interface ISessionViewFactory
{
    bool CanHandle(TransportKind kind);
    ISessionControlHandle CreateSession(ConnectionNode node, string? decryptedSecret, Action<string> onStatus);
}
