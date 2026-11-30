using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using VDesk.Application.Abstractions;
using VDesk.Application.Localization;
using VDesk.Domain;

namespace VDesk.Transports.Ssh;

/// <summary>
/// Lazy-loading hierarchical file tree browser supporting both remote POSIX (SFTP / FTP / FTPS)
/// and local Windows drive/directory hierarchies with auto-expansion, upload/download, inline delete confirmation, and context menus.
/// </summary>
public sealed class SftpTreeExplorer : UserControl
{
    private static string LocalDrivesDisplayLabel => LocalizationService.T("Vfs.ThisPc");

    private static readonly StreamGeometry GeoFolder = StreamGeometry.Parse("F0 M4.5,4.5 H9.4 L11.4,6.5 H19.5 A2,2 0 0,1 21.5,8.5 V18 A2,2 0 0,1 19.5,20 H4.5 A2,2 0 0,1 2.5,18 V6.5 A2,2 0 0,1 4.5,4.5 Z M4.5,6.3 V18.2 H19.5 V8.3 H10.7 L8.7,6.3 Z");
    private static readonly StreamGeometry GeoFile = StreamGeometry.Parse("F0 M6,3 H14.2 L19.5,8.3 V19.5 A1.5,1.5 0 0,1 18,21 H6 A1.5,1.5 0 0,1 4.5,19.5 V4.5 A1.5,1.5 0 0,1 6,3 Z M6.3,4.8 V19.2 H17.7 V9.5 H13 V4.8 Z");
    private static readonly StreamGeometry GeoUpload = StreamGeometry.Parse("F0 M12,3.5 L17.5,9 H13.8 V15.5 H10.2 V9 H6.5 Z M4.5,17.5 H19.5 V20 H4.5 Z");
    private static readonly StreamGeometry GeoDownload = StreamGeometry.Parse("F0 M10.2,4 H13.8 V10.5 H17.5 L12,16 L6.5,10.5 H10.2 Z M4.5,17.5 H19.5 V20 H4.5 Z");
    private static readonly StreamGeometry GeoRefresh = StreamGeometry.Parse("F0 M12,4 A8,8 0 1,0 19.4,15.1 L17.7,14.4 A6.2,6.2 0 1,1 17.3,8.8 H14.5 V10.5 H20.5 V4.5 H18.8 V7.3 A7.9,7.9 0 0,0 12,4 Z");
    private static readonly StreamGeometry GeoClose = StreamGeometry.Parse("F0 M6.7,5.3 L12,10.6 L17.3,5.3 A1,1 0 0,1 18.7,6.7 L13.4,12 L18.7,17.3 A1,1 0 0,1 17.3,18.7 L12,13.4 L6.7,18.7 A1,1 0 0,1 5.3,17.3 L10.6,12 L5.3,6.7 A1,1 0 0,1 6.7,5.3 Z");

    private static readonly IBrush FolderIconBrush = new SolidColorBrush(Color.Parse("#60A5FA"));
    private static readonly IBrush FileIconBrush = new SolidColorBrush(Color.Parse("#94A3B8"));
    private static readonly IBrush MutedBrush = new SolidColorBrush(Color.Parse("#8892A6"));
    private static readonly IBrush SelectedBg = new SolidColorBrush(Color.Parse("#1F2C4C"));
    private static readonly IBrush RowHoverBorder = new SolidColorBrush(Color.Parse("#313B54"));
    private static readonly IBrush DangerBrush = new SolidColorBrush(Color.Parse("#F87171"));

    public sealed class SftpTreeNode : INotifyPropertyChanged
    {
        private bool _isExpanded;
        private bool _isLoading;
        private bool _isSelected;
        private bool _hasLoadedChildren;

        public string Name { get; }
        public string FullPath { get; }
        public bool IsDirectory { get; }
        public long SizeBytes { get; }
        public int Depth { get; }
        public SftpTreeNode? Parent { get; }
        public List<SftpTreeNode> Children { get; } = [];

        public event PropertyChangedEventHandler? PropertyChanged;

        public SftpTreeNode(string name, string fullPath, bool isDirectory, long sizeBytes, int depth, SftpTreeNode? parent)
        {
            Name = name;
            FullPath = fullPath;
            IsDirectory = isDirectory;
            SizeBytes = sizeBytes;
            Depth = depth;
            Parent = parent;
        }

