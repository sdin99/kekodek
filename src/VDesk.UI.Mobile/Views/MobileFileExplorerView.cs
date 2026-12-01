using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VDesk.Application.Abstractions;
using VDesk.Application.Localization;
using VDesk.Domain;
using VDesk.Transports.Ftp;
using VDesk.Transports.Ssh;
using VDesk.UI.Shared.Abstractions;

namespace VDesk.UI.Mobile.Views;

/// <summary>
/// Touch-first single-pane SFTP / FTPS file browser compatible with Android SAF content:// streams.
/// </summary>
public sealed class MobileFileExplorerView : UserControl, ISessionControlHandle
{
    private readonly ConnectionNode _node;
    private readonly string? _secret;
    private readonly KnownHostsStore _knownHosts;
    private readonly Action<string> _onStatus;

    private readonly TextBlock _pathText;
    private readonly ProgressBar _progressBar;
    private readonly StackPanel _entriesStack;
    private readonly Border _authBanner;
    private readonly TextBox _pwdBox;

    private IVirtualFileSystem? _vfs;
    private List<IDisposable> _sshDisposables = [];
    private string _currentPath = "/";
    private string? _interactiveSecret;
    private bool _disposed;

    public Control View => this;
    public bool UseEnhancedMode { get; set; } = true;
    public event Action? ExitedCleanly { add { } remove { } }

    public MobileFileExplorerView(
        ConnectionNode node,
        string? decryptedSecret,
        KnownHostsStore knownHosts,
        Action<string> onStatus)
    {
        _node = node;
        _secret = decryptedSecret;
        _knownHosts = knownHosts;
        _onStatus = onStatus;

        Background = new SolidColorBrush(Color.Parse("#0B0E15"));

        _pwdBox = new TextBox
        {
            PasswordChar = '●',
            PlaceholderText = LocalizationService.T("Vault.SecretPlaceholder"),
            MinWidth = 180,
            Classes = { "clean" }
        };
        var needsPrompt = string.IsNullOrEmpty(_secret) && string.IsNullOrWhiteSpace(_node.PrivateKeyPath);
        var connectBtn = MakeBtn(LocalizationService.T("Action.Connect"), primary: true);

        var authGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Children = { _pwdBox, connectBtn }
        };
        Grid.SetColumn(_pwdBox, 0);
        Grid.SetColumn(connectBtn, 1);

        _authBanner = new Border
        {
            IsVisible = needsPrompt,
            Background = new SolidColorBrush(Color.Parse("#161C2A")),
            Padding = new Thickness(12, 8),
            Child = authGrid
        };

        connectBtn.Click += async (_, _) =>
        {
            _interactiveSecret = _pwdBox.Text ?? string.Empty;
            _pwdBox.Text = string.Empty;
            _authBanner.IsVisible = false;
            await ConnectAndLoadAsync(_interactiveSecret);
        };

