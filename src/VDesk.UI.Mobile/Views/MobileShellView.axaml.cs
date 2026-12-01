using System.ComponentModel;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using VDesk.UI.Mobile.ViewModels;

namespace VDesk.UI.Mobile.Views;

public partial class MobileShellView : UserControl
{
    private TopLevel? _attachedTopLevel;
    private IInsetsManager? _insetsManager;
    private MobileShellViewModel? _subscribedVm;

    private Border? _topHeaderBorder;
    private Border? _bottomNavBorder;
    private Border? _connModalScrim;
    private Border? _folderModalScrim;
    private Border? _snapshotModalScrim;
    private Grid? _sessionViewportGrid;
    private Border? _primaryPaneBorder;
    private Border? _splitDividerBorder;
    private Grid? _secondaryPaneBorder;

    public MobileShellView()
    {
        InitializeComponent();
        _topHeaderBorder = this.FindControl<Border>("TopHeaderBorder");
        _bottomNavBorder = this.FindControl<Border>("BottomNavBorder");
        _connModalScrim = this.FindControl<Border>("ConnModalScrim");
        _folderModalScrim = this.FindControl<Border>("FolderModalScrim");
        _snapshotModalScrim = this.FindControl<Border>("SnapshotModalScrim");
        _sessionViewportGrid = this.FindControl<Grid>("SessionViewportGrid");
        _primaryPaneBorder = this.FindControl<Border>("PrimaryPaneBorder");
        _splitDividerBorder = this.FindControl<Border>("SplitDividerBorder");
        _secondaryPaneBorder = this.FindControl<Grid>("SecondaryPaneBorder");

        SizeChanged += OnShellSizeChanged;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_subscribedVm is not null)
        {
            _subscribedVm.PropertyChanged -= OnViewModelPropertyChanged;
            _subscribedVm.PickTextFileCallback = null;
            _subscribedVm = null;
        }

        if (DataContext is MobileShellViewModel vm)
        {
            _subscribedVm = vm;
            _subscribedVm.PickTextFileCallback = PickTextFileAsync;
            _subscribedVm.PropertyChanged += OnViewModelPropertyChanged;
            ApplySplitViewportLayout();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attachedTopLevel = TopLevel.GetTopLevel(this);
        if (_attachedTopLevel is not null)
        {
            _attachedTopLevel.BackRequested += OnBackRequested;
            _insetsManager = _attachedTopLevel.InsetsManager;
            if (_insetsManager is not null)
            {
                _insetsManager.SafeAreaChanged += OnSafeAreaChanged;
            }
        }

        ApplySafeAreaPadding();
        ApplySplitViewportLayout();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_insetsManager is not null)
        {
            _insetsManager.SafeAreaChanged -= OnSafeAreaChanged;
            _insetsManager = null;
        }

        if (_attachedTopLevel is not null)
        {
            _attachedTopLevel.BackRequested -= OnBackRequested;
            _attachedTopLevel = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    private void OnSafeAreaChanged(object? sender, SafeAreaChangedArgs e) => ApplySafeAreaPadding();

    private void OnShellSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ApplySafeAreaPadding();
        ApplySplitViewportLayout();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName == nameof(MobileShellViewModel.ShowSplitSessions) ||
            e.PropertyName == nameof(MobileShellViewModel.IsSplitViewEnabled))
        {
            ApplySplitViewportLayout();
        }
    }

    private void ApplySafeAreaPadding()
    {
        var safe = _insetsManager?.SafeAreaPadding ?? default;

        if (_topHeaderBorder is not null)
        {
            _topHeaderBorder.Padding = new Thickness(
                14 + safe.Left,
                10 + safe.Top,
                14 + safe.Right,
                10);
        }

        if (_bottomNavBorder is not null)
        {
            _bottomNavBorder.Padding = new Thickness(
                6 + safe.Left,
                6,
                6 + safe.Right,
                Math.Max(8, 6 + safe.Bottom));
        }

        var modalPad = new Thickness(14 + safe.Left, 14 + safe.Top, 14 + safe.Right, 14 + safe.Bottom);
        if (_connModalScrim is not null) _connModalScrim.Padding = modalPad;
        if (_folderModalScrim is not null) _folderModalScrim.Padding = modalPad;
        if (_snapshotModalScrim is not null) _snapshotModalScrim.Padding = modalPad;
    }

    private void ApplySplitViewportLayout()
    {
        if (_sessionViewportGrid is null || _primaryPaneBorder is null ||
            _splitDividerBorder is null || _secondaryPaneBorder is null)
        {
            return;
        }

        var splitActive = DataContext is MobileShellViewModel { ShowSplitSessions: true };
        if (!splitActive)
        {
            _sessionViewportGrid.RowDefinitions = new RowDefinitions("*");
            _sessionViewportGrid.ColumnDefinitions = new ColumnDefinitions("*");
            Grid.SetRow(_primaryPaneBorder, 0);
            Grid.SetColumn(_primaryPaneBorder, 0);
            return;
        }

        var isLandscapeOrWide = Bounds.Width >= 680;
        if (isLandscapeOrWide)
        {
            _sessionViewportGrid.RowDefinitions = new RowDefinitions("*");
            _sessionViewportGrid.ColumnDefinitions = new ColumnDefinitions("*,4,*");
            Grid.SetRow(_primaryPaneBorder, 0);
            Grid.SetColumn(_primaryPaneBorder, 0);
            Grid.SetRow(_splitDividerBorder, 0);
            Grid.SetColumn(_splitDividerBorder, 1);
            Grid.SetRow(_secondaryPaneBorder, 0);
            Grid.SetColumn(_secondaryPaneBorder, 2);
        }
        else
        {
            _sessionViewportGrid.RowDefinitions = new RowDefinitions("*,4,*");
            _sessionViewportGrid.ColumnDefinitions = new ColumnDefinitions("*");
            Grid.SetRow(_primaryPaneBorder, 0);
            Grid.SetColumn(_primaryPaneBorder, 0);
            Grid.SetRow(_splitDividerBorder, 1);
            Grid.SetColumn(_splitDividerBorder, 0);
            Grid.SetRow(_secondaryPaneBorder, 2);
            Grid.SetColumn(_secondaryPaneBorder, 0);
        }
    }

    private async Task<(string FileName, string Content)?> PickTextFileAsync(string title)
    {
        var storage = _attachedTopLevel?.StorageProvider ?? TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return null;

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });
        if (files.Count == 0) return null;

        var picked = files[0];
        var safeName = Path.GetFileName(picked.Name);
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "imported_file";

        await using var stream = await picked.OpenReadAsync();
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buf)) > 0)
        {
            if (ms.Length + read > 262_144)
            {
                throw new InvalidOperationException("Selected file exceeds 256 KB text import safety limit.");
            }
            ms.Write(buf, 0, read);
        }

        var content = Encoding.UTF8.GetString(ms.ToArray());
        return (safeName, content);
    }

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MobileShellViewModel vm && vm.TryHandleBackNavigation())
        {
            e.Handled = true;
        }
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
