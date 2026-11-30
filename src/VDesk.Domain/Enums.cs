namespace VDesk.Domain;

public enum TransportKind
{
    Rdp,
    HyperVConsole,
    Ssh,
    Vnc,
    Sftp,
    Ftp,
    LocalPty
}

public enum ComputeKind
{
    VirtualMachine,
    WslDistro,
    Container,
    LxcContainer
}

public enum ResourceState
{
    Unknown,
    Off,
    Starting,
    Running,
    Paused,
    Saved,
    Stopping
}

public enum SecurityPreset
{
    Standard,
    Work,
    Isolated,
    Custom
}

public enum CredentialKind
{
    Password,
    SshPrivateKey,
    ApiToken
}

public enum ThemeLayoutMode
{
    ArcFloating,
    LinearFlat
}

public enum AppThemePreference
{
    Dark,
    Light,
    System
}

public enum GuestOsKind
{
    Auto,
    Windows,
    Linux,
    Container
}

public enum DiagnosticSeverity
{
    Ok,
    Warning,
    Error
}
