using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Renci.SshNet.Common;
using VDesk.Application.Abstractions;
using VDesk.Application.Localization;
using VDesk.Domain;
using VDesk.Transports.Ssh;
using VDesk.UI.Shared.Abstractions;

namespace VDesk.Transports.Ftp;

public sealed class DualPaneFileTransferView : UserControl, ISessionControlHandle
{
    private readonly ConnectionNode _node;
    private readonly string? _vaultSecret;
    private readonly KnownHostsStore _knownHosts;
    private readonly Action<string> _onStatus;

    private readonly Border _authBanner;
    private readonly TextBox _passwordBox;
    private readonly Border _tofuBanner;
    private readonly TextBlock _tofuText;
    private readonly LocalVirtualFileSystem _localVfs = new();
    private readonly SftpTreeExplorer _localTree;
    private readonly SftpTreeExplorer _remoteTree;

    private IVirtualFileSystem? _vfs;
    private List<IDisposable> _authDisposables = [];
    private string? _interactiveSecret;
    private bool _wasInteractiveAttempt;
    private TaskCompletionSource<bool>? _tofuTcs;
    private HostKeyEvaluation? _pendingEval;
    private bool _disposed;

    public Control View => this;
    public bool UseEnhancedMode { get; set; } = true;
    public event Action? ExitedCleanly { add { } remove { } }
    public event Action<SessionErrorDiagnostic?>? ErrorDiagnosticReported;
    public event Action<VerifiedInteractiveLogin>? InteractiveLoginSucceeded;

