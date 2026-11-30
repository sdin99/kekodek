using System.Text;
using System.Threading.Channels;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using VDesk.Application.Localization;
using VDesk.Domain;
using VDesk.Transports.Ssh;
using VDesk.UI.Shared.Abstractions;

namespace VDesk.Engines.Wsl;

public sealed class LocalPtySessionView : UserControl, ISessionControlHandle
{
    private readonly ConnectionNode _node;
    private readonly Action<string> _onStatus;
    private readonly VtTerminalCanvas _terminal;

    private Win32ConPtySession? _pty;
    private CancellationTokenSource? _readCts;
    private Channel<byte[]>? _txChannel;
    private int _cleanExitSignaled;
    private bool _isRestarting;
    private bool _disposed;

    public Control View => this;
    public bool UseEnhancedMode { get; set; } = true;
    public event Action? ExitedCleanly;
    public event Action<SessionErrorDiagnostic?>? ErrorDiagnosticReported;

    public LocalPtySessionView(ConnectionNode node, Action<string> onStatus)
    {
        _node = node;
        _onStatus = onStatus;
        Background = new SolidColorBrush(VtScreenBuffer.DefaultBg);

        _terminal = new VtTerminalCanvas
        {
            AllowClipboardPaste = node.SecurityPolicy.AllowClipboard,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        _terminal.UserBytesEntered += bytes =>
        {
            if (bytes.Length > 0)
            {
                _txChannel?.Writer.TryWrite(bytes);
            }
        };

        _terminal.TerminalGridResized += (cols, rows, _, _) =>
        {
            _pty?.Resize((short)cols, (short)rows);
            _onStatus($"PTY Active · {cols}×{rows}");
        };

        Content = _terminal;
        Dispatcher.UIThread.Post(StartPty, DispatcherPriority.Background);
    }

    public void Reconnect()
    {
        if (_disposed) return;
        _isRestarting = true;
        try
        {
            StopPty();
            _terminal.ClearAll();
            StartPty();
        }
        finally
        {
            _isRestarting = false;
        }
    }

    public void FitResolution() => _terminal.SyncGridToBounds();

    private void StartPty()
    {
        if (_disposed) return;
        try
        {
            _cleanExitSignaled = 0;
            var cmdLine = BuildSafeCommandLine(_node);
            var cols = (short)_terminal.Buffer.Cols;
            var rows = (short)_terminal.Buffer.Rows;

            _pty = Win32ConPtySession.Start(cmdLine, cols, rows, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            _pty.ProcessExited += SignalCleanExitOnce;

            _readCts = new CancellationTokenSource();
            var token = _readCts.Token;
            var reader = _pty.OutputReader;
            var writer = _pty.InputWriter;

            _txChannel = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
            _ = RunTxPumpAsync(writer, _txChannel, token);
            _ = Task.Run(() => ReadOutputLoop(reader, token), token);
            ErrorDiagnosticReported?.Invoke(null);
            _onStatus($"PTY Active · {cols}×{rows}");
            _terminal.Focus();
        }
        catch (Exception ex)
        {
            var safe = SecurityValidator.RedactSensitiveText(ex.Message);
            _terminal.FeedOutput($"\r\n\x1b[31m[ConPTY Error] {safe}\x1b[0m\r\n");
            _onStatus($"PTY failed: {safe}");
            ErrorDiagnosticReported?.Invoke(SessionErrorDiagnostic.FromException(LocalizationService.T("Pty.ConnErrorTitle"), _node, ex));
        }
    }

    private static async Task RunTxPumpAsync(FileStream writer, Channel<byte[]> channel, CancellationToken ct)
    {
        try
        {
            await Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && await channel.Reader.WaitToReadAsync(ct))
                {
                    var wroteAny = false;
                    while (channel.Reader.TryRead(out var chunk))
                    {
                        if (chunk.Length > 0)
                        {
                            writer.Write(chunk, 0, chunk.Length);
                            wroteAny = true;
                        }
                    }
                    if (wroteAny)
                    {
                        writer.Flush();
                    }
                }
            }, ct);
        }
        catch { /* ignore closed pipe or teardown */ }
    }

    private void ReadOutputLoop(FileStream reader, CancellationToken ct)
    {
        var buf = new byte[65536];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = reader.Read(buf, 0, buf.Length);
                if (read <= 0)
                {
                    SignalCleanExitOnce();
                    break;
                }

                _terminal.EnqueueUtf8Bytes(buf.AsSpan(0, read));
            }
        }
        catch
        {
            SignalCleanExitOnce();
        }
    }

    private void SignalCleanExitOnce()
    {
        if (_disposed || _isRestarting) return;
        if (Interlocked.Exchange(ref _cleanExitSignaled, 1) == 0)
        {
            ExitedCleanly?.Invoke();
        }
    }

    private static string BuildSafeCommandLine(ConnectionNode node)
    {
        if (node.Runtime is { EngineId: "wsl" } rt)
        {
            var safeDistro = SecurityValidator.ValidateSafeResourceName(rt.ResourceId, nameof(rt.ResourceId));
            var wslExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wsl.exe");
            return $"\"{wslExe}\" -d \"{safeDistro}\" --cd ~";
        }

        if (node.Runtime is { EngineId: "containers" } ctr)
        {
            var safeCtrId = SecurityValidator.ValidateContainerId(ctr.ResourceId, nameof(ctr.ResourceId));
            var usePodman = File.Exists(@"\\.\pipe\podman-machine-default") && !File.Exists(@"\\.\pipe\docker_engine");
            var cliPath = ResolveTrustedContainerCliPath(usePodman ? "podman.exe" : "docker.exe");
            return $"\"{cliPath}\" exec -it {safeCtrId} /bin/sh";
        }

        // Local PowerShell PTY fallback
        var psExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
        return $"\"{psExe}\" -NoLogo";
    }

    private static string ResolveTrustedContainerCliPath(string exeName)
    {
        var progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string[] knownLocations =
        [
            Path.Combine(progFiles, "Docker", "Docker", "resources", "bin", exeName),
            Path.Combine(progFiles, "RedHat", "Podman", exeName)
        ];
        foreach (var candidate in knownLocations)
        {
            if (File.Exists(candidate)) return candidate;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawDir == "." || !Path.IsPathFullyQualified(rawDir)) continue;
            var candidate = Path.Combine(rawDir, exeName);
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException($"Trusted '{exeName}' binary was not found in Program Files or qualified PATH directories.");
    }

    private void StopPty()
    {
        _txChannel?.Writer.TryComplete();
        _txChannel = null;
        _readCts?.Cancel();
        _readCts?.Dispose();
        _readCts = null;
        _pty?.Dispose();
        _pty = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _terminal.StopTimers();
        StopPty();
    }

    public static IRemoteTerminalBridge StartRemoteBridge(ConnectionNode node, short cols = 92, short rows = 30)
    {
        var cmdLine = BuildSafeCommandLine(node);
        var pty = Win32ConPtySession.Start(cmdLine, cols, rows, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return new ConPtyRemoteBridge(pty);
    }

    private sealed class ConPtyRemoteBridge(Win32ConPtySession pty) : IRemoteTerminalBridge
    {
        public async Task WriteInputAsync(ReadOnlyMemory<byte> utf8Bytes, CancellationToken ct)
        {
            await pty.InputWriter.WriteAsync(utf8Bytes, ct);
            await pty.InputWriter.FlushAsync(ct);
        }

        public Task<int> ReadOutputAsync(Memory<byte> buffer, CancellationToken ct) =>
            pty.OutputReader.ReadAsync(buffer, ct).AsTask();

        public void Resize(int cols, int rows) =>
            pty.Resize((short)cols, (short)rows);

        public ValueTask DisposeAsync()
        {
            pty.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

public sealed class LocalPtySessionViewFactory : ISessionViewFactory
{
    public bool CanHandle(TransportKind kind) => kind == TransportKind.LocalPty;

    public ISessionControlHandle CreateSession(ConnectionNode node, string? decryptedSecret, Action<string> onStatus) =>
        new LocalPtySessionView(node, onStatus);
}

