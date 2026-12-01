using System.Text;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Renci.SshNet;
using Renci.SshNet.Common;
using VDesk.Application.Localization;
using VDesk.Domain;
using VDesk.UI.Shared.Abstractions;

namespace VDesk.Transports.Ssh;

public sealed class SshSessionView : UserControl, ISessionControlHandle
{
    private readonly ConnectionNode _node;
    private readonly string? _vaultSecret;
    private readonly KnownHostsStore _knownHosts;
    private readonly Action<string> _onStatus;

    private readonly VtTerminalCanvas _terminal;
    private readonly TextBox _passwordPromptBox;
    private readonly Border _authBanner;
    private readonly Border _tofuBanner;
    private readonly TextBlock _tofuSummaryText;
    private readonly Border _sftpDrawer;
    private readonly SftpTreeExplorer _sftpExplorer;

    private SshClient? _sshClient;
    private ShellStream? _shellStream;
    private SftpVirtualFileSystem? _sftpVfs;
    private List<IDisposable> _authDisposables = [];
    private CancellationTokenSource? _readCts;
    private Channel<byte[]>? _txChannel;
    private TaskCompletionSource<bool>? _pendingTofuTcs;
    private HostKeyEvaluation? _pendingEval;
    private string? _interactivePassword;
    private string? _overrideKeyFilePath;
    private bool _wasInteractiveAttempt;
    private bool _isTearingDown;
    private int _cleanExitSignaled;
    private bool _disposed;

    public Control View => this;
    public VtTerminalCanvas Terminal => _terminal;
    public bool UseEnhancedMode { get; set; } = true;
    public event Action? ExitedCleanly;
    public event Action<RemoteHostTelemetry>? RemoteTelemetryUpdated;
    public event Action<SessionErrorDiagnostic?>? ErrorDiagnosticReported;
    public event Action<VerifiedInteractiveLogin>? InteractiveLoginSucceeded;