    public DualPaneFileTransferView(
        ConnectionNode node,
        string? decryptedSecret,
        KnownHostsStore knownHosts,
        Action<string> onStatus)
    {
        _node = node;
        _vaultSecret = decryptedSecret;
        _knownHosts = knownHosts;
        _onStatus = onStatus;

        Background = new SolidColorBrush(Color.Parse("#0B0D12"));

        var protoUpper = node.Transport.ToString().ToUpperInvariant();

        // Auth Banner
        _passwordBox = new TextBox
        {
            PasswordChar = '●',
            PlaceholderText = $"{protoUpper} Password",
            Width = 240,
            Classes = { "clean" }
        };
        _passwordBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) SubmitPassword();
        };
        var connectBtn = new Button { Content = "Connect", Classes = { "primary" } };
        connectBtn.Click += (_, _) => SubmitPassword();

        var canAutoConnect = node.Transport == TransportKind.Sftp
            ? SshAuthBuilder.CanConnectWithoutPrompt(node, _vaultSecret)
            : !string.IsNullOrEmpty(_vaultSecret);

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
                        Text = $"{protoUpper} {node.Username ?? "anonymous"}@{node.Host}:{node.Port}",
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    _passwordBox,
                    connectBtn
                }
            }
        };

        // SFTP TOFU Banner
        _tofuText = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.Parse("#F59E0B"))
        };
        var trustBtn = new Button { Content = "Trust & Pin Key", Classes = { "primary" } };
        trustBtn.Click += (_, _) => FinishTofu(true);
        var rejectBtn = new Button { Content = "Reject", Classes = { "subtle" } };
        rejectBtn.Click += (_, _) => FinishTofu(false);

        _tofuBanner = new Border
        {
            IsVisible = false,
            Background = new SolidColorBrush(Color.Parse("#1F1A12")),
            BorderBrush = new SolidColorBrush(Color.Parse("#F59E0B")),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 8),
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    _tofuText,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { trustBtn, rejectBtn } }
                }
            }
        };

        // Left Pane: Hierarchical Lazy-Loading Local Host File Tree
        var defaultLocalHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _localTree = new SftpTreeExplorer(
            showCloseButton: false,
            title: LocalizationService.Tf("Vfs.LocalTreeTitleFmt", Environment.MachineName),
            isLocalSourceMode: true)
        {
            QuickUploadFromLocalCallback = UploadLocalFileAsync
        };
        _localTree.StatusMessageChanged += msg => _onStatus(msg);
        _localTree.Attach(_localVfs, homeDirectory: defaultLocalHome);

        var leftPane = new Border
        {
            Padding = new Thickness(12),
            BorderBrush = new SolidColorBrush(Color.Parse("#242A3A")),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = _localTree
        };

        // Right Pane: Hierarchical Lazy-Loading Remote Tree (SFTP / FTP / FTPS)
        _remoteTree = new SftpTreeExplorer(
            showCloseButton: false,
            title: LocalizationService.Tf("Vfs.RemoteTreeTitleFmt", protoUpper, node.Host),
            isLocalSourceMode: false)
        {
            QuickDownloadToLocalCallback = DownloadRemoteFileAsync
        };
        _remoteTree.StatusMessageChanged += msg => _onStatus(msg);

        var rightPane = new Border
        {
            Padding = new Thickness(12),
            Child = _remoteTree
        };

        var dualGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            Children = { leftPane, rightPane }
        };
        Grid.SetColumn(leftPane, 0);
        Grid.SetColumn(rightPane, 1);
        Grid.SetRow(dualGrid, 2);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*"),
            Children = { _authBanner, _tofuBanner, dualGrid }
        };
        Grid.SetRow(_authBanner, 0);
        Grid.SetRow(_tofuBanner, 1);

        Content = new ThemeVariantScope
        {
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
            Child = root
        };

        _ = _localTree.EnsureInitializedAsync();

        if (canAutoConnect)
        {
            _ = ConnectVfsAsync(_vaultSecret);
        }
    }

    public void Reconnect()
    {
        var pwd = _vaultSecret ?? _interactiveSecret;
        if (!string.IsNullOrEmpty(pwd) || (_node.Transport == TransportKind.Sftp && !string.IsNullOrWhiteSpace(_node.PrivateKeyPath)))
        {
            _ = ConnectVfsAsync(pwd);
        }
        else
        {
            _authBanner.IsVisible = true;
        }
    }

    public void FitResolution() { }

    private void SubmitPassword()
    {
        var pwd = _passwordBox.Text;
        if (string.IsNullOrEmpty(pwd) && string.IsNullOrWhiteSpace(_node.PrivateKeyPath)) return;
        _interactiveSecret = pwd;
        _wasInteractiveAttempt = true;
        _passwordBox.Text = string.Empty;
        _authBanner.IsVisible = false;
        _ = ConnectVfsAsync(pwd);
    }

    private async Task ConnectVfsAsync(string? secret)
    {
        _remoteTree.Attach(null);
        if (_vfs is not null)
        {
            await _vfs.DisposeAsync();
            _vfs = null;
        }
        foreach (var d in _authDisposables) { try { d.Dispose(); } catch { } }
        _authDisposables.Clear();

        try
        {
            var user = string.IsNullOrWhiteSpace(_node.Username) ? Environment.UserName : _node.Username.Trim();
            string? initialRemoteHome = null;

            if (_node.Transport == TransportKind.Sftp)
            {
                var (info, disposables) = SshAuthBuilder.BuildConnectionInfo(_node, secret);
                _authDisposables = disposables;
                _vfs = new SftpVirtualFileSystem(info, OnSftpHostKeyReceived);
            }
            else
            {
                var port = _node.Port > 0 ? _node.Port : 21;
                var ftp = new FtpVirtualFileSystem(_node.Host, port, user, secret ?? string.Empty, _node.SecurityPolicy.VerifyServerIdentity);
                await ftp.ConnectIfNeededAsync();
                initialRemoteHome = ftp.WorkingDirectory;
                _vfs = ftp;
            }

            _remoteTree.Attach(_vfs, homeDirectory: initialRemoteHome);
            await _remoteTree.EnsureInitializedAsync();
            ErrorDiagnosticReported?.Invoke(null);
            if (_wasInteractiveAttempt && string.IsNullOrEmpty(_vaultSecret) && !string.IsNullOrEmpty(secret))
            {
                _wasInteractiveAttempt = false;
                InteractiveLoginSucceeded?.Invoke(new VerifiedInteractiveLogin(user, secret));
            }
            _onStatus($"Connected {_node.Transport.ToString().ToUpperInvariant()} · {_node.Host}");
        }
        catch (Exception ex)
        {
            _onStatus($"VFS error: {SecurityValidator.RedactSensitiveText(ex.Message)}");
            _authBanner.IsVisible = true;
            ErrorDiagnosticReported?.Invoke(SessionErrorDiagnostic.FromException(
                LocalizationService.Tf("Vfs.ConnErrorFmt", _node.Transport.ToString().ToUpperInvariant()),
                _node,
                ex));
        }
    }

    private async Task UploadLocalFileAsync(string localFile, string fileName)
    {
        if (_vfs is null)
        {
            _onStatus(LocalizationService.T("Vfs.StatusConnectFirst"));
            return;
        }

        try
        {
            var remoteDir = _remoteTree.CurrentUploadDirectory;
            var baseDir = remoteDir.TrimEnd('/');
            var remoteDest = string.IsNullOrEmpty(baseDir) ? $"/{fileName}" : $"{baseDir}/{fileName}";
            _onStatus(LocalizationService.Tf("Vfs.StatusUploadingFmt", fileName, remoteDest));
            await _vfs.UploadAsync(localFile, remoteDest);
            await _remoteTree.RefreshDirectoryOrTreeAsync(remoteDir);
            _onStatus(LocalizationService.Tf("Vfs.StatusUploadedFmt", fileName, remoteDest));
        }
        catch (Exception ex)
        {
            _onStatus(LocalizationService.Tf("Vfs.StatusUploadFailedFmt", SecurityValidator.RedactSensitiveText(ex.Message)));
        }
    }

    private async Task DownloadRemoteFileAsync(string remoteFull, string safeFileName)
    {
        if (_vfs is null) return;
        try
        {
            if (string.IsNullOrWhiteSpace(safeFileName) ||
                safeFileName.Contains("..", StringComparison.Ordinal) ||
                safeFileName.IndexOfAny(['/', '\\']) >= 0)
            {
                throw new InvalidOperationException("Rejected unsafe remote filename.");
            }

            var localDir = SecurityValidator.ValidateSafeDirectoryPath(_localTree.CurrentUploadDirectory, "LocalDir");
            var localDest = Path.Combine(localDir, safeFileName);
            _onStatus(LocalizationService.Tf("Vfs.StatusDownloadingFmt", $"{safeFileName} → {localDir}"));
            await _vfs.DownloadAsync(remoteFull, localDest);
            await _localTree.RefreshDirectoryOrTreeAsync(localDir);
            _onStatus(LocalizationService.Tf("Vfs.StatusDownloadedFmt", $"{safeFileName} → {localDir}"));
        }
        catch (Exception ex)
        {
            _onStatus(LocalizationService.Tf("Vfs.StatusDownloadFailedFmt", SecurityValidator.RedactSensitiveText(ex.Message)));
        }
    }

    private void OnSftpHostKeyReceived(object? sender, HostKeyEventArgs e)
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
            return;
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _tofuTcs = tcs;
        _pendingEval = eval;
        Dispatcher.UIThread.Post(() =>
        {
            _tofuText.Text = $"Unknown SFTP Host Key for {eval.EndpointKey} ({eval.Algorithm}): {eval.PresentedFingerprint}";
            _tofuBanner.IsVisible = true;
        });
        e.CanTrust = tcs.Task.GetAwaiter().GetResult();
    }

    private void FinishTofu(bool trust)
    {
        _tofuBanner.IsVisible = false;
        if (trust && _pendingEval is not null)
        {
            var port = _node.Port > 0 ? _node.Port : 22;
            _knownHosts.PinHostKey(_node.Host, port, _pendingEval.Algorithm, _pendingEval.PresentedFingerprint);
        }
        _tofuTcs?.TrySetResult(trust);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _localTree.Attach(null);
        _remoteTree.Attach(null);
        _tofuTcs?.TrySetResult(false);
        if (_vfs is not null) _ = _vfs.DisposeAsync();
        foreach (var d in _authDisposables) { try { d.Dispose(); } catch { } }
        _authDisposables.Clear();
    }
}