        public bool HasLoadedChildren
        {
            get => _hasLoadedChildren;
            set => _hasLoadedChildren = value;
        }

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded == value) return;
                _isExpanded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChevronText)));
            }
        }

        public bool IsLoading
        {
            get => _isLoading;
            set
            {
                if (_isLoading == value) return;
                _isLoading = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLoading)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChevronText)));
            }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowBackground)));
            }
        }

        public string ChevronText => !IsDirectory ? string.Empty : IsLoading ? "…" : IsExpanded ? "▾" : "▸";
        public Thickness IndentMargin => new(Depth * 14, 0, 0, 0);
        public string SizeText => IsDirectory ? string.Empty : FormatSize(SizeBytes);
        public IBrush RowBackground => IsSelected ? SelectedBg : Brushes.Transparent;

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024) return $"{bytes}B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#}K";
            if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.#}M";
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.#}G";
        }
    }

    private readonly bool _isLocalSourceMode;
    private readonly ObservableCollection<SftpTreeNode> _visibleNodes = [];
    private readonly TextBlock _titleBlock;
    private readonly TextBox _rootPathBox;
    private readonly TextBlock _statusText;
    private readonly TextBlock _errorText;
    private readonly Border _deleteConfirmBar;
    private readonly TextBlock _deleteConfirmText;
    private readonly ItemsControl _treeItems;
    private readonly Button _closeDrawerBtn;

    private IVirtualFileSystem? _vfs;
    private string _currentRootPath;
    private string? _homeDirectory;
    private SftpTreeNode? _selectedNode;
    private SftpTreeNode? _pendingDeleteNode;
    private ContextMenu? _activeMenu;
    private bool _hasInitializedOnce;

    public event Action? CloseRequested;
    public event Action<string>? CdInTerminalRequested;
    public event Action<string>? StatusMessageChanged;
    public Func<string, string, Task>? QuickDownloadToLocalCallback { get; set; }
    public Func<string, string, Task>? QuickUploadFromLocalCallback { get; set; }

    public string CurrentUploadDirectory
    {
        get
        {
            if (_selectedNode is { IsDirectory: true }) return _selectedNode.FullPath;
            if (_selectedNode?.Parent is { IsDirectory: true } p) return p.FullPath;
            if (_isLocalSourceMode && string.IsNullOrWhiteSpace(_currentRootPath))
            {
                return !string.IsNullOrWhiteSpace(_homeDirectory)
                    ? _homeDirectory!
                    : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            return _currentRootPath;
        }
    }

    public SftpTreeExplorer(
        bool showCloseButton = true,
        string? title = null,
        bool isLocalSourceMode = false)
    {
        _isLocalSourceMode = isLocalSourceMode;
        _currentRootPath = isLocalSourceMode ? string.Empty : "/";

        _titleBlock = new TextBlock
        {
            Text = title ?? LocalizationService.T("Vfs.SftpTreeTitle"),
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };

        var defaultRoot = _isLocalSourceMode ? string.Empty : "/";
        var homeBtn = MakeToolbarTextBtn("~", LocalizationService.T("Vfs.TipUserHome"));
        homeBtn.Click += async (_, _) => await NavigateRootAsync(_homeDirectory ?? defaultRoot, expandTargetPath: null);

        var rootBtn = MakeToolbarTextBtn(
            _isLocalSourceMode ? "PC" : "/",
            _isLocalSourceMode ? LocalizationService.T("Vfs.TipRootDrives") : LocalizationService.T("Vfs.TipRootSlash"));
        rootBtn.Click += async (_, _) => await NavigateRootAsync(defaultRoot, expandTargetPath: _homeDirectory);

        var upBtn = MakeToolbarTextBtn("↑", LocalizationService.T("Vfs.TipParentDir"));
        upBtn.Click += async (_, _) => await NavigateRootAsync(GetParentPath(_currentRootPath), expandTargetPath: null);

        var uploadBtn = MakeToolbarIconBtn(GeoUpload, LocalizationService.T("Vfs.TipUploadFiles"));
        uploadBtn.IsVisible = !_isLocalSourceMode;
        uploadBtn.Click += async (_, _) => await UploadFileViaPickerAsync(CurrentUploadDirectory);

        var refreshBtn = MakeToolbarIconBtn(GeoRefresh, LocalizationService.T("Action.Refresh"));
        refreshBtn.Click += async (_, _) => await RefreshCurrentTreeAsync();

        _closeDrawerBtn = MakeToolbarIconBtn(GeoClose, LocalizationService.T("Vfs.TipClosePane"));
        _closeDrawerBtn.IsVisible = showCloseButton;
        _closeDrawerBtn.Click += (_, _) => CloseRequested?.Invoke();

        var toolbarActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { homeBtn, rootBtn, upBtn, uploadBtn, refreshBtn, _closeDrawerBtn }
        };

        var headerRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 0, 0, 6),
            Children = { _titleBlock, toolbarActions }
        };
        Grid.SetColumn(toolbarActions, 1);

        _rootPathBox = new TextBox
        {
            Text = _isLocalSourceMode ? LocalDrivesDisplayLabel : "/",
            Classes = { "clean" },
            FontSize = 11,
            MinHeight = 28,
            Padding = new Thickness(8, 4),
            PlaceholderText = _isLocalSourceMode ? LocalizationService.T("Vfs.LocalPathHint") : LocalizationService.T("Vfs.RemotePathHint")
        };
        _rootPathBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await NavigateRootAsync(_rootPathBox.Text ?? defaultRoot, expandTargetPath: null);
            }
        };

        var goBtn = new Button
        {
            Content = LocalizationService.T("Vfs.GoBtn"),
            Classes = { "subtle" },
            Padding = new Thickness(8, 4),
            FontSize = 11
        };
        goBtn.Click += async (_, _) => await NavigateRootAsync(_rootPathBox.Text ?? defaultRoot, expandTargetPath: null);

        var pathBar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,4,Auto"),
            Margin = new Thickness(0, 0, 0, 6),
            Children = { _rootPathBox, goBtn }
        };
        Grid.SetColumn(goBtn, 2);

        _errorText = new TextBlock
        {
            IsVisible = false,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = DangerBrush,
            Margin = new Thickness(2, 2, 2, 6)
        };

        _deleteConfirmText = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.Parse("#FECACA"))
        };
        var confirmDelBtn = new Button
        {
            Content = LocalizationService.T("Vfs.ConfirmDeleteBtn"),
            Classes = { "danger" },
            Padding = new Thickness(8, 3),
            FontSize = 10.5
        };
        confirmDelBtn.Click += async (_, _) => await ExecutePendingDeleteAsync();
        var cancelDelBtn = new Button
        {
            Content = LocalizationService.T("Action.Cancel"),
            Classes = { "ghost" },
            Padding = new Thickness(8, 3),
            FontSize = 10.5
        };
        _deleteConfirmBar = new Border
        {
            IsVisible = false,
            Background = new SolidColorBrush(Color.Parse("#2B1418")),
            BorderBrush = new SolidColorBrush(Color.Parse("#EF4444")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 0, 0, 6),
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    _deleteConfirmText,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { confirmDelBtn, cancelDelBtn } }
                }
            }
        };
        cancelDelBtn.Click += (_, _) =>
        {
            _pendingDeleteNode = null;
            _deleteConfirmBar.IsVisible = false;
        };

        _treeItems = new ItemsControl
        {
            ItemsSource = _visibleNodes,
            ItemTemplate = new FuncDataTemplate<SftpTreeNode>((node, _) => BuildNodeRow(node), supportsRecycling: false)
        };

        var scroll = new ScrollViewer
        {
            Content = _treeItems,
            Padding = new Thickness(0, 0, 4, 0)
        };

        _statusText = new TextBlock
        {
            Text = _isLocalSourceMode ? LocalizationService.T("Vfs.StatusPreparingLocal") : LocalizationService.T("Vfs.StatusWaitingRemote"),
            FontSize = 10.5,
            Foreground = MutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, 6, 2, 0)
        };

        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*,Auto"),
            Children = { headerRow, pathBar, _errorText, _deleteConfirmBar, scroll, _statusText }
        };
        Grid.SetRow(headerRow, 0);
        Grid.SetRow(pathBar, 1);
        Grid.SetRow(_errorText, 2);
        Grid.SetRow(_deleteConfirmBar, 3);
        Grid.SetRow(scroll, 4);
        Grid.SetRow(_statusText, 5);

        Content = layout;

        AddHandler(ContextRequestedEvent, OnTreeContextRequested, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: false);
    }

    public void SetTitle(string title) => _titleBlock.Text = title;

    public void Attach(IVirtualFileSystem? vfs, string? homeDirectory = null)
    {
        _vfs = vfs;
        _homeDirectory = string.IsNullOrWhiteSpace(homeDirectory) ? null : NormalizePath(homeDirectory);
        _hasInitializedOnce = false;
        _visibleNodes.Clear();
        _errorText.IsVisible = false;
        _deleteConfirmBar.IsVisible = false;
        _statusText.Text = vfs is null ? LocalizationService.T("Vfs.StatusNoSession") : LocalizationService.T("Vfs.StatusReady");
    }

    public async Task EnsureInitializedAsync()
    {
        if (_vfs is null || _hasInitializedOnce) return;
        _hasInitializedOnce = true;

        if (_vfs is SftpVirtualFileSystem sftp)
        {
            try
            {
                await sftp.ConnectIfNeededAsync();
                if (!string.IsNullOrWhiteSpace(sftp.WorkingDirectory))
                {
                    _homeDirectory = NormalizePath(sftp.WorkingDirectory);
                }
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
                return;
            }
        }

        var rootStart = _isLocalSourceMode ? string.Empty : "/";
        await NavigateRootAsync(rootStart, expandTargetPath: _homeDirectory);
    }

    public async Task RefreshCurrentTreeAsync()
    {
        await NavigateRootAsync(_currentRootPath, expandTargetPath: _selectedNode?.FullPath);
    }

    public async Task RefreshDirectoryOrTreeAsync(string targetDirPath)
    {
        if (_vfs is null) return;
        var norm = NormalizePath(targetDirPath);
        var match = _visibleNodes.FirstOrDefault(n => n.IsDirectory && PathEquals(n.FullPath, norm));
        if (match is not null)
        {
            await ReloadDirectoryNodeAsync(match);
            SelectNode(match);
            return;
        }

        await RefreshCurrentTreeAsync();
    }

    public async Task NavigateRootAsync(string rawPath, string? expandTargetPath)
    {
        if (_vfs is null) return;
        var root = NormalizePath(rawPath);
        _currentRootPath = root;
        _rootPathBox.Text = FormatRootDisplay(root);
        _errorText.IsVisible = false;
        _selectedNode = null;
        _visibleNodes.Clear();
        SetStatus(LocalizationService.Tf("Vfs.StatusLoadingFmt", FormatRootDisplay(root)));

        try
        {
            var rootEntries = await _vfs.ListDirectoryAsync(root);
            var rootNodes = CreateChildNodes(root, rootEntries, depth: 0, parent: null);
            foreach (var n in rootNodes)
            {
                _visibleNodes.Add(n);
            }

            if (!string.IsNullOrWhiteSpace(expandTargetPath))
            {
                await ExpandAlongPathAsync(root, rootNodes, NormalizePath(expandTargetPath));
            }

            SetStatus(LocalizationService.Tf("Vfs.StatusLoadedFmt", FormatRootDisplay(root), rootNodes.Count, CurrentUploadDirectory));
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    private async Task ExpandAlongPathAsync(string currentPath, List<SftpTreeNode> levelNodes, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath) || PathEquals(currentPath, targetPath)) return;

        if (_isLocalSourceMode)
        {
            var curList = levelNodes;
            string remainder;

            if (string.IsNullOrEmpty(currentPath))
            {
                var driveRoot = Path.GetPathRoot(targetPath);
                if (string.IsNullOrWhiteSpace(driveRoot)) return;
                var driveMatch = curList.FirstOrDefault(n => n.IsDirectory && PathEquals(n.FullPath, NormalizeLocalPath(driveRoot)));
                if (driveMatch is null) return;

                await ExpandNodeAsync(driveMatch);
                SelectNode(driveMatch);
                curList = driveMatch.Children;
                remainder = targetPath.Length > driveRoot.Length ? targetPath[driveRoot.Length..] : string.Empty;
            }
            else
            {
                var prefix = currentPath.EndsWith('\\') ? currentPath : currentPath + "\\";
                if (!targetPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return;
                remainder = targetPath[prefix.Length..];
            }

            var segments = remainder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var seg in segments)
            {
                var match = curList.FirstOrDefault(n => n.IsDirectory && string.Equals(n.Name, seg, StringComparison.OrdinalIgnoreCase));
                if (match is null) break;

                await ExpandNodeAsync(match);
                SelectNode(match);
                curList = match.Children;
            }
            return;
        }

        if (!targetPath.StartsWith(currentPath == "/" ? "/" : currentPath + "/", StringComparison.Ordinal))
        {
            return;
        }

        var posixRemainder = currentPath == "/"
            ? targetPath.TrimStart('/')
            : targetPath[(currentPath.Length + 1)..];
        var posixSegments = posixRemainder.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var posixCurList = levelNodes;

        foreach (var seg in posixSegments)
        {
            var match = posixCurList.FirstOrDefault(n => n.IsDirectory && string.Equals(n.Name, seg, StringComparison.Ordinal));
            if (match is null) break;

            await ExpandNodeAsync(match);
            SelectNode(match);
            posixCurList = match.Children;
        }
    }

    private Control BuildNodeRow(SftpTreeNode node)
    {
        var chevron = new TextBlock
        {
            Width = 14,
            FontSize = 10,
            Foreground = MutedBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        chevron.Bind(TextBlock.TextProperty, new Avalonia.Data.Binding(nameof(SftpTreeNode.ChevronText)) { Source = node });

        var icon = new PathIcon
        {
            Data = node.IsDirectory ? GeoFolder : GeoFile,
            Width = 13,
            Height = 13,
            Foreground = node.IsDirectory ? FolderIconBrush : FileIconBrush,
            Margin = new Thickness(2, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var nameText = new TextBlock
        {
            Text = node.Name,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto"),
            Margin = node.IndentMargin
        };
        Grid.SetColumn(chevron, 0);
        Grid.SetColumn(icon, 1);
        Grid.SetColumn(nameText, 2);
        grid.Children.Add(chevron);
        grid.Children.Add(icon);
        grid.Children.Add(nameText);

        if (!node.IsDirectory)
        {
            var sizeText = new TextBlock
            {
                Text = node.SizeText,
                FontSize = 10,
                Foreground = MutedBrush,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 4, 0)
            };
            Grid.SetColumn(sizeText, 3);
            grid.Children.Add(sizeText);

            if (_isLocalSourceMode)
            {
                var upFileBtn = new Button
                {
                    Classes = { "ghost" },
                    Padding = new Thickness(4, 2),
                    Content = new PathIcon { Data = GeoUpload, Width = 10, Height = 10, Foreground = MutedBrush }
                };
                ToolTip.SetTip(upFileBtn, LocalizationService.T("Vfs.MenuUploadToRemote"));
                upFileBtn.Click += async (_, e) =>
                {
                    e.Handled = true;
                    if (QuickUploadFromLocalCallback is not null)
                    {
                        await QuickUploadFromLocalCallback(node.FullPath, node.Name);
                    }
                };
                Grid.SetColumn(upFileBtn, 4);
                grid.Children.Add(upFileBtn);
            }
            else
            {
                var dlBtn = new Button
                {
                    Classes = { "ghost" },
                    Padding = new Thickness(4, 2),
                    Content = new PathIcon { Data = GeoDownload, Width = 10, Height = 10, Foreground = MutedBrush }
                };
                ToolTip.SetTip(dlBtn, LocalizationService.T("Vfs.MenuDownloadToLocal"));
                dlBtn.Click += async (_, e) =>
                {
                    e.Handled = true;
                    await DownloadNodeAsync(node, forceSaveAs: false);
                };
                Grid.SetColumn(dlBtn, 4);
                grid.Children.Add(dlBtn);
            }
        }

        var row = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(5, 4),
            Margin = new Thickness(0, 1),
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            Tag = node,
            Child = grid
        };
        row.Bind(Border.BackgroundProperty, new Avalonia.Data.Binding(nameof(SftpTreeNode.RowBackground)) { Source = node });
        row.PointerEntered += (_, _) => row.BorderBrush = RowHoverBorder;
        row.PointerExited += (_, _) => row.BorderBrush = Brushes.Transparent;
        row.PointerPressed += async (_, e) =>
        {
            if (e.GetCurrentPoint(row).Properties.IsLeftButtonPressed)
            {
                SelectNode(node);
                if (node.IsDirectory)
                {
                    await ToggleExpandNodeAsync(node);
                }
                else if (e.ClickCount >= 2)
                {
                    if (_isLocalSourceMode)
                    {
                        if (QuickUploadFromLocalCallback is not null)
                        {
                            await QuickUploadFromLocalCallback(node.FullPath, node.Name);
                        }
                    }
                    else
                    {
                        await DownloadNodeAsync(node, forceSaveAs: false);
                    }
                }
            }
        };

        return row;
    }

    private void SelectNode(SftpTreeNode node)
    {
        if (ReferenceEquals(_selectedNode, node)) return;
        if (_selectedNode is not null) _selectedNode.IsSelected = false;
        _selectedNode = node;
        node.IsSelected = true;
        SetStatus(LocalizationService.Tf("Vfs.StatusTargetFmt", CurrentUploadDirectory));
    }

    private async Task ToggleExpandNodeAsync(SftpTreeNode node)
    {
        if (!node.IsDirectory) return;
        if (node.IsExpanded)
        {
            CollapseNode(node);
        }
        else
        {
            await ExpandNodeAsync(node);
        }
    }

    private async Task ExpandNodeAsync(SftpTreeNode node)
    {
        if (!node.IsDirectory || _vfs is null) return;
        if (!node.HasLoadedChildren)
        {
            node.IsLoading = true;
            try
            {
                var entries = await _vfs.ListDirectoryAsync(node.FullPath);
                node.Children.Clear();
                node.Children.AddRange(CreateChildNodes(node.FullPath, entries, node.Depth + 1, node));
                node.HasLoadedChildren = true;
            }
            catch (Exception ex)
            {
                node.IsLoading = false;
                ShowError(ex.Message);
                return;
            }
            node.IsLoading = false;
        }

        node.IsExpanded = true;
        var parentIdx = _visibleNodes.IndexOf(node);
        if (parentIdx < 0) return;

        var insertAt = parentIdx + 1;
        InsertVisibleDescendants(node, ref insertAt);
    }

    private void InsertVisibleDescendants(SftpTreeNode parent, ref int insertAt)
    {
        foreach (var child in parent.Children)
        {
            if (!_visibleNodes.Contains(child))
            {
                _visibleNodes.Insert(insertAt++, child);
            }
            if (child.IsDirectory && child.IsExpanded)
            {
                InsertVisibleDescendants(child, ref insertAt);
            }
        }
    }

    private void CollapseNode(SftpTreeNode node)
    {
        node.IsExpanded = false;
        var parentIdx = _visibleNodes.IndexOf(node);
        if (parentIdx < 0) return;

        var removeIdx = parentIdx + 1;
        while (removeIdx < _visibleNodes.Count && _visibleNodes[removeIdx].Depth > node.Depth)
        {
            _visibleNodes.RemoveAt(removeIdx);
        }
    }

    private async Task ReloadDirectoryNodeAsync(SftpTreeNode node)
    {
        if (!node.IsDirectory) return;
        CollapseNode(node);
        node.HasLoadedChildren = false;
        node.Children.Clear();
        await ExpandNodeAsync(node);
    }

    private async Task UploadFileViaPickerAsync(string targetRemoteDir)
    {
        if (_vfs is null || _isLocalSourceMode) return;
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LocalizationService.Tf("Vfs.UploadPickerTitleFmt", targetRemoteDir),
            AllowMultiple = true
        });
        if (files.Count == 0) return;

        try
        {
            foreach (var f in files)
            {
                var localPath = f.TryGetLocalPath();
                if (string.IsNullOrWhiteSpace(localPath)) continue;
                var fileName = Path.GetFileName(localPath);
                var remoteDest = CombinePath(targetRemoteDir, fileName);
                SetStatus(LocalizationService.Tf("Vfs.StatusUploadingFmt", fileName, targetRemoteDir));
                await _vfs.UploadAsync(localPath, remoteDest);
            }

            SetStatus(LocalizationService.Tf("Vfs.StatusUploadedCountFmt", files.Count, targetRemoteDir));
            await RefreshDirectoryOrTreeAsync(targetRemoteDir);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    private async Task DownloadNodeAsync(SftpTreeNode node, bool forceSaveAs)
    {
        if (_vfs is null || node.IsDirectory || _isLocalSourceMode) return;
        if (!forceSaveAs && QuickDownloadToLocalCallback is not null)
        {
            await QuickDownloadToLocalCallback(node.FullPath, node.Name);
            return;
        }

        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;

        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = LocalizationService.Tf("Vfs.SaveRemoteFileTitleFmt", node.Name),
            SuggestedFileName = node.Name
        });
        var destPath = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(destPath)) return;

        try
        {
            SetStatus(LocalizationService.Tf("Vfs.StatusDownloadingFmt", $"{node.Name}..."));
            await _vfs.DownloadAsync(node.FullPath, destPath);
            SetStatus(LocalizationService.Tf("Vfs.StatusDownloadedFmt", node.Name));
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    private void RequestDeleteNode(SftpTreeNode node)
    {
        _pendingDeleteNode = node;
        var kindLabel = node.IsDirectory ? LocalizationService.T("Vfs.KindEmptyFolder") : LocalizationService.T("Vfs.KindFile");
        var targetLabel = _isLocalSourceMode ? LocalizationService.T("Vfs.TargetLocalDisk") : LocalizationService.T("Vfs.TargetRemoteServer");
        _deleteConfirmText.Text = LocalizationService.Tf("Vfs.DeletePromptFmt", kindLabel, node.FullPath, targetLabel);
        _deleteConfirmBar.IsVisible = true;
    }

    private async Task ExecutePendingDeleteAsync()
    {
        var node = _pendingDeleteNode;
        _pendingDeleteNode = null;
        _deleteConfirmBar.IsVisible = false;
        if (node is null || _vfs is null) return;

        try
        {
            SetStatus(LocalizationService.Tf("Vfs.StatusDeletingFmt", node.Name));
            await _vfs.DeleteAsync(node.FullPath, node.IsDirectory);
            SetStatus(LocalizationService.Tf("Vfs.StatusDeletedFmt", node.Name));
            if (node.Parent is not null)
            {
                await ReloadDirectoryNodeAsync(node.Parent);
            }
            else
            {
                await RefreshCurrentTreeAsync();
            }
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
    }

    private void OnTreeContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_vfs is null) return;
        for (var cur = e.Source as Visual; cur is not null; cur = cur.GetVisualParent())
        {
            if (cur is TextBox) return;
            if (cur is Border { Tag: SftpTreeNode node } rowBorder)
            {
                SelectNode(node);
                _activeMenu?.Close();
                var menu = new ContextMenu
                {
                    Placement = e.TryGetPosition(rowBorder, out _) ? PlacementMode.Pointer : PlacementMode.Bottom
                };

                if (node.IsDirectory)
                {
                    if (!_isLocalSourceMode)
                    {
                        var uploadHere = new MenuItem { Header = LocalizationService.T("Vfs.MenuUploadHere") };
                        uploadHere.Click += async (_, _) => await UploadFileViaPickerAsync(node.FullPath);
                        menu.Items.Add(uploadHere);
                    }

                    if (CdInTerminalRequested is not null)
                    {
                        var cdItem = new MenuItem { Header = LocalizationService.T("Vfs.MenuCdTerminal") };
                        cdItem.Click += (_, _) => CdInTerminalRequested?.Invoke(node.FullPath);
                        menu.Items.Add(cdItem);
                    }

                    var setRootItem = new MenuItem { Header = LocalizationService.T("Vfs.MenuOpenAsRoot") };
                    setRootItem.Click += async (_, _) => await NavigateRootAsync(node.FullPath, expandTargetPath: null);
                    menu.Items.Add(setRootItem);

                    var refreshNodeItem = new MenuItem { Header = LocalizationService.T("Vfs.MenuRefreshFolder") };
                    refreshNodeItem.Click += async (_, _) => await ReloadDirectoryNodeAsync(node);
                    menu.Items.Add(refreshNodeItem);

                    var isLocalDriveRoot = _isLocalSourceMode && IsLocalDriveRoot(node.FullPath);
                    if (!isLocalDriveRoot)
                    {
                        menu.Items.Add(new Separator());
                        var delDirItem = new MenuItem { Header = LocalizationService.T("Vfs.MenuDeleteFolder"), Foreground = DangerBrush };
                        delDirItem.Click += (_, _) => RequestDeleteNode(node);
                        menu.Items.Add(delDirItem);
                    }
                }
                else
                {
                    if (_isLocalSourceMode)
                    {
                        if (QuickUploadFromLocalCallback is not null)
                        {
                            var upItem = new MenuItem { Header = LocalizationService.T("Vfs.MenuUploadToRemote") };
                            upItem.Click += async (_, _) => await QuickUploadFromLocalCallback(node.FullPath, node.Name);
                            menu.Items.Add(upItem);
                        }
                    }
                    else
                    {
                        if (QuickDownloadToLocalCallback is not null)
                        {
                            var quickDl = new MenuItem { Header = LocalizationService.T("Vfs.MenuDownloadToLocal") };
                            quickDl.Click += async (_, _) => await DownloadNodeAsync(node, forceSaveAs: false);
                            menu.Items.Add(quickDl);
                        }

                        var saveAsItem = new MenuItem { Header = LocalizationService.T("Vfs.MenuSaveAs") };
                        saveAsItem.Click += async (_, _) => await DownloadNodeAsync(node, forceSaveAs: true);
                        menu.Items.Add(saveAsItem);
                    }

                    menu.Items.Add(new Separator());
                    var delFileItem = new MenuItem { Header = LocalizationService.T("Vfs.MenuDeleteFile"), Foreground = DangerBrush };
                    delFileItem.Click += (_, _) => RequestDeleteNode(node);
                    menu.Items.Add(delFileItem);
                }

                rowBorder.ContextMenu = menu;
                _activeMenu = menu;
                menu.Closed += (_, _) =>
                {
                    if (ReferenceEquals(rowBorder.ContextMenu, menu)) rowBorder.ContextMenu = null;
                    if (ReferenceEquals(_activeMenu, menu)) _activeMenu = null;
                };
                menu.Open(rowBorder);
                e.Handled = true;
                return;
            }
        }
    }

    private void ShowError(string raw)
    {
        var safe = SecurityValidator.RedactSensitiveText(raw);
        _errorText.Text = safe;
        _errorText.IsVisible = true;
        SetStatus(safe);
    }

    private void SetStatus(string msg)
    {
        _statusText.Text = msg;
        StatusMessageChanged?.Invoke(msg);
    }

    private List<SftpTreeNode> CreateChildNodes(string parentPath, IReadOnlyList<VfsEntry> entries, int depth, SftpTreeNode? parent)
    {
        var list = new List<SftpTreeNode>(entries.Count);
        foreach (var entry in entries)
        {
            var full = string.IsNullOrWhiteSpace(entry.FullPath)
                ? CombinePath(parentPath, entry.Name)
                : NormalizePath(entry.FullPath);
            list.Add(new SftpTreeNode(entry.Name, full, entry.IsDirectory, entry.SizeBytes, depth, parent));
        }
        return list;
    }

    private static Button MakeToolbarTextBtn(string glyph, string tip)
    {
        var b = new Button
        {
            Content = glyph,
            Classes = { "ghost" },
            Padding = new Thickness(6, 2),
            FontSize = 11
        };
        ToolTip.SetTip(b, tip);
        return b;
    }

    private static Button MakeToolbarIconBtn(Geometry iconGeo, string tip)
    {
        var b = new Button
        {
            Classes = { "ghost" },
            Padding = new Thickness(5, 3),
            Content = new PathIcon { Data = iconGeo, Width = 11, Height = 11 }
        };
        ToolTip.SetTip(b, tip);
        return b;
    }

    private string FormatRootDisplay(string normalizedRoot) =>
        _isLocalSourceMode && string.IsNullOrEmpty(normalizedRoot) ? LocalDrivesDisplayLabel : normalizedRoot;

    private bool PathEquals(string a, string b) =>
        string.Equals(a, b, _isLocalSourceMode ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private string NormalizePath(string? raw) =>
        _isLocalSourceMode ? NormalizeLocalPath(raw) : NormalizePosixPath(raw);

    private string GetParentPath(string path) =>
        _isLocalSourceMode ? GetParentLocal(path) : GetParentPosix(path);

    private string CombinePath(string dir, string child) =>
        _isLocalSourceMode ? Path.Combine(dir, child) : CombinePosix(dir, child);

    private static bool IsLocalDriveRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        var root = Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root) && string.Equals(path.TrimEnd('\\') + "\\", root, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeLocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var trimmed = path.Trim().Trim('"');
        if (trimmed is "/" or "\\" ||
            string.Equals(trimmed, LocalDrivesDisplayLabel, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "PC", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return char.ToUpperInvariant(trimmed[0]) + @":\";
        }

        var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(trimmed));
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            return root;
        }
        return full.TrimEnd('\\', '/');
    }

    private static string GetParentLocal(string path)
    {
        var clean = NormalizeLocalPath(path);
        if (string.IsNullOrEmpty(clean)) return string.Empty;
        var parent = Directory.GetParent(clean);
        return parent is null ? string.Empty : NormalizeLocalPath(parent.FullName);
    }

    private static string NormalizePosixPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        var clean = path.Trim().Replace('\\', '/');
        if (!clean.StartsWith('/')) clean = "/" + clean;
        while (clean.Length > 1 && clean.EndsWith('/')) clean = clean[..^1];
        return clean;
    }

    private static string GetParentPosix(string path)
    {
        var clean = NormalizePosixPath(path);
        if (clean == "/") return "/";
        var slash = clean.LastIndexOf('/');
        return slash <= 0 ? "/" : clean[..slash];
    }

    private static string CombinePosix(string dir, string child)
    {
        var cleanDir = NormalizePosixPath(dir);
        var cleanChild = child.Trim().TrimStart('/');
        return cleanDir == "/" ? $"/{cleanChild}" : $"{cleanDir}/{cleanChild}";
    }
}
