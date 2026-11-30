namespace VDesk.Domain;

public sealed record SessionSecurityPolicy
{
    public SecurityPreset Preset { get; init; } = SecurityPreset.Standard;
    public bool AllowClipboard { get; init; } = true;
    public bool AllowDrives { get; init; } = false;
    public bool AllowUsbDevices { get; init; } = false;
    public bool AllowPrinters { get; init; } = false;
    public bool AllowSmartCards { get; init; } = false;
    public bool AllowComPorts { get; init; } = false;
    public bool AllowAudio { get; init; } = true;
    public bool AllowAudioRecording { get; init; } = false;
    public bool UseEnhancedSession { get; init; } = true;
    public bool VerifyServerIdentity { get; init; } = true;

    public static SessionSecurityPolicy FromPreset(SecurityPreset preset) => preset switch
    {
        SecurityPreset.Isolated => new SessionSecurityPolicy
        {
            Preset = SecurityPreset.Isolated,
            AllowClipboard = false,
            AllowDrives = false,
            AllowUsbDevices = false,
            AllowPrinters = false,
            AllowSmartCards = false,
            AllowComPorts = false,
            AllowAudio = true,
            AllowAudioRecording = false,
            UseEnhancedSession = true,
            VerifyServerIdentity = true
        },
        SecurityPreset.Work => new SessionSecurityPolicy
        {
            Preset = SecurityPreset.Work,
            AllowClipboard = true,
            AllowDrives = false,
            AllowUsbDevices = false,
            AllowPrinters = false,
            AllowSmartCards = true,
            AllowComPorts = false,
            AllowAudio = true,
            AllowAudioRecording = false,
            UseEnhancedSession = true,
            VerifyServerIdentity = true
        },
        _ => new SessionSecurityPolicy
        {
            // Secure-by-Default: even Standard blocks drive/USB/printer/smartcard/COM/mic redirection unless explicitly enabled
            Preset = SecurityPreset.Standard,
            AllowClipboard = true,
            AllowDrives = false,
            AllowUsbDevices = false,
            AllowPrinters = false,
            AllowSmartCards = false,
            AllowComPorts = false,
            AllowAudio = true,
            AllowAudioRecording = false,
            UseEnhancedSession = true,
            VerifyServerIdentity = true
        }
    };
}