internal sealed class LocalVirtualFileSystem : IVirtualFileSystem
{
    public string Scheme => "file";

    public Task<IReadOnlyList<VfsEntry>> ListDirectoryAsync(string path, CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<VfsEntry>>(() =>
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                var drives = new List<VfsEntry>();
                foreach (var d in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!d.IsReady) continue;
                        var code = d.Name.TrimEnd('\\');
                        var label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? code : $"{code} ({d.VolumeLabel})";
                        drives.Add(new VfsEntry(label, d.RootDirectory.FullName, IsDirectory: true, SizeBytes: 0, DateTimeOffset.UtcNow));
                    }
                    catch
                    {
                        // Skip inaccessible removable/network drives
                    }
                }
                return drives;
            }

            var safeDir = SecurityValidator.ValidateSafeDirectoryPath(path, nameof(path));
            var dirInfo = new DirectoryInfo(safeDir);
            var entries = new List<VfsEntry>();

            foreach (var fsi in dirInfo.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var attrs = fsi.Attributes;
                    // Skip hidden OS system entries & legacy Windows junctions ($Recycle.Bin, Application Data, etc.)
                    if ((attrs & (FileAttributes.Hidden | FileAttributes.System)) == (FileAttributes.Hidden | FileAttributes.System))
                    {
                        continue;
                    }

                    var isDir = (attrs & FileAttributes.Directory) != 0;
                    var size = !isDir && fsi is FileInfo fi ? fi.Length : 0L;
                    entries.Add(new VfsEntry(
                        fsi.Name,
                        fsi.FullName,
                        isDir,
                        size,
                        new DateTimeOffset(fsi.LastWriteTimeUtc, TimeSpan.Zero)));
                }
                catch
                {
                    // Skip entries blocked by ACL
                }
            }

            return entries
                .OrderByDescending(e => e.IsDirectory)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }, ct);

    public Task UploadAsync(string localPath, string remotePath, IProgress<double>? progress = null, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task DownloadAsync(string remotePath, string localPath, IProgress<double>? progress = null, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task DeleteAsync(string path, bool isDirectory, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException(LocalizationService.T("Vfs.ErrEmptyDeletePath"), nameof(path));
            }

            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && string.Equals(full.TrimEnd('\\') + "\\", root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(LocalizationService.T("Vfs.ErrCannotDeleteDriveRoot"));
            }

            if (isDirectory)
            {
                var safeDir = SecurityValidator.ValidateSafeDirectoryPath(full, nameof(path));
                Directory.Delete(safeDir, recursive: false);
            }
            else
            {
                var safeFile = SecurityValidator.ValidateSafeFilePath(full, [], mustExist: true, nameof(path));
                File.Delete(safeFile);
            }
        }, ct);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class VfsFileTransferSessionFactory : ISessionViewFactory
{
    private readonly KnownHostsStore _knownHosts;

    public VfsFileTransferSessionFactory(KnownHostsStore knownHosts)
    {
        _knownHosts = knownHosts;
    }

    public bool CanHandle(TransportKind kind) => kind is TransportKind.Sftp or TransportKind.Ftp;

    public ISessionControlHandle CreateSession(ConnectionNode node, string? decryptedSecret, Action<string> onStatus) =>
        new DualPaneFileTransferView(node, decryptedSecret, _knownHosts, onStatus);
}
