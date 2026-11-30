using VDesk.Domain;

namespace VDesk.Transports.Rdp.Windows;

public sealed record RdpParameterSet
{
    public required string Server { get; init; }
    public required int Port { get; init; }
    public string? PreconnectionBlob { get; init; }
    public required bool NegotiateSecurityLayer { get; init; }
    public required uint AuthenticationLevel { get; init; }
    public required bool RedirectClipboard { get; init; }
    public required bool RedirectDrives { get; init; }
    public required bool RedirectPrinters { get; init; }
    public required bool RedirectSmartCards { get; init; }
    public required bool RedirectComPorts { get; init; }
    public required bool RedirectDevices { get; init; }
    public required int AudioRedirectionMode { get; init; }
    public required bool AudioCaptureRedirectionMode { get; init; }
}

public static class RdpConnectionParameterBuilder
{
    public static RdpParameterSet Build(ConnectionNode node, bool? overrideEnhancedMode = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        var policy = node.SecurityPolicy;
        var useEnhanced = overrideEnhancedMode ?? policy.UseEnhancedSession;

        if (node.Transport == TransportKind.HyperVConsole)
        {
            if (node.Runtime is null)
            {
                throw new InvalidOperationException("Hyper-V console connection requires a valid RuntimeBinding.");
            }

            var safeVmGuid = SecurityValidator.ValidateGuid(node.Runtime.ResourceId, nameof(node.Runtime.ResourceId));
            var host = string.IsNullOrWhiteSpace(node.Host) ? "localhost" : node.Host.Trim();
            if (host.IndexOfAny(['\'', '"', ';', ' ', '\r', '\n', '\0']) >= 0)
            {
                throw new ArgumentException("Invalid Hyper-V host name.", nameof(node));
            }

            return new RdpParameterSet
            {
                Server = host,
                Port = node.Port > 0 ? node.Port : 2179,
                PreconnectionBlob = useEnhanced ? $"{safeVmGuid};EnhancedMode=1" : safeVmGuid,
                NegotiateSecurityLayer = false,
                AuthenticationLevel = 0u,
                RedirectClipboard = policy.AllowClipboard,
                RedirectDrives = policy.AllowDrives,
                RedirectPrinters = policy.AllowPrinters,
                RedirectSmartCards = policy.AllowSmartCards,
                RedirectComPorts = policy.AllowComPorts,
                RedirectDevices = policy.AllowUsbDevices,
                AudioRedirectionMode = policy.AllowAudio ? 0 : 2,
                AudioCaptureRedirectionMode = policy.AllowAudioRecording
            };
        }

        var rdpHost = string.IsNullOrWhiteSpace(node.Host)
            ? throw new ArgumentException("RDP host cannot be empty.", nameof(node))
            : node.Host.Trim();
        if (rdpHost.IndexOfAny(['\'', '"', ';', ' ', '\r', '\n', '\0']) >= 0)
        {
            throw new ArgumentException("RDP host contains invalid characters.", nameof(node));
        }

        return new RdpParameterSet
        {
            Server = rdpHost,
            Port = Math.Clamp(node.Port > 0 ? node.Port : 3389, 1, 65535),
            PreconnectionBlob = null,
            NegotiateSecurityLayer = true,
            AuthenticationLevel = policy.VerifyServerIdentity ? 2u : 0u,
            RedirectClipboard = policy.AllowClipboard,
            RedirectDrives = policy.AllowDrives,
            RedirectPrinters = policy.AllowPrinters,
            RedirectSmartCards = policy.AllowSmartCards,
            RedirectComPorts = policy.AllowComPorts,
            RedirectDevices = policy.AllowUsbDevices,
            AudioRedirectionMode = policy.AllowAudio ? 0 : 2,
            AudioCaptureRedirectionMode = policy.AllowAudioRecording
        };
    }
}