    public SshSessionView(
        ConnectionNode node,
        string? decryptedSecret,
        KnownHostsStore knownHosts,
        Action<string> onStatus)
    {
        _node = node;
        _vaultSecret = decryptedSecret;
        _knownHosts = knownHosts;
        _onStatus = onStatus;

        Background = new SolidColorBrush(VtScreenBuffer.DefaultBg);

        // 1. Auth Prompt Banner (only shown until authenticated if no Vault secret was linked)
        _passwordPromptBox = new TextBox
        {
            PasswordChar = '●',
            PlaceholderText = $"SSH Password for {node.Username ?? "root"}@{node.Host}",
            Width = 260,
            Classes = { "clean" }
        };
        _passwordPromptBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) SubmitInteractivePassword();
        };

        var authConnectBtn = new Button { Content = LocalizationService.T("Action.Connect"), Classes = { "primary" } };
        authConnectBtn.Click += (_, _) => SubmitInteractivePassword();

        var pickKeyBtn = new Button { Content = LocalizationService.T("Ssh.BrowseKeyBtn"), Classes = { "subtle" } };
        pickKeyBtn.Click += async (_, _) => await PickAndConnectWithKeyAsync();

        var autoKeyPath = SshAuthBuilder.DetectDefaultUserSshKeyPath();
        var defaultKeyBtn = new Button
        {
            Content = autoKeyPath ?? "~/.ssh",
            Classes = { "ghost" },
            IsVisible = autoKeyPath is not null
        };
        defaultKeyBtn.Click += (_, _) => ConnectWithDefaultKey(autoKeyPath);

        var canAutoConnect = SshAuthBuilder.CanConnectWithoutPrompt(node, _vaultSecret);

        _authBanner = new Border
        {
            IsVisible = !canAutoConnect,
            Background = new SolidColorBrush(Color.Parse("#171B26")),
            BorderBrush = new SolidColorBrush(Color.Parse("#242A3A")),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 8),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"SSH {node.Username ?? Environment.UserName}@{node.Host}:{node.Port}",
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    _passwordPromptBox,
                    authConnectBtn,
                    pickKeyBtn,
                    defaultKeyBtn
                }
            }
        };

        // 2. TOFU Host-Key Verification Banner (MITM Defense)
        _tofuSummaryText = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.Parse("#F59E0B"))
        };
        var trustBtn = new Button { Content = LocalizationService.T("Ssh.TrustAndPin"), Classes = { "primary" } };
        trustBtn.Click += (_, _) => ResolveTofuDecision(trust: true);
        var rejectBtn = new Button { Content = LocalizationService.T("Action.Cancel"), Classes = { "subtle" } };
        rejectBtn.Click += (_, _) => ResolveTofuDecision(trust: false);

        _tofuBanner = new Border
        {
            IsVisible = false,
            Background = new SolidColorBrush(Color.Parse("#1F1A12")),
            BorderBrush = new SolidColorBrush(Color.Parse("#F59E0B")),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 10),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    _tofuSummaryText,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { trustBtn, rejectBtn } }
                }
            }
        };

        // 3. True Direct-Input VT100/Xterm Terminal Canvas (NO separate bottom input box!)
        _terminal = new VtTerminalCanvas
        {
            AllowClipboardPaste = node.SecurityPolicy.AllowClipboard,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _terminal.UserBytesEntered += SendRawBytes;
        _terminal.TerminalGridResized += (cols, rows, w, h) =>
        {
            try
            {
                if (_shellStream is not null && _sshClient is { IsConnected: true })
                {
                    _shellStream.ChangeWindowSize(cols, rows, w, h);
                    _onStatus($"SSH Active · {cols}×{rows}");
                }
            }
            catch { /* ignore resize before channel open */ }
        };

        // 4. Collapsible Hierarchical Lazy-Loading SFTP Tree Drawer + Subtle Floating Top-Right SFTP Toggle Pill
        _sftpExplorer = new SftpTreeExplorer(showCloseButton: true);
        _sftpDrawer = new Border
        {
            IsVisible = false,
            Width = 296,
            Background = new SolidColorBrush(Color.Parse("#12151E")),
            BorderBrush = new SolidColorBrush(Color.Parse("#242A3A")),
            BorderThickness = new Thickness(1, 0, 0, 0),
            Padding = new Thickness(10),
            Child = _sftpExplorer
        };
        _sftpExplorer.CloseRequested += () =>
        {
            _sftpDrawer.IsVisible = false;
            _terminal.Focus();
        };
        _sftpExplorer.CdInTerminalRequested += path =>
        {
            if (string.IsNullOrEmpty(path) || path.Any(c => c < 0x20 || c == 0x7F))
            {
                _onStatus(LocalizationService.T("Ssh.ErrControlCharsCd"));
                return;
            }
            var escaped = "'" + path.Replace("'", "'\\''") + "'";
            SendRawBytes(Encoding.UTF8.GetBytes($"cd -- {escaped}\r"));
            _terminal.Focus();
        };
        _sftpExplorer.StatusMessageChanged += msg => _onStatus(msg);

        var sftpFloatingBtn = new Button
        {
            Content = "SFTP",
            Classes = { "subtle" },
            Padding = new Thickness(8, 3),
            FontSize = 10,
            Opacity = 0.85,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 12, 0)
        };
        sftpFloatingBtn.Click += async (_, _) =>
        {
            _sftpDrawer.IsVisible = !_sftpDrawer.IsVisible;
            if (_sftpDrawer.IsVisible)
            {
                await _sftpExplorer.EnsureInitializedAsync();
            }
            else
            {
                _terminal.Focus();
            }
        };

        var terminalWithOverlay = new Grid
        {
            Children = { _terminal, sftpFloatingBtn }
        };
        Grid.SetRow(terminalWithOverlay, 2);

        var leftStack = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*"),
            Children = { _authBanner, _tofuBanner, terminalWithOverlay }
        };
        Grid.SetRow(_authBanner, 0);
        Grid.SetRow(_tofuBanner, 1);

        var rootSplit = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { leftStack, _sftpDrawer }
        };
        Grid.SetColumn(leftStack, 0);
        Grid.SetColumn(_sftpDrawer, 1);

        Content = new ThemeVariantScope
        {
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
            Child = rootSplit
        };

        if (canAutoConnect)
        {
            _ = StartConnectionAsync(_vaultSecret);
        }
        else
        {
            _onStatus(LocalizationService.T("Ssh.PromptEnterCreds"));
        }
    }

    public void Reconnect()
    {
        var secret = _vaultSecret ?? _interactivePassword;
        if (!string.IsNullOrEmpty(secret) || !string.IsNullOrWhiteSpace(_overrideKeyFilePath ?? _node.PrivateKeyPath))
        {
            _ = StartConnectionAsync(secret);
        }
        else
        {
            _authBanner.IsVisible = true;
            _passwordPromptBox.Focus();
        }
    }

    public void FitResolution() => _terminal.SyncGridToBounds();

    private void ConnectWithDefaultKey(string? autoKeyPath)
    {
        if (autoKeyPath is null) return;
        _overrideKeyFilePath = autoKeyPath;
        _wasInteractiveAttempt = true;
        _authBanner.IsVisible = false;
        _ = StartConnectionAsync(_passwordPromptBox.Text);
    }

    private async Task PickAndConnectWithKeyAsync()
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;
        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select SSH Private Key (id_ed25519 / id_rsa / .pem)",
            AllowMultiple = false
        });

        var picked = files.FirstOrDefault();
        if (picked is null) return;

        var chosen = picked.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(chosen))
        {
            _overrideKeyFilePath = chosen;
            _wasInteractiveAttempt = true;
            var pass = _passwordPromptBox.Text;
            _passwordPromptBox.Text = string.Empty;
            _authBanner.IsVisible = false;
            await StartConnectionAsync(pass);
            return;
        }

        // Android SAF (content:// URI) has no local filesystem path: read PEM into memory with zero disk touch!
        await using var stream = await picked.OpenReadAsync();
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buf)) > 0)
        {
            if (ms.Length + read > 65536)
            {
                _onStatus(LocalizationService.T("Vault.ErrKeyFileTooLarge"));
                return;
            }
            ms.Write(buf, 0, read);
        }

        var pemText = Encoding.UTF8.GetString(ms.ToArray());
        if (string.IsNullOrWhiteSpace(pemText)) return;

        _overrideKeyFilePath = null;
        _interactivePassword = pemText;
        _wasInteractiveAttempt = true;
        _passwordPromptBox.Text = string.Empty;
        _authBanner.IsVisible = false;
        await StartConnectionAsync(pemText);
    }

    private void SubmitInteractivePassword()
    {
        var pwd = _passwordPromptBox.Text;
        if (string.IsNullOrEmpty(pwd) && string.IsNullOrWhiteSpace(_overrideKeyFilePath ?? _node.PrivateKeyPath)) return;
        _interactivePassword = pwd;
        _wasInteractiveAttempt = true;
        _passwordPromptBox.Text = string.Empty;
        _authBanner.IsVisible = false;
        _ = StartConnectionAsync(pwd);
    }

    private async Task StartConnectionAsync(string? secret)
    {
        await TearDownSessionAsync();
        _terminal.ClearAll();
        _terminal.FeedOutput($"\x1b[90m[{AppBranding.DisplayName} SSH] Connecting to {_node.Host}:{_node.Port}...\x1b[0m\r\n");
        _onStatus("Connecting SSH...");

        _readCts = new CancellationTokenSource();
        var ct = _readCts.Token;

        try
        {
            var (connInfo, disposables) = SshAuthBuilder.BuildConnectionInfo(_node, secret, _overrideKeyFilePath);
            _authDisposables = disposables;

            _sshClient = new SshClient(connInfo)
            {
                KeepAliveInterval = TimeSpan.FromSeconds(25)
            };
            _sshClient.HostKeyReceived += OnHostKeyReceived;

            await _sshClient.ConnectAsync(ct);

            _terminal.SyncGridToBounds();
            var cols = (uint)_terminal.Buffer.Cols;
            var rows = (uint)_terminal.Buffer.Rows;
            _cleanExitSignaled = 0;
            _shellStream = _sshClient.CreateShellStream("xterm-256color", cols, rows, 960, 640, 65536);
            _shellStream.Closed += OnShellClosed;
            _sftpVfs = new SftpVirtualFileSystem(connInfo, OnHostKeyReceived);
            _sftpExplorer.Attach(_sftpVfs);

            _txChannel = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
            _ = RunRxPumpAsync(_shellStream, ct);
            _ = RunTxPumpAsync(_shellStream, _txChannel, ct);
            _ = RunRemoteTelemetryLoopAsync(_sshClient, ct);
            ErrorDiagnosticReported?.Invoke(null);

            if (_wasInteractiveAttempt && string.IsNullOrEmpty(_vaultSecret) &&
                (!string.IsNullOrEmpty(secret) || !string.IsNullOrWhiteSpace(_overrideKeyFilePath)))
            {
                _wasInteractiveAttempt = false;
                InteractiveLoginSucceeded?.Invoke(new VerifiedInteractiveLogin(
                    connInfo.Username,
                    secret ?? string.Empty,
                    _overrideKeyFilePath));
            }

            if (_sftpDrawer.IsVisible)
            {
                _ = _sftpExplorer.EnsureInitializedAsync();
            }

            _onStatus($"SSH Active · {connInfo.Username}@{_node.Host}:{connInfo.Port} ({cols}×{rows})");
            _terminal.Focus();
        }
        catch (SshPassPhraseNullOrEmptyException)
        {
            _terminal.FeedOutput($"\r\n\x1b[33m{LocalizationService.T("Ssh.KeyPassphraseNotice")}\x1b[0m\r\n");
            _passwordPromptBox.PlaceholderText = LocalizationService.T("Ssh.KeyPassphraseHint");
            _authBanner.IsVisible = true;
            _passwordPromptBox.Focus();
            _onStatus("SSH key passphrase required.");
        }
        catch (Exception ex)
        {
            var safe = SecurityValidator.RedactSensitiveText(ex.Message);
            _terminal.FeedOutput($"\r\n\x1b[31m[SSH Error] {safe}\x1b[0m\r\n");
            _onStatus($"SSH disconnected: {safe}");
            _authBanner.IsVisible = !SshAuthBuilder.CanConnectWithoutPrompt(_node, _vaultSecret) || ex is SshAuthenticationException;
            var authMode = !string.IsNullOrWhiteSpace(_overrideKeyFilePath ?? _node.PrivateKeyPath)
                ? "SSH Private Key File"
                : (!string.IsNullOrEmpty(secret) ? "Vault / Interactive Secret" : "None");
            ErrorDiagnosticReported?.Invoke(SessionErrorDiagnostic.FromException(LocalizationService.T("Ssh.ConnErrorTitle"), _node, ex, $"AuthMode={authMode}"));
        }
    }

    private void OnHostKeyReceived(object? sender, HostKeyEventArgs e)
    {
        var port = _node.Port > 0 ? _node.Port : 22;
        var eval = _knownHosts.Evaluate(_node.Host, port, e.HostKeyName, e.HostKey);

        if (eval.Status == HostKeyCheckStatus.TrustedMatch)
        {
            e.CanTrust = true;
            return;
        }

        if (eval.Status == HostKeyCheckStatus.MismatchDanger)
        {
            e.CanTrust = false;
            Dispatcher.UIThread.Post(() =>
            {
                _terminal.FeedOutput(
                    $"\r\n\x1b[31;1m[SECURITY BLOCK] REMOTE HOST IDENTIFICATION HAS CHANGED for {eval.EndpointKey}!\x1b[0m\r\n" +
                    $"Expected: {eval.ExpectedFingerprint}\r\n" +
                    $"Presented ({eval.Algorithm}): {eval.PresentedFingerprint}\r\n");
            });
            return;
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingTofuTcs = tcs;
        _pendingEval = eval;

        Dispatcher.UIThread.Post(() =>
        {
            _tofuSummaryText.Text =
                $"Unknown SSH Host Key for {eval.EndpointKey}\n" +
                $"Algorithm: {eval.Algorithm}  |  Fingerprint: {eval.PresentedFingerprint}\n" +
                "Verify this fingerprint before trusting and pinning it to known_hosts.json.";
            _tofuBanner.IsVisible = true;
        });

        e.CanTrust = tcs.Task.GetAwaiter().GetResult();
    }

    private void ResolveTofuDecision(bool trust)
    {
        _tofuBanner.IsVisible = false;
        if (trust && _pendingEval is not null)
        {
            var port = _node.Port > 0 ? _node.Port : 22;
            _knownHosts.PinHostKey(_node.Host, port, _pendingEval.Algorithm, _pendingEval.PresentedFingerprint);
        }

        _pendingTofuTcs?.TrySetResult(trust);
        _pendingTofuTcs = null;
        _pendingEval = null;
        _terminal.Focus();
    }

    private async Task RunRxPumpAsync(ShellStream stream, CancellationToken ct)
    {
        try
        {
            await Task.Run(() =>
            {
                var buf = new byte[65536];
                while (!ct.IsCancellationRequested && stream.CanRead)
                {
                    var read = stream.Read(buf, 0, buf.Length);
                    if (read <= 0)
                    {
                        SignalCleanExitOnce();
                        break;
                    }
                    _terminal.EnqueueUtf8Bytes(buf.AsSpan(0, read));
                }
            }, ct);
        }
        catch (OperationCanceledException)
        {
            // Normal teardown
        }
        catch (ObjectDisposedException)
        {
            // Stream closed during teardown
        }
        catch (Exception ex)
        {
            if (!_isTearingDown && !_disposed)
            {
                var safe = SecurityValidator.RedactSensitiveText(ex.Message);
                _terminal.EnqueueText($"\r\n\x1b[31m[Read Error] {safe}\x1b[0m\r\n");
            }
        }
    }

    private async Task RunRemoteTelemetryLoopAsync(SshClient client, CancellationToken ct)
    {
        try
        {
            await Task.Delay(1200, ct);
            long prevTotal = 0, prevIdle = 0;

            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4.5));
            var isFirstSample = true;

            while (!ct.IsCancellationRequested && client.IsConnected)
            {
                var snap = await Task.Run(() => SampleLinuxProcOnce(client), ct);
                if (snap is null) break; // Non-Linux SSH endpoint: stop polling quietly

                var (total, idle, usedGb, totalGb) = snap.Value;
                if (isFirstSample)
                {
                    prevTotal = total;
                    prevIdle = idle;
                    isFirstSample = false;
                    await Task.Delay(350, ct);
                    var second = await Task.Run(() => SampleLinuxProcOnce(client), ct);
                    if (second is not null)
                    {
                        (total, idle, usedGb, totalGb) = second.Value;
                    }
                }

                var dTotal = Math.Max(1L, total - prevTotal);
                var dIdle = Math.Clamp(idle - prevIdle, 0L, dTotal);
                prevTotal = total;
                prevIdle = idle;

                var cpuPct = Math.Clamp((dTotal - dIdle) * 100.0 / dTotal, 0.0, 100.0);
                RemoteTelemetryUpdated?.Invoke(new RemoteHostTelemetry(cpuPct, usedGb, totalGb));

                if (!await timer.WaitForNextTickAsync(ct)) break;
            }
        }
        catch
        {
            // Best-effort remote host telemetry; never interrupt terminal session
        }
    }

    private static (long Total, long Idle, double UsedGb, double TotalGb)? SampleLinuxProcOnce(SshClient client)
    {
        try
        {
            if (!client.IsConnected) return null;
            using var cmd = client.CreateCommand("head -n 1 /proc/stat 2>/dev/null; grep -E '^(MemTotal|MemAvailable):' /proc/meminfo 2>/dev/null");
            cmd.CommandTimeout = TimeSpan.FromSeconds(3);
            var output = cmd.Execute();
            if (string.IsNullOrWhiteSpace(output) || !output.StartsWith("cpu ", StringComparison.Ordinal))
            {
                return null;
            }

            long total = 0, idle = 0, memTotalKb = 0, memAvailKb = 0;
            foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (rawLine.StartsWith("cpu ", StringComparison.Ordinal))
                {
                    var fields = rawLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    for (var i = 1; i < fields.Length && i <= 8; i++)
                    {
                        if (long.TryParse(fields[i], out var v))
                        {
                            total += v;
                            if (i is 4 or 5) idle += v; // idle + iowait
                        }
                    }
                }
                else if (rawLine.StartsWith("MemTotal:", StringComparison.Ordinal))
                {
                    memTotalKb = ParseProcKb(rawLine);
                }
                else if (rawLine.StartsWith("MemAvailable:", StringComparison.Ordinal))
                {
                    memAvailKb = ParseProcKb(rawLine);
                }
            }

            if (total <= 0) return null;
            var totalGb = memTotalKb / (1024.0 * 1024.0);
            var usedGb = Math.Max(0.0, (memTotalKb - memAvailKb) / (1024.0 * 1024.0));
            return (total, idle, usedGb, totalGb);
        }
        catch
        {
            return null;
        }
    }

    private static long ParseProcKb(string line)
    {
        foreach (var part in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (long.TryParse(part, out var kb)) return kb;
        }
        return 0;
    }

    private void OnShellClosed(object? sender, EventArgs e)
    {
        _terminal.EnqueueText("\r\n\x1b[90m[SSH session closed]\x1b[0m\r\n");
        SignalCleanExitOnce();
    }

    private async Task RunTxPumpAsync(ShellStream stream, Channel<byte[]> channel, CancellationToken ct)
    {
        try
        {
            await Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && stream.CanWrite && await channel.Reader.WaitToReadAsync(ct))
                {
                    var wroteAny = false;
                    while (channel.Reader.TryRead(out var chunk))
                    {
                        if (chunk.Length > 0)
                        {
                            stream.Write(chunk, 0, chunk.Length);
                            wroteAny = true;
                        }
                    }
                    if (wroteAny)
                    {
                        stream.Flush();
                    }
                }
            }, ct);
        }
        catch (OperationCanceledException)
        {
            // Normal teardown
        }
        catch (Exception ex)
        {
            if (!_isTearingDown && !_disposed)
            {
                var safe = SecurityValidator.RedactSensitiveText(ex.Message);
                _terminal.EnqueueText($"\r\n\x1b[31m[Write Error] {safe}\x1b[0m\r\n");
            }
        }
    }

    private void SendRawBytes(byte[] bytes)
    {
        if (bytes.Length == 0 || _shellStream is null || !_shellStream.CanWrite) return;
        _txChannel?.Writer.TryWrite(bytes);
    }

    private void SignalCleanExitOnce()
    {
        if (_disposed || _isTearingDown) return;
        if (Interlocked.Exchange(ref _cleanExitSignaled, 1) == 0)
        {
            ExitedCleanly?.Invoke();
        }
    }

    private async Task TearDownSessionAsync()
    {
        _isTearingDown = true;
        try
        {
        _pendingTofuTcs?.TrySetResult(false);
        _txChannel?.Writer.TryComplete();
        _txChannel = null;
        if (_readCts is not null)
        {
            await _readCts.CancelAsync();
            _readCts.Dispose();
            _readCts = null;
        }

        _sftpExplorer.Attach(null);
        if (_sftpVfs is not null)
        {
            await _sftpVfs.DisposeAsync();
            _sftpVfs = null;
        }

        if (_shellStream is not null)
        {
            _shellStream.Closed -= OnShellClosed;
            _shellStream.Dispose();
            _shellStream = null;
        }

        if (_sshClient is not null)
        {
            try { if (_sshClient.IsConnected) _sshClient.Disconnect(); } catch { /* ignore */ }
            _sshClient.Dispose();
            _sshClient = null;
        }
        foreach (var d in _authDisposables) { try { d.Dispose(); } catch { } }
        _authDisposables.Clear();
        }
        finally
        {
            _isTearingDown = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _terminal.StopTimers();
        _pendingTofuTcs?.TrySetResult(false);
        _txChannel?.Writer.TryComplete();
        _txChannel = null;
        _readCts?.Cancel();
        _readCts?.Dispose();
        if (_shellStream is not null)
        {
            _shellStream.Closed -= OnShellClosed;
            _shellStream.Dispose();
        }
        _sftpExplorer.Attach(null);
        if (_sftpVfs is not null) _ = _sftpVfs.DisposeAsync();
        if (_sshClient is not null)
        {
            try { if (_sshClient.IsConnected) _sshClient.Disconnect(); } catch { /* ignore */ }
            _sshClient.Dispose();
        }
        foreach (var d in _authDisposables) { try { d.Dispose(); } catch { } }
        _authDisposables.Clear();
    }

    public static async Task<IRemoteTerminalBridge> ConnectRemoteBridgeAsync(
        ConnectionNode node,
        string? decryptedSecret,
        KnownHostsStore knownHosts,
        CancellationToken ct)
    {
        var (connInfo, disposables) = SshAuthBuilder.BuildConnectionInfo(node, decryptedSecret);
        var client = new SshClient(connInfo) { KeepAliveInterval = TimeSpan.FromSeconds(25) };
        try
        {
            client.HostKeyReceived += (_, e) =>
            {
                var port = node.Port > 0 ? node.Port : 22;
                var eval = knownHosts.Evaluate(node.Host, port, e.HostKeyName, e.HostKey);
                e.CanTrust = eval.Status == HostKeyCheckStatus.TrustedMatch ||
                             (eval.Status != HostKeyCheckStatus.MismatchDanger && !node.SecurityPolicy.VerifyServerIdentity);
            };
            await client.ConnectAsync(ct);
            var shell = client.CreateShellStream("xterm-256color", 92, 30, 800, 600, 65536);
            return new SshRemoteBridge(client, shell, disposables);
        }
        catch
        {
            try { client.Dispose(); } catch { }
            foreach (var d in disposables) { try { d.Dispose(); } catch { } }
            throw;
        }
    }

    private sealed class SshRemoteBridge(SshClient client, ShellStream shell, List<IDisposable> disposables) : IRemoteTerminalBridge
    {
        public Task WriteInputAsync(ReadOnlyMemory<byte> utf8Bytes, CancellationToken ct) =>
            Task.Run(() =>
            {
                var arr = utf8Bytes.ToArray();
                shell.Write(arr, 0, arr.Length);
                shell.Flush();
            }, ct);

        public Task<int> ReadOutputAsync(Memory<byte> buffer, CancellationToken ct) =>
            Task.Run(() =>
            {
                var tmp = new byte[Math.Min(buffer.Length, 16384)];
                var n = shell.Read(tmp, 0, tmp.Length);
                if (n > 0) tmp.AsMemory(0, n).CopyTo(buffer);
                return n;
            }, ct);

        public void Resize(int cols, int rows)
        {
            try { shell.ChangeWindowSize((uint)cols, (uint)rows, 800, 600); } catch { }
        }

        public ValueTask DisposeAsync()
        {
            try { shell.Dispose(); } catch { }
            try { if (client.IsConnected) client.Disconnect(); } catch { }
            try { client.Dispose(); } catch { }
            foreach (var d in disposables) { try { d.Dispose(); } catch { } }
            return ValueTask.CompletedTask;
        }
    }
}

public sealed class SshSessionViewFactory : ISessionViewFactory
{
    private readonly KnownHostsStore _knownHosts;

    public SshSessionViewFactory(KnownHostsStore knownHosts)
    {
        _knownHosts = knownHosts;
    }

    public bool CanHandle(TransportKind kind) => kind == TransportKind.Ssh;

    public ISessionControlHandle CreateSession(ConnectionNode node, string? decryptedSecret, Action<string> onStatus) =>
        new SshSessionView(node, decryptedSecret, _knownHosts, onStatus);
}