        _pathText = new TextBlock
        {
            Text = "/",
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#60DAFF")),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var upBtn = MakeBtn(LocalizationService.T("Mobile.UpDirBtn"));
        upBtn.Click += async (_, _) => await NavigateParentAsync();

        var refreshBtn = MakeBtn(LocalizationService.T("Action.Refresh"));
        refreshBtn.Click += async (_, _) => await RefreshDirectoryAsync();

        var uploadBtn = MakeBtn(LocalizationService.T("Mobile.UploadBtn"), primary: true);
        uploadBtn.Click += async (_, _) => await UploadViaPickerAsync();

        var topBar = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#10141F")),
            BorderBrush = new SolidColorBrush(Color.Parse("#22293B")),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 8),
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    _pathText,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        Children = { upBtn, refreshBtn, uploadBtn }
                    }
                }
            }
        };

        _progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Height = 3,
            IsVisible = false
        };

        _entriesStack = new StackPanel { Spacing = 4, Margin = new Thickness(10) };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*"),
            Children =
            {
                _authBanner,
                topBar,
                _progressBar,
                new ScrollViewer { Content = _entriesStack }
            }
        };
        Grid.SetRow(_authBanner, 0);
        Grid.SetRow(topBar, 1);
        Grid.SetRow(_progressBar, 2);
        Grid.SetRow((Control)root.Children[3], 3);

        Content = root;

        if (!needsPrompt)
        {
            _ = ConnectAndLoadAsync(_secret);
        }
    }

    public void Reconnect() => _ = ConnectAndLoadAsync(_secret ?? _interactiveSecret);
    public void FitResolution() { }

    private async Task ConnectAndLoadAsync(string? secret)
    {
        await DisposeVfsAsync();

        try
        {
            if (_node.Transport == TransportKind.Ftp)
            {
                var ftp = new FtpVirtualFileSystem(
                    _node.Host,
                    _node.Port > 0 ? _node.Port : 21,
                    string.IsNullOrWhiteSpace(_node.Username) ? "anonymous" : _node.Username,
                    secret ?? string.Empty,
                    _node.SecurityPolicy.VerifyServerIdentity);
                await ftp.ConnectIfNeededAsync();
                _currentPath = ftp.WorkingDirectory ?? "/";
                _vfs = ftp;
            }
            else
            {
                var (connInfo, disposables) = SshAuthBuilder.BuildConnectionInfo(_node, secret);
                _sshDisposables = disposables;
                var port = _node.Port > 0 ? _node.Port : 22;
                var sftp = new SftpVirtualFileSystem(connInfo, (_, e) =>
                {
                    var eval = _knownHosts.Evaluate(_node.Host, port, e.HostKeyName, e.HostKey);
                    if (eval.Status == HostKeyCheckStatus.TrustedMatch)
                    {
                        e.CanTrust = true;
                    }
                    else if (eval.Status == HostKeyCheckStatus.UnknownFirstSeen)
                    {
                        // TOFU pin first-seen host key; strictly block MismatchDanger!
                        _knownHosts.PinHostKey(_node.Host, port, e.HostKeyName, eval.PresentedFingerprint);
                        e.CanTrust = true;
                    }
                    else
                    {
                        e.CanTrust = false;
                    }
                });
                await sftp.ConnectIfNeededAsync();
                _currentPath = sftp.WorkingDirectory;
                _vfs = sftp;
            }

            await RefreshDirectoryAsync();
        }
        catch (Exception ex)
        {
            var msg = SecurityValidator.RedactSensitiveText(ex.Message);
            _onStatus(msg);
            _authBanner.IsVisible = true;
        }
    }

    private async Task RefreshDirectoryAsync()
    {
        if (_vfs is null) return;
        try
        {
            var items = await _vfs.ListDirectoryAsync(_currentPath);
            _pathText.Text = _currentPath;
            _entriesStack.Children.Clear();

            foreach (var entry in items)
            {
                _entriesStack.Children.Add(BuildEntryRow(entry));
            }
            _onStatus($"{_node.Name} · {items.Count}");
        }
        catch (Exception ex)
        {
            _onStatus(SecurityValidator.RedactSensitiveText(ex.Message));
        }
    }

    private Control BuildEntryRow(VfsEntry entry)
    {
        var icon = entry.IsDirectory ? "[DIR]" : "[FILE]";
        var nameBlock = new TextBlock
        {
            Text = $"{icon}  {entry.Name}",
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.Parse(entry.IsDirectory ? "#60DAFF" : "#ECEFF5")),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var metaBlock = new TextBlock
        {
            Text = entry.IsDirectory ? string.Empty : FormatSize(entry.SizeBytes),
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.Parse("#8A94A8")),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0)
        };

        var rowGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            Children = { nameBlock, metaBlock }
        };
        Grid.SetColumn(nameBlock, 0);
        Grid.SetColumn(metaBlock, 1);

        if (!entry.IsDirectory)
        {
            var dlBtn = MakeBtn(LocalizationService.T("Mobile.DownloadBtn"));
            dlBtn.Click += async (_, _) => await DownloadViaPickerAsync(entry);
            rowGrid.Children.Add(dlBtn);
            Grid.SetColumn(dlBtn, 2);
        }

        var card = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#141926")),
            BorderBrush = new SolidColorBrush(Color.Parse("#22293B")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8),
            Child = rowGrid
        };

        if (entry.IsDirectory)
        {
            card.PointerPressed += async (_, _) =>
            {
                _currentPath = entry.FullPath;
                await RefreshDirectoryAsync();
            };
        }

        return card;
    }

    private async Task NavigateParentAsync()
    {
        if (string.IsNullOrEmpty(_currentPath) || _currentPath == "/") return;
        var trimmed = _currentPath.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        _currentPath = idx <= 0 ? "/" : trimmed[..idx];
        await RefreshDirectoryAsync();
    }

    private async Task UploadViaPickerAsync()
    {
        if (_vfs is null) return;
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;

        var picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            AllowMultiple = false
        });
        if (picked.Count == 0) return;

        var file = picked[0];
        var safeFileName = Path.GetFileName(file.Name);
        if (string.IsNullOrWhiteSpace(safeFileName)) return;

        var stageDir = Path.Combine(AppBranding.DataDirectory, "tmp-xfer");
        Directory.CreateDirectory(stageDir);
        var tempStagePath = Path.Combine(stageDir, $"{Guid.NewGuid():N}_{safeFileName}");

        _progressBar.Value = 0;
        _progressBar.IsVisible = true;
        try
        {
            await using (var src = await file.OpenReadAsync())
            await using (var dst = File.Create(tempStagePath))
            {
                await src.CopyToAsync(dst);
            }

            var remoteTarget = _currentPath.EndsWith('/')
                ? _currentPath + safeFileName
                : _currentPath + "/" + safeFileName;

            var prog = new Progress<double>(v => Dispatcher.UIThread.Post(() => _progressBar.Value = v));
            await _vfs.UploadAsync(tempStagePath, remoteTarget, prog);
            await RefreshDirectoryAsync();
        }
        catch (Exception ex)
        {
            _onStatus(SecurityValidator.RedactSensitiveText(ex.Message));
        }
        finally
        {
            _progressBar.IsVisible = false;
            try { if (File.Exists(tempStagePath)) File.Delete(tempStagePath); } catch { }
        }
    }

    private async Task DownloadViaPickerAsync(VfsEntry entry)
    {
        if (_vfs is null) return;
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;

        var saveTarget = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = Path.GetFileName(entry.Name)
        });
        if (saveTarget is null) return;

        var stageDir = Path.Combine(AppBranding.DataDirectory, "tmp-xfer");
        Directory.CreateDirectory(stageDir);
        var tempStagePath = Path.Combine(stageDir, $"{Guid.NewGuid():N}.dl");

        _progressBar.Value = 0;
        _progressBar.IsVisible = true;
        try
        {
            var prog = new Progress<double>(v => Dispatcher.UIThread.Post(() => _progressBar.Value = v));
            await _vfs.DownloadAsync(entry.FullPath, tempStagePath, prog);

            await using (var src = File.OpenRead(tempStagePath))
            await using (var dst = await saveTarget.OpenWriteAsync())
            {
                await src.CopyToAsync(dst);
            }
            _onStatus($"Downloaded: {entry.Name}");
        }
        catch (Exception ex)
        {
            _onStatus(SecurityValidator.RedactSensitiveText(ex.Message));
        }
        finally
        {
            _progressBar.IsVisible = false;
            try { if (File.Exists(tempStagePath)) File.Delete(tempStagePath); } catch { }
        }
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GB"
    };

    private static Button MakeBtn(string label, bool primary = false) => new()
    {
        Content = label,
        FontSize = 11.5,
        Foreground = Brushes.White,
        Background = new SolidColorBrush(Color.Parse(primary ? "#4F74F3" : "#1A2030")),
        BorderBrush = new SolidColorBrush(Color.Parse(primary ? "#4F74F3" : "#283148")),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 5)
    };

    private async Task DisposeVfsAsync()
    {
        if (_vfs is not null)
        {
            try { await _vfs.DisposeAsync(); } catch { }
            _vfs = null;
        }
        foreach (var d in _sshDisposables)
        {
            try { d.Dispose(); } catch { }
        }
        _sshDisposables.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ = DisposeVfsAsync();
    }
}
