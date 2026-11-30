using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using VDesk.Application.Abstractions;
using VDesk.Domain;

namespace VDesk.Engines.Containers;

/// <summary>
/// Direct IPC socket/pipe Container Engine (OCI / Docker Engine / Podman).
/// Communicates directly with local Named Pipes on Windows or Unix Domain Sockets on Linux/macOS
/// with zero GUI bloat and zero external NuGet dependencies.
/// </summary>
public sealed class ContainerRuntimeEngine : IRuntimeEngine
{
    private static readonly string[] WindowsPipeCandidates =
    [
        "docker_engine",
        "podman-machine-default",
        "docker_engine_linux"
    ];

    public string EngineId => "containers";
    public string DisplayName => "Containers (Docker / Podman)";

    public bool IsSupported => DetectActiveEndpoint() is not null;

    public string? ActiveSocketSummary => DetectActiveEndpoint()?.DisplayLabel;

    private sealed record SocketEndpoint(bool IsNamedPipe, string PathOrPipeName, string DisplayLabel);

    public async Task<IReadOnlyList<ComputeResource>> ListResourcesAsync(CancellationToken ct = default)
    {
        var ep = DetectActiveEndpoint();
        if (ep is null) return [];

        using var http = CreateIpcHttpClient(ep);
        using var resp = await http.GetAsync("http://localhost/containers/json?all=1", ct);
        if (!resp.IsSuccessStatusCode) return [];

        var json = await resp.Content.ReadAsStringAsync(ct);
        return ContainerApiParser.ParseContainersJson(json, EngineId);
    }

    public Task StartAsync(string resourceId, CancellationToken ct = default) =>
        SendContainerPostAsync(resourceId, "start", ct);

    public Task ShutdownAsync(string resourceId, CancellationToken ct = default) =>
        SendContainerPostAsync(resourceId, "stop?t=5", ct);

    public Task TurnOffAsync(string resourceId, CancellationToken ct = default) =>
        SendContainerPostAsync(resourceId, "kill", ct);

    public Task RestartAsync(string resourceId, CancellationToken ct = default) =>
        SendContainerPostAsync(resourceId, "restart?t=3", ct);

    public Task SaveStateAsync(string resourceId, CancellationToken ct = default) =>
        SendContainerPostAsync(resourceId, "pause", ct);

    public Task<IReadOnlyList<ResourceSnapshot>> ListSnapshotsAsync(string resourceId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ResourceSnapshot>>([]);

    public Task CreateSnapshotAsync(string resourceId, string snapshotName, CancellationToken ct = default) =>
        throw new NotSupportedException("Use image commits for container snapshots.");

    public Task ApplySnapshotAsync(string resourceId, string snapshotId, CancellationToken ct = default) =>
        throw new NotSupportedException("Snapshots are not applicable to containers.");

    public Task DeleteSnapshotAsync(string resourceId, string snapshotId, CancellationToken ct = default) =>
        throw new NotSupportedException("Snapshots are not applicable to containers.");

    public Task<IReadOnlyList<VirtualSwitchSummary>> ListSwitchesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<VirtualSwitchSummary>>([]);

    public Task<string> CreateVmAsync(VmCreateSpec spec, CancellationToken ct = default) =>
        throw new NotSupportedException("Use Hyper-V engine for VM creation.");

    public Task UpdateHardwareAsync(string resourceId, VmHardwareUpdate update, CancellationToken ct = default) =>
        throw new NotSupportedException("Container resource limits are configured at container creation.");

    public async Task<IReadOnlyList<DiagnosticCheck>> DiagnoseAsync(CancellationToken ct = default)
    {
        var ep = DetectActiveEndpoint();
        if (ep is null)
        {
            return
            [
                new DiagnosticCheck
                {
                    Title = "Container Socket (Docker / Podman)",
                    Severity = DiagnosticSeverity.Ok,
                    Detail = "No active container daemon pipe/socket detected (optional — starts automatically whenever dockerd or podman is running)."
                }
            ];
        }

        try
        {
            var list = await ListResourcesAsync(ct);
            var running = list.Count(c => c.State == ResourceState.Running);
            return
            [
                new DiagnosticCheck
                {
                    Title = $"Container Engine ({ep.DisplayLabel})",
                    Severity = DiagnosticSeverity.Ok,
                    Detail = $"Direct IPC socket active · {list.Count} container(s) ({running} running)."
                }
            ];
        }
        catch (Exception ex)
        {
            return
            [
                new DiagnosticCheck
                {
                    Title = $"Container Engine ({ep.DisplayLabel})",
                    Severity = DiagnosticSeverity.Warning,
                    Detail = SecurityValidator.RedactSensitiveText(ex.Message)
                }
            ];
        }
    }

    public async Task<bool> PruneStoppedContainersAsync(CancellationToken ct = default)
    {
        var ep = DetectActiveEndpoint();
        if (ep is null) return false;

        using var http = CreateIpcHttpClient(ep);
        using var resp = await http.PostAsync("http://localhost/containers/prune", content: null, ct);
        return resp.IsSuccessStatusCode;
    }

    private async Task SendContainerPostAsync(string resourceId, string actionQuery, CancellationToken ct)
    {
        var safeId = SecurityValidator.ValidateContainerId(resourceId, nameof(resourceId));
        var ep = DetectActiveEndpoint()
            ?? throw new InvalidOperationException("No active Docker or Podman IPC socket was found.");

        using var http = CreateIpcHttpClient(ep);
        using var resp = await http.PostAsync($"http://localhost/containers/{safeId}/{actionQuery}", content: null, ct);
        // HTTP 304 means container is already in target state
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 304)
        {
            throw new InvalidOperationException($"Container action '{actionQuery}' returned HTTP {(int)resp.StatusCode}.");
        }
    }

    private static SocketEndpoint? DetectActiveEndpoint()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            foreach (var pipe in WindowsPipeCandidates)
            {
                if (File.Exists($@"\\.\pipe\{pipe}"))
                {
                    return new SocketEndpoint(IsNamedPipe: true, pipe, $@"\\.\pipe\{pipe}");
                }
            }
            return null;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] unixCandidates =
        [
            "/var/run/docker.sock",
            "/run/podman/podman.sock",
            Path.Combine(home, ".docker", "run", "docker.sock")
        ];

        foreach (var sock in unixCandidates)
        {
            if (File.Exists(sock))
            {
                return new SocketEndpoint(IsNamedPipe: false, sock, sock);
            }
        }

        return null;
    }

    private static HttpClient CreateIpcHttpClient(SocketEndpoint ep)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, token) =>
            {
                if (ep.IsNamedPipe)
                {
                    var pipeStream = new NamedPipeClientStream(
                        serverName: ".",
                        pipeName: ep.PathOrPipeName,
                        direction: PipeDirection.InOut,
                        options: PipeOptions.Asynchronous);
                    await pipeStream.ConnectAsync(200, token);
                    return pipeStream;
                }

                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(ep.PathOrPipeName), token);
                return new NetworkStream(socket, ownsSocket: true);
            }
        };

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
    }
}
