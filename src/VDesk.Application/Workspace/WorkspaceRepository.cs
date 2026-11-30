using System.Text.Json;
using System.Text.Json.Serialization;
using VDesk.Domain;

namespace VDesk.Application.Workspace;

public sealed class WorkspaceRepository
{
    private const long MaxWorkspaceFileBytes = 10 * 1024 * 1024; // 10 MB DoS guard

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        MaxDepth = 16,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _filePath;
    private readonly Action<string>? _directoryHardener;
    private readonly Action<string>? _fileHardener;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WorkspaceRepository(
        string? filePath = null,
        Action<string>? directoryHardener = null,
        Action<string>? fileHardener = null)
    {
        _filePath = filePath ?? Path.Combine(AppBranding.DataDirectory, "workspace.json");
        _directoryHardener = directoryHardener;
        _fileHardener = fileHardener;
    }

    public string FilePath => _filePath;

    public async Task<WorkspaceDocument> LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!File.Exists(_filePath))
            {
                return CreateDefaultDocument();
            }

            var info = new FileInfo(_filePath);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("Workspace file cannot be a reparse point or symlink.");
            }

            if (info.Length > MaxWorkspaceFileBytes)
            {
                throw new InvalidOperationException("Workspace configuration exceeds maximum permitted size.");
            }

            await using var stream = File.OpenRead(_filePath);
            var doc = await JsonSerializer.DeserializeAsync<WorkspaceDocument>(stream, JsonOpts, ct);
            return doc ?? CreateDefaultDocument();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(WorkspaceDocument doc, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
                _directoryHardener?.Invoke(dir);
            }

            var tmp = _filePath + ".tmp";
            await using (var stream = File.Create(tmp))
            {
                await JsonSerializer.SerializeAsync(stream, doc, JsonOpts, ct);
            }

            _fileHardener?.Invoke(tmp);
            File.Move(tmp, _filePath, overwrite: true);
            _fileHardener?.Invoke(_filePath);
        }
        finally
        {
            _gate.Release();
        }
    }

    public static bool MergeDiscoveredResources(WorkspaceDocument doc, IEnumerable<ComputeResource> discovered)
    {
        var changed = false;
        foreach (var res in discovered)
        {
            var existing = doc.Connections.FirstOrDefault(c =>
                c.Runtime is not null &&
                string.Equals(c.Runtime.EngineId, res.EngineId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.Runtime.ResourceId, res.ResourceId, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                continue;
            }

            var isProxmox = res.EngineId.StartsWith("proxmox:", StringComparison.OrdinalIgnoreCase);
            var (folderId, policy) = isProxmox
                ? (doc.Folders.FirstOrDefault(f => f.Id == "fld-servers")?.Id ?? doc.Folders.FirstOrDefault()?.Id,
                   SessionSecurityPolicy.FromPreset(SecurityPreset.Standard))
                : SuggestFolderAndPolicy(doc, res.Name);

            TransportKind transport;
            string host;
            int port;

            if (isProxmox)
            {
                var looksWindows = res.Name.Contains("win", StringComparison.OrdinalIgnoreCase);
                transport = looksWindows ? TransportKind.Rdp : TransportKind.Ssh;
                host = !string.IsNullOrWhiteSpace(res.IpAddress) ? res.IpAddress : "192.168.0.100";
                port = looksWindows ? 3389 : 22;
            }
            else
            {
                transport = res.Kind == ComputeKind.VirtualMachine ? TransportKind.HyperVConsole : TransportKind.LocalPty;
                host = "localhost";
                port = transport == TransportKind.HyperVConsole ? 2179 : 0;
            }

            doc.Connections.Add(new ConnectionNode
            {
                Name = res.Name,
                FolderId = folderId,
                Transport = transport,
                Host = host,
                Port = port,
                SecurityPolicy = policy,
                Runtime = new RuntimeBinding
                {
                    EngineId = res.EngineId,
                    ResourceId = res.ResourceId,
                    AutoStartOnConnect = true
                }
            });
            changed = true;
        }

        return changed;
    }

    public static WorkspaceDocument CreateDefaultDocument() => new()
    {
        Folders =
        [
            new FolderNode { Id = "fld-personal", Name = "Personal", SortOrder = 0 },
            new FolderNode { Id = "fld-work", Name = "Work", SortOrder = 1 },
            new FolderNode { Id = "fld-labs", Name = "Labs", AllowBatchPowerOff = true, SortOrder = 2 },
            new FolderNode { Id = "fld-servers", Name = "Remote Servers", SortOrder = 3 }
        ]
    };

    private static (string? FolderId, SessionSecurityPolicy Policy) SuggestFolderAndPolicy(WorkspaceDocument doc, string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower.Contains("bank") || lower.Contains("media") || lower.Contains("isolated"))
        {
            var fld = doc.Folders.FirstOrDefault(f => f.Id == "fld-personal")?.Id;
            return (fld, SessionSecurityPolicy.FromPreset(SecurityPreset.Isolated));
        }

        if (lower.Contains("work") || lower.Contains("office"))
        {
            var fld = doc.Folders.FirstOrDefault(f => f.Id == "fld-work")?.Id;
            return (fld, SessionSecurityPolicy.FromPreset(SecurityPreset.Work));
        }

        if (lower.Contains("lab") || lower.Contains("cka") || lower.Contains("fci") || lower.Contains("k8s") || lower.Contains("sql"))
        {
            var fld = doc.Folders.FirstOrDefault(f => f.Id == "fld-labs")?.Id;
            return (fld, SessionSecurityPolicy.FromPreset(SecurityPreset.Standard));
        }

        var fallback = doc.Folders.FirstOrDefault()?.Id;
        return (fallback, SessionSecurityPolicy.FromPreset(SecurityPreset.Standard));
    }
}

