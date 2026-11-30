namespace VDesk.Domain;

public sealed record RuntimeBinding
{
    public required string EngineId { get; init; }
    public required string ResourceId { get; init; }
    public bool AutoStartOnConnect { get; init; } = true;
}

public sealed record FolderNode
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required string Name { get; init; }
    public string? ParentId { get; init; }
    public bool IsExpanded { get; init; } = true;
    public bool AllowBatchPowerOff { get; init; }
    public int SortOrder { get; init; }
}

public sealed record ConnectionNode
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required string Name { get; init; }
    public string? FolderId { get; init; }
    public TransportKind Transport { get; init; } = TransportKind.Rdp;
    public string Host { get; init; } = "localhost";
    public int Port { get; init; } = 3389;
    public string? Username { get; init; }
    public string? CredentialId { get; init; }
    public string? PrivateKeyPath { get; init; }
    public GuestOsKind OsOverride { get; init; } = GuestOsKind.Auto;
    /// <summary>
    /// Hyper-V VMs only: connect straight to the guest over the network instead of the 2179 VMBus console
    /// (Linux → VDesk SSH terminal on 22, Windows → direct RDP on 3389 with true Vault auto-logon).
    /// Falls back to the console automatically when the guest port is closed.
    /// </summary>
    public bool PreferDirectConnect { get; init; }
    public bool IsPinned { get; init; }
    public DateTimeOffset? LastConnectedAt { get; init; }
    public SessionSecurityPolicy SecurityPolicy { get; init; } = SessionSecurityPolicy.FromPreset(SecurityPreset.Standard);
    public RuntimeBinding? Runtime { get; init; }
    public int SortOrder { get; init; }
}

public sealed record CredentialMetadata
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public required string Name { get; init; }
    public CredentialKind Kind { get; init; } = CredentialKind.Password;
    public string? Username { get; init; }
    public string? KeyFilePath { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record ProxmoxClusterConfig
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public required string Name { get; init; }
    public required string BaseUrl { get; init; }
    public required string TokenId { get; init; }
    public required string VaultCredentialId { get; init; }
    public string? PinnedTlsCertSha256 { get; init; }
}

public sealed class WorkspaceDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string Language { get; set; } = "auto";
    public ThemeLayoutMode ThemeMode { get; set; } = ThemeLayoutMode.ArcFloating;
    public AppThemePreference ThemePreference { get; set; } = AppThemePreference.Dark;
    public bool ConfirmCloseSingleTab { get; set; } = true;
    public bool ConfirmCloseWithActiveSessions { get; set; } = true;
    public bool AutoCloseTabOnCleanExit { get; set; } = true;
    public bool BlinkTerminalCursor { get; set; } = false;
    public bool EnableTailscaleConsoleOnLaunch { get; set; } = false;
    public int RemoteConsolePort { get; set; } = 9470;
    public List<FolderNode> Folders { get; set; } = [];
    public List<ConnectionNode> Connections { get; set; } = [];
    public List<CredentialMetadata> Credentials { get; set; } = [];
    public List<ProxmoxClusterConfig> ProxmoxClusters { get; set; } = [];
}


