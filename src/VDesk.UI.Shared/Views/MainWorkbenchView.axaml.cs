using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VDesk.Domain;
using VDesk.UI.Shared.Controls;
using VDesk.UI.Shared.Themes;
using VDesk.UI.Shared.ViewModels;

namespace VDesk.UI.Shared.Views;

public sealed partial class MainWorkbenchView : UserControl
{
    private static readonly Geometry GeoFolderDrag = PathGeometry.Parse("F0 M4.5,4.5 H9.4 L11.4,6.5 H19.5 A2,2 0 0,1 21.5,8.5 V18 A2,2 0 0,1 19.5,20 H4.5 A2,2 0 0,1 2.5,18 V6.5 A2,2 0 0,1 4.5,4.5 Z M4.5,6.3 V18.2 H19.5 V8.3 H10.7 L8.7,6.3 Z");
    private static readonly IBrush OnlineDotBrush = new SolidColorBrush(Color.Parse("#22C55E"));

    public MainWorkbenchView()
    {
        InitializeComponent();
        KeyDown += OnGlobalKeyDown;
        DataContextChanged += OnWorkbenchDataContextChanged;

        // Drag & drop reordering + drag-to-split: tunnel + handledEventsToo so it sees presses on Buttons (folder headers / tabs)
        AddHandler(PointerPressedEvent, OnDragPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnDragPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnDragPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnDragPointerCaptureLost, RoutingStrategies.Direct | RoutingStrategies.Bubble, handledEventsToo: true);

        // Handle right-click context menus cleanly in-process (avoids detached DataTemplate Opening timing bugs)
        AddHandler(ContextRequestedEvent, OnWorkbenchContextRequested, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    // ==================== Drag & Drop (Floating Ghost Card · Gap Insertion Line · Drag-to-Split) ====================
    private enum DragKind { None, Node, Folder, Tab }
    private enum SplitDropSide { None, Left, Right }

    private const double DragStartThreshold = 5;
    private DragKind _dragKind;
    private Control? _dragSource;
    private object? _dragItem;
    private Point _dragStartPoint;
    private bool _dragActive;
    private Control? _dropTarget;
    private string? _dropClass;
    private SplitDropSide _splitDropSide;
    private bool _isDraggingSplitResizeHandle;

    private static T? FindAncestor<T>(object? source, Func<T, bool> predicate) where T : Visual
    {
        for (var cur = source as Visual; cur is not null; cur = cur.GetVisualParent())
        {
            if (cur is T t && predicate(t)) return t;
        }
        return null;
    }

    private static Border? FindTreeRow(object? source) =>
        FindAncestor<Border>(source, b => b.Classes.Contains("tree-row") && b.Tag is NodeItemViewModel);

    private static Border? FindDashCard(object? source) =>
        FindAncestor<Border>(source, b => b.Classes.Contains("dash-card") && b.Tag is NodeItemViewModel);

    private static Button? FindFolderHeader(object? source) =>
        FindAncestor<Button>(source, b => b.Classes.Contains("folder-header") && b.DataContext is FolderGroupViewModel);

    private static Button? FindSessionTab(object? source) =>
        FindAncestor<Button>(source, b => b.Classes.Contains("session-tab") && b.DataContext is SessionTabViewModel);

    private void OnDragPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_isDraggingSplitResizeHandle) return;
        ResetDragState();
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (FindAncestor<TextBox>(e.Source, _ => true) is not null) return;
        if (FindAncestor<Button>(e.Source, b => b.Classes.Contains("tab-close")) is not null) return;
        if (ReferenceEquals(e.Source, SplitResizeHandle) || FindAncestor<Border>(e.Source, b => ReferenceEquals(b, SplitResizeHandle)) is not null) return;

        if (FindTreeRow(e.Source) is { Tag: NodeItemViewModel { IsEditing: false } nodeVm } row)
        {
            (_dragKind, _dragSource, _dragItem) = (DragKind.Node, row, nodeVm);
        }
        else if (FindFolderHeader(e.Source) is { DataContext: FolderGroupViewModel { IsEditing: false } grp } header)
        {
            (_dragKind, _dragSource, _dragItem) = (DragKind.Folder, header, grp);
        }
        else if (FindSessionTab(e.Source) is { DataContext: SessionTabViewModel tab } tabBtn)
        {
            (_dragKind, _dragSource, _dragItem) = (DragKind.Tab, tabBtn, tab);
        }
        else
        {
            return;
        }

        _dragStartPoint = e.GetPosition(this);
    }

    private void OnDragPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragKind == DragKind.None || _dragSource is null) return;

        var pt = e.GetCurrentPoint(this);
        if (!pt.Properties.IsLeftButtonPressed)
        {
            ResetDragState();
            return;
        }

        var pos = pt.Position;
        if (!_dragActive)
        {
            if (Math.Abs(pos.X - _dragStartPoint.X) < DragStartThreshold &&
                Math.Abs(pos.Y - _dragStartPoint.Y) < DragStartThreshold)
            {
                return;
            }

            _dragActive = true;
            _dragSource.Classes.Add("dragging-source");
            PopulateDragGhostCard();
            DragOverlayCanvas.IsVisible = true;
            Cursor = new Cursor(StandardCursorType.DragMove);
            e.Pointer.Capture(this); // steal capture from folder/tab Buttons so their Click never fires after a drag
        }

        PositionGhostCard(pos);
        UpdateDropTargetAndIndicators(pos);
    }

    private void PopulateDragGhostCard()
    {
        switch (_dragItem)
        {
            case NodeItemViewModel nvm:
                DragGhostDot.IsVisible = true;
                DragGhostDot.Fill = nvm.StatusDotBrush;
                DragGhostIcon.IsVisible = true;
                DragGhostIcon.Data = nvm.IconGeometry;
                DragGhostIcon.Foreground = nvm.IconBrush;
                DragGhostTitle.Text = nvm.Name;
                DragGhostBadge.Text = nvm.ProtocolBadge;
                DragGhostBadgePill.IsVisible = true;
                break;

            case FolderGroupViewModel fvm:
                DragGhostDot.IsVisible = false;
                DragGhostIcon.IsVisible = true;
                DragGhostIcon.Data = GeoFolderDrag;
                DragGhostIcon.Foreground = ThemePalette.FgMuted;
                DragGhostTitle.Text = fvm.Name;
                DragGhostBadge.Text = $"{fvm.Count}";
                DragGhostBadgePill.IsVisible = true;
                break;

            case SessionTabViewModel tvm:
                DragGhostDot.IsVisible = true;
                DragGhostDot.Fill = OnlineDotBrush;
                DragGhostIcon.IsVisible = false;
                DragGhostTitle.Text = tvm.Title;
                DragGhostBadge.Text = tvm.Node.Transport.ToString().ToUpperInvariant();
                DragGhostBadgePill.IsVisible = true;
                break;
        }
    }

    private void PositionGhostCard(Point pos)
    {
        DragGhostCard.Measure(Size.Infinity);
        var cardW = Math.Max(90, DragGhostCard.DesiredSize.Width);
        var cardH = Math.Max(28, DragGhostCard.DesiredSize.Height);
        var maxX = Math.Max(8, Bounds.Width - cardW - 8);
        var maxY = Math.Max(8, Bounds.Height - cardH - 8);
        Canvas.SetLeft(DragGhostCard, Math.Clamp(pos.X + 14, 8, maxX));
        Canvas.SetTop(DragGhostCard, Math.Clamp(pos.Y - cardH / 2, 8, maxY));
    }

    private void UpdateDropTargetAndIndicators(Point pos)
    {
        // 1. Check Drag-to-Split drop zone when dragging a Session Tab or Tree Host over the Center Session Viewport!
        if ((_dragKind == DragKind.Tab || _dragKind == DragKind.Node) &&
            DataContext is MainWorkbenchViewModel vm &&
            vm.OpenTabs.Count > 0 &&
            SessionViewportHost.IsVisible &&
            SessionViewportHost.Bounds.Width > 120 &&
            SessionViewportHost.Bounds.Height > 80)
        {
            var vpLocal = this.TranslatePoint(pos, SessionViewportHost);
            if (vpLocal is { } p &&
                p.X >= 0 && p.X <= SessionViewportHost.Bounds.Width &&
                p.Y >= 8 && p.Y <= SessionViewportHost.Bounds.Height)
            {
                var rightSide = p.X >= SessionViewportHost.Bounds.Width * 0.5;
                _splitDropSide = rightSide ? SplitDropSide.Right : SplitDropSide.Left;
                SetDropIndicator(null, null);
                DragInsertBar.IsVisible = false;
                DragInsertDot.IsVisible = false;

                var vpOrigin = SessionViewportHost.TranslatePoint(default, this) ?? default;
                var halfW = Math.Max(60, SessionViewportHost.Bounds.Width / 2 - 12);
                var boxH = Math.Max(60, SessionViewportHost.Bounds.Height - 16);
                var boxX = rightSide ? vpOrigin.X + SessionViewportHost.Bounds.Width / 2 + 6 : vpOrigin.X + 6;
                var boxY = vpOrigin.Y + 8;

                DragSplitDropPreview.Width = halfW;
                DragSplitDropPreview.Height = boxH;
                Canvas.SetLeft(DragSplitDropPreview, boxX);
                Canvas.SetTop(DragSplitDropPreview, boxY);
                DragSplitDropLabel.Text = rightSide ? vm.Loc["Split.DropRightHint"] : vm.Loc["Split.DropLeftHint"];
                DragSplitDropPreview.IsVisible = true;
                return;
            }
        }

        _splitDropSide = SplitDropSide.None;
        DragSplitDropPreview.IsVisible = false;

        // 2. Standard Tree / Folder / Tab Strip Reordering
        var hit = this.InputHitTest(pos);
        Control? target = null;
        string? cls = null;

        switch (_dragKind)
        {
            case DragKind.Node:
                if (FindTreeRow(hit) is { } row && !ReferenceEquals(row, _dragSource))
                {
                    target = row;
                    cls = IsInFirstHalf(pos, row, vertical: true) ? "drop-before" : "drop-after";
                }
                else if (FindFolderHeader(hit) is { } folderHeader)
                {
                    target = folderHeader;
                    cls = "drop-into";
                }
                break;

            case DragKind.Folder:
                if (FindFolderHeader(hit) is { DataContext: FolderGroupViewModel hitFolder } header && !ReferenceEquals(header, _dragSource))
                {
                    target = header;
                    var canNestInto = _dragItem is FolderGroupViewModel srcFolder &&
                                      !hitFolder.IsSubFolder &&
                                      srcFolder.SubFolders.Count == 0 &&
                                      !string.Equals(srcFolder.Folder.ParentId, hitFolder.Id, StringComparison.OrdinalIgnoreCase);
                    if (canNestInto)
                    {
                        var localY = (this.TranslatePoint(pos, header) ?? default).Y;
                        var ratio = header.Bounds.Height > 1 ? localY / header.Bounds.Height : 0.5;
                        cls = ratio < 0.28 ? "drop-before" : ratio > 0.72 ? "drop-after" : "drop-into";
                    }
                    else
                    {
                        cls = IsInFirstHalf(pos, header, vertical: true) ? "drop-before" : "drop-after";
                    }
                }
                break;

            case DragKind.Tab:
                if (FindSessionTab(hit) is { } tabBtn && !ReferenceEquals(tabBtn, _dragSource))
                {
                    target = tabBtn;
                    cls = IsInFirstHalf(pos, tabBtn, vertical: false) ? "drop-before" : "drop-after";
                }
                break;
        }

        SetDropIndicator(target, cls);
        UpdateGapInsertionLine(target, cls);
    }

    private void UpdateGapInsertionLine(Control? target, string? cls)
    {
        if (target is null || cls is not ("drop-before" or "drop-after"))
        {
            DragInsertBar.IsVisible = false;
            DragInsertDot.IsVisible = false;
            return;
        }

        var origin = target.TranslatePoint(default, this) ?? default;
        var w = target.Bounds.Width;
        var h = target.Bounds.Height;

        if (_dragKind == DragKind.Tab)
        {
            // Vertical insertion bar between horizontal session tabs
            var lineX = cls == "drop-before" ? origin.X - 3.0 : origin.X + w + 1.0;
            var lineY = origin.Y + 3.0;
            var lineH = Math.Max(14, h - 6.0);

            DragInsertBar.Width = 2.5;
            DragInsertBar.Height = lineH;
            Canvas.SetLeft(DragInsertBar, lineX);
            Canvas.SetTop(DragInsertBar, lineY);

            Canvas.SetLeft(DragInsertDot, lineX - 2.25);
            Canvas.SetTop(DragInsertDot, lineY - 3.5);
        }
        else
        {
            // Crisp horizontal insertion line + endpoint circle right in the gap between tree items!
            var lineX = origin.X + 8.0;
            var lineW = Math.Max(40, w - 12.0);
            var lineY = cls == "drop-before" ? origin.Y - 1.5 : origin.Y + h - 0.5;

            DragInsertBar.Width = lineW;
            DragInsertBar.Height = 2.5;
            Canvas.SetLeft(DragInsertBar, lineX);
            Canvas.SetTop(DragInsertBar, lineY);

            Canvas.SetLeft(DragInsertDot, lineX - 4.0);
            Canvas.SetTop(DragInsertDot, lineY - 2.25);
        }

        DragInsertBar.IsVisible = true;
        DragInsertDot.IsVisible = true;
    }

    private bool IsInFirstHalf(Point pos, Control target, bool vertical)
    {
        var local = this.TranslatePoint(pos, target) ?? default;
        return vertical ? local.Y < target.Bounds.Height / 2 : local.X < target.Bounds.Width / 2;
    }

    private void SetDropIndicator(Control? target, string? cls)
    {
        if (ReferenceEquals(target, _dropTarget) && cls == _dropClass) return;
        _dropTarget?.Classes.Remove("drop-into");
        _dropTarget = target;
        _dropClass = cls;
        if (target is not null && cls == "drop-into")
        {
            target.Classes.Add("drop-into");
        }
    }

    private async void OnDragPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragActive || DataContext is not MainWorkbenchViewModel vm)
        {
            ResetDragState();
            return;
        }

        e.Handled = true;
        var (kind, item, target, cls, splitSide) = (_dragKind, _dragItem, _dropTarget, _dropClass, _splitDropSide);
        ResetDragState();
        e.Pointer.Capture(null);

        try
        {
            if (splitSide != SplitDropSide.None)
            {
                var rightSide = splitSide == SplitDropSide.Right;
                if (kind == DragKind.Tab && item is SessionTabViewModel splitTab)
                {
                    vm.PlaceTabInSplitSlot(splitTab, rightSide);
                }
                else if (kind == DragKind.Node && item is NodeItemViewModel splitNode)
                {
                    await vm.OpenNodeInSplitSlotAsync(splitNode, rightSide);
                }
                return;
            }

            if (target is null || cls is null) return;

            switch (kind)
            {
                case DragKind.Node when item is NodeItemViewModel node:
                    if (target is Button { DataContext: FolderGroupViewModel intoGroup })
                    {
                        await vm.MoveNodeAsync(node, intoGroup, beforeItem: null);
                    }
                    else if (target.Tag is NodeItemViewModel anchor &&
                             vm.FindContainingFolder(anchor) is { } anchorGroup)
                    {
                        var before = cls == "drop-before" ? anchor : NextOf(anchorGroup.Items, anchor);
                        await vm.MoveNodeAsync(node, anchorGroup, before);
                    }
                    break;

                case DragKind.Folder when item is FolderGroupViewModel folder && target.DataContext is FolderGroupViewModel anchorFolder:
                    if (cls == "drop-into")
                    {
                        await vm.NestFolderIntoRootAsync(folder, anchorFolder);
                    }
                    else
                    {
                        var siblingList = anchorFolder.IsSubFolder
                            ? vm.FolderGroups.FirstOrDefault(r => string.Equals(r.Id, anchorFolder.Folder.ParentId, StringComparison.OrdinalIgnoreCase))?.SubFolders
                            : vm.FolderGroups;
                        var beforeFolder = cls == "drop-before"
                            ? anchorFolder
                            : (siblingList is not null ? NextOf(siblingList, anchorFolder) : null);
                        await vm.MoveFolderAsync(folder, beforeFolder);
                    }
                    break;

                case DragKind.Tab when item is SessionTabViewModel tab && target.DataContext is SessionTabViewModel anchorTab:
                    vm.MoveSessionTab(tab, cls == "drop-before" ? anchorTab : NextOf(vm.TabStrip, anchorTab));
                    break;
            }
        }
        catch (Exception ex)
        {
            vm.StatusBanner = SecurityValidator.RedactSensitiveText(ex.Message);
        }
    }

    private static T? NextOf<T>(IList<T> list, T anchor) where T : class
    {
        var idx = list.IndexOf(anchor);
        return idx >= 0 && idx + 1 < list.Count ? list[idx + 1] : null;
    }

    private void OnDragPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_dragActive && ReferenceEquals(e.Source, this)) ResetDragState();
    }

    private void ResetDragState()
    {
        _dragSource?.Classes.Remove("dragging-source");
        SetDropIndicator(null, null);
        DragInsertBar.IsVisible = false;
        DragInsertDot.IsVisible = false;
        DragSplitDropPreview.IsVisible = false;
        DragOverlayCanvas.IsVisible = false;
        if (_dragActive) Cursor = Cursor.Default;
        _dragKind = DragKind.None;
        _splitDropSide = SplitDropSide.None;
        _dragSource = null;
        _dragItem = null;
        _dragActive = false;
    }

    // ==================== Split View Chrome & Interactive Resizer ====================
    private void OnSessionViewportHostSizeChanged(object? sender, SizeChangedEventArgs e) =>
        UpdateSplitChromeBounds();

    private void UpdateSplitChromeBounds()
    {
        if (SessionItemsControl.ItemsPanelRoot is { } panelRoot)
        {
            panelRoot.InvalidateMeasure();
            panelRoot.InvalidateArrange();
        }

        if (DataContext is not MainWorkbenchViewModel vm || !vm.IsSplitViewEnabled)
        {
            return;
        }

        var hostW = Math.Max(0, SessionViewportHost.Bounds.Width);
        var usableW = Math.Max(0, hostW - SplitViewportPanel.SplitterWidth);
        var leftW = Math.Floor(usableW * Math.Clamp(vm.SplitRatio, 0.2, 0.8));

        SplitResizeHandle.Margin = new Thickness(leftW, 0, 0, 0);
        SplitRightEmptyCard.Margin = new Thickness(leftW + SplitViewportPanel.SplitterWidth, 0, 0, 0);
    }

    private void OnSplitHandlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _isDraggingSplitResizeHandle = true;
        e.Pointer.Capture(SplitResizeHandle);
        e.Handled = true;
    }

    private void OnSplitHandlePointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingSplitResizeHandle || DataContext is not MainWorkbenchViewModel vm) return;
        var totalW = SessionViewportHost.Bounds.Width;
        if (totalW <= 120) return;
        var posInHost = e.GetPosition(SessionViewportHost);
        vm.SplitRatio = Math.Clamp(posInHost.X / totalW, 0.2, 0.8);
        e.Handled = true;
    }

    private void OnSplitHandlePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDraggingSplitResizeHandle) return;
        _isDraggingSplitResizeHandle = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnSessionPanePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Border { Tag: SessionTabViewModel tab } &&
            DataContext is MainWorkbenchViewModel { IsSplitViewEnabled: true } vm &&
            !ReferenceEquals(vm.ActiveSessionTab, tab))
        {
            vm.SelectSessionTabCommand.Execute(tab);
        }
    }

    private void OnWorkbenchDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is MainWorkbenchViewModel vm)
        {
            vm.PickSshKeyFileCallback = PickSshKeyFileAsync;
            vm.CopyTextToClipboardCallback = CopyTextToClipboardAsync;
            vm.SplitLayoutInvalidated += () => Dispatcher.UIThread.Post(UpdateSplitChromeBounds, DispatcherPriority.Render);
        }
    }

    private async Task CopyTextToClipboardAsync(string text)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    private async Task<string?> PickSshKeyFileAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return null;

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select SSH Private Key (id_ed25519 / id_rsa / .pem)",
            AllowMultiple = false
        });

        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        if (e.Source is Visual v)
        {
            for (Visual? cur = v; cur is not null && !ReferenceEquals(cur, sender); cur = cur.GetVisualParent())
            {
                if (cur is Button or TextBox) return;
            }
        }

        if (TopLevel.GetTopLevel(this) is Window win)
        {
            if (e.ClickCount == 2)
            {
                win.WindowState = win.WindowState == WindowState.Maximized
                    ? WindowState.Normal
                    : WindowState.Maximized;
            }
            else
            {
                win.BeginMoveDrag(e);
            }
        }
    }

    private void OnGlobalKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is MainWorkbenchViewModel escVm && escVm.IsAnyModalOpen)
        {
            if (escVm.DismissTopmostModal())
            {
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Enter && DataContext is MainWorkbenchViewModel enterVm && enterVm.IsConfirmModalOpen)
        {
            enterVm.AcceptConfirmModalCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F11 && DataContext is MainWorkbenchViewModel fvm)
        {
            fvm.EnterSessionFullScreenCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F2 && e.Source is not TextBox && DataContext is MainWorkbenchViewModel rvm)
        {
            rvm.BeginRenameNodeCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.K)
        {
            SearchBox.Focus();
            e.Handled = true;
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.B &&
                 DataContext is MainWorkbenchViewModel vm)
        {
            vm.ToggleLeftPaneCommand.Execute(null);
            e.Handled = true;
        }
    }

    // ==================== DataGrip-Style Inline Tree Rename Handlers ====================
    private void OnInlineEditBoxPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty && sender is TextBox { IsVisible: true } tb)
        {
            Dispatcher.UIThread.Post(() =>
            {
                tb.Focus();
                tb.SelectAll();
            }, DispatcherPriority.Input);
        }
    }

    private async void OnInlineFolderEditKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: FolderGroupViewModel grp }) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await grp.CommitInlineRenameAsync();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            grp.CancelInlineRename();
        }
    }

    private async void OnInlineFolderEditLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: FolderGroupViewModel grp })
        {
            await grp.CommitInlineRenameAsync();
        }
    }

    private async void OnInlineNodeEditKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: NodeItemViewModel nodeVm }) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await nodeVm.CommitInlineRenameAsync();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            nodeVm.CancelInlineRename();
        }
    }

    private async void OnInlineNodeEditLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: NodeItemViewModel nodeVm })
        {
            await nodeVm.CommitInlineRenameAsync();
        }
    }

    private ContextMenu? _activeContextMenu;

    private void OnModalBackdropPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ReferenceEquals(e.Source, sender) && DataContext is MainWorkbenchViewModel vm && vm.DismissTopmostModal())
        {
            e.Handled = true;
        }
    }

    private void OnWorkbenchContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (DataContext is not MainWorkbenchViewModel vm) return;
        if (FindAncestor<TextBox>(e.Source, _ => true) is not null) return;

        Control? target = null;
        var menu = new ContextMenu();

        if ((FindTreeRow(e.Source) ?? FindDashCard(e.Source)) is { Tag: NodeItemViewModel nodeVm } nodeBorder)
        {
            target = nodeBorder;
            PopulateNodeContextMenu(menu, nodeVm, vm);
        }
        else if (FindFolderHeader(e.Source) is { DataContext: FolderGroupViewModel grp } folderHeader)
        {
            target = folderHeader;
            PopulateFolderContextMenu(menu, grp, vm);
        }
        else if (FindSessionTab(e.Source) is { DataContext: SessionTabViewModel tab } tabBtn)
        {
            target = tabBtn;
            PopulateTabContextMenu(menu, tab, vm);
        }

        if (target is null || menu.Items.Count == 0) return;

        _activeContextMenu?.Close();
        menu.Placement = e.TryGetPosition(target, out _) ? PlacementMode.Pointer : PlacementMode.Bottom;
        target.ContextMenu = menu;
        _activeContextMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(target.ContextMenu, menu)) target.ContextMenu = null;
            if (ReferenceEquals(_activeContextMenu, menu)) _activeContextMenu = null;
        };
        menu.Open(target);
        e.Handled = true;
    }

    private static void PopulateNodeContextMenu(ContextMenu menu, NodeItemViewModel nodeVm, MainWorkbenchViewModel vm)
    {
        vm.SelectNodeCommand.Execute(nodeVm);
        menu.Items.Clear();

        var existingOpenTab = vm.OpenTabs.FirstOrDefault(t => string.Equals(t.Node.Id, nodeVm.Id, StringComparison.OrdinalIgnoreCase));
        if (existingOpenTab is not null)
        {
            var switchItem = new MenuItem { Header = vm.Loc["Tree.SwitchOpenTab"] };
            switchItem.Click += (_, _) => vm.SelectSessionTabCommand.Execute(existingOpenTab);
            menu.Items.Add(switchItem);

            var newTabItem = new MenuItem { Header = vm.Loc["Tree.ConnectNewTab"] };
            newTabItem.Click += async (_, _) => await vm.ConnectNodeNewTabAsync(nodeVm);
            menu.Items.Add(newTabItem);
        }
        else
        {
            var connectItem = new MenuItem { Header = vm.Loc["Action.Connect"] };
            connectItem.Click += async (_, _) => await vm.ConnectNodeAsync(nodeVm);
            menu.Items.Add(connectItem);
        }

        if (vm.OpenTabs.Count > 0)
        {
            var splitRightItem = new MenuItem { Header = vm.Loc["Tab.OpenInRightSplit"] };
            splitRightItem.Click += async (_, _) => await vm.OpenNodeInSplitSlotAsync(nodeVm, rightSide: true);
            menu.Items.Add(splitRightItem);
        }

        menu.Items.Add(new Separator());

        var pinItem = new MenuItem
        {
            Header = nodeVm.IsPinned ? $"★ {vm.Loc["Tree.PinToggle"]}" : vm.Loc["Tree.PinToggle"]
        };
        pinItem.Click += async (_, _) => await vm.TogglePinNodeAsync(nodeVm);
        menu.Items.Add(pinItem);

        var renameItem = new MenuItem { Header = vm.Loc["Tree.RenameF2"] };
        renameItem.Click += (_, _) => nodeVm.BeginInlineRename();
        menu.Items.Add(renameItem);

        var moveSubMenu = new MenuItem { Header = vm.Loc["Tree.MoveToFolder"] };
        foreach (var folder in vm.AssignableFolders)
        {
            var isCurrent = string.Equals(nodeVm.Node.FolderId, folder.Id, StringComparison.OrdinalIgnoreCase);
            var folderItem = new MenuItem
            {
                Header = isCurrent ? $"✓ {folder.DisplayHierarchyName}" : folder.DisplayHierarchyName
            };
            var capturedFolder = folder;
            folderItem.Click += async (_, _) => await vm.MoveNodeToFolderAsync(nodeVm, capturedFolder);
            moveSubMenu.Items.Add(folderItem);
        }
        menu.Items.Add(moveSubMenu);

        var secSubMenu = new MenuItem { Header = vm.Loc["Inspector.SecuritySection"] };
        foreach (var (preset, label) in new[]
        {
            (SecurityPreset.Isolated, vm.Loc["Policy.IsolatedShort"]),
            (SecurityPreset.Work, vm.Loc["Policy.WorkShort"]),
            (SecurityPreset.Standard, vm.Loc["Policy.StandardShort"])
        })
        {
            var pItem = new MenuItem
            {
                Header = nodeVm.Node.SecurityPolicy.Preset == preset ? $"✓ {label}" : label
            };
            var capturedPreset = preset;
            pItem.Click += (_, _) =>
            {
                vm.SelectNodeCommand.Execute(nodeVm);
                vm.SetSelectedSecurityPresetCommand.Execute(capturedPreset);
            };
            secSubMenu.Items.Add(pItem);
        }
        menu.Items.Add(secSubMenu);

        if (nodeVm.IsManagedRuntime && nodeVm.IsRunning)
        {
            menu.Items.Add(new Separator());
            var saveStateItem = new MenuItem { Header = vm.Loc["Action.SaveState"] };
            saveStateItem.Click += async (_, _) => await vm.SaveNodeStateAsync(nodeVm);
            menu.Items.Add(saveStateItem);

            var restartItem = new MenuItem { Header = vm.Loc["Action.Restart"] };
            restartItem.Click += (_, _) => vm.RequestRestartNode(nodeVm);
            menu.Items.Add(restartItem);

            var shutdownItem = new MenuItem { Header = vm.Loc["Action.Shutdown"] };
            shutdownItem.Click += (_, _) => vm.RequestShutdownNode(nodeVm);
            menu.Items.Add(shutdownItem);

            var forceOffItem = new MenuItem
            {
                Header = vm.Loc["Action.ForceOff"],
                Foreground = new SolidColorBrush(Color.Parse("#F87171"))
            };
            forceOffItem.Click += (_, _) => vm.RequestTurnOffNode(nodeVm);
            menu.Items.Add(forceOffItem);
        }

        if (!nodeVm.IsManagedRuntime)
        {
            menu.Items.Add(new Separator());
            var deleteItem = new MenuItem
            {
                Header = vm.Loc["Action.Delete"],
                Foreground = new SolidColorBrush(Color.Parse("#F87171"))
            };
            deleteItem.Click += (_, _) => vm.RequestDeleteNode(nodeVm);
            menu.Items.Add(deleteItem);
        }
    }

    private static void PopulateFolderContextMenu(ContextMenu menu, FolderGroupViewModel grp, MainWorkbenchViewModel vm)
    {
        menu.Items.Clear();

        var addConnItem = new MenuItem { Header = vm.Loc["Tree.AddConnHere"] };
        addConnItem.Click += (_, _) => vm.OpenNewConnectionInFolderCommand.Execute(grp);
        menu.Items.Add(addConnItem);

        var renameItem = new MenuItem { Header = vm.Loc["Tree.RenameF2"] };
        renameItem.Click += (_, _) => grp.BeginInlineRename();
        menu.Items.Add(renameItem);

        if (!grp.IsSubFolder)
        {
            var addSubFolderItem = new MenuItem { Header = vm.Loc["Tree.AddSubFolder"] };
            addSubFolderItem.Click += async (_, _) => await vm.AddInlineSubFolderAsync(grp);
            menu.Items.Add(addSubFolderItem);
        }
        else
        {
            var promoteItem = new MenuItem { Header = vm.Loc["Tree.PromoteToRoot"] };
            promoteItem.Click += async (_, _) => await vm.PromoteSubFolderToRootAsync(grp);
            menu.Items.Add(promoteItem);
        }

        var newFolderItem = new MenuItem { Header = vm.Loc["Tree.NewFolderInline"] };
        newFolderItem.Click += async (_, _) => await vm.AddInlineFolderCommand.ExecuteAsync(null);
        menu.Items.Add(newFolderItem);

        var runningCount = grp.Items.Count(i => i.IsManagedRuntime && i.IsRunning);
        if (runningCount > 0)
        {
            menu.Items.Add(new Separator());
            var stopFolderItem = new MenuItem { Header = $"{vm.Loc["Tree.StopFolderNow"]} ({runningCount})" };
            stopFolderItem.Click += (_, _) => vm.RequestStopFolderResources(grp);
            menu.Items.Add(stopFolderItem);
        }

        if (vm.FolderGroups.Count > 1)
        {
            menu.Items.Add(new Separator());
            var delItem = new MenuItem
            {
                Header = vm.Loc["Action.Delete"],
                Foreground = new SolidColorBrush(Color.Parse("#F87171"))
            };
            delItem.Click += (_, _) => vm.RequestDeleteFolder(grp);
            menu.Items.Add(delItem);
        }
    }

    private static void PopulateTabContextMenu(ContextMenu menu, SessionTabViewModel tab, MainWorkbenchViewModel vm)
    {
        menu.Items.Clear();

        var dupItem = new MenuItem { Header = vm.Loc["Tab.Duplicate"] };
        dupItem.Click += async (_, _) => await vm.DuplicateSessionTabAsync(tab);
        menu.Items.Add(dupItem);

        var splitItem = new MenuItem { Header = vm.Loc["Tab.OpenInRightSplit"] };
        splitItem.Click += (_, _) => vm.PlaceTabInSplitSlot(tab, rightSide: true);
        menu.Items.Add(splitItem);

        menu.Items.Add(new Separator());

        var reconnectItem = new MenuItem { Header = vm.Loc["Action.Refresh"] };
        reconnectItem.Click += (_, _) => tab.ReconnectSessionCommand.Execute(null);
        menu.Items.Add(reconnectItem);

        var fullScreenItem = new MenuItem { Header = vm.Loc["Session.FullScreen"] };
        fullScreenItem.Click += (_, _) =>
        {
            vm.SelectSessionTabCommand.Execute(tab);
            vm.EnterSessionFullScreenCommand.Execute(null);
        };
        menu.Items.Add(fullScreenItem);

        menu.Items.Add(new Separator());

        var closeItem = new MenuItem
        {
            Header = vm.Loc["Vdi.Disconnect"],
            Foreground = new SolidColorBrush(Color.Parse("#F87171"))
        };
        closeItem.Click += (_, _) => vm.RequestCloseSessionTabCommand.Execute(tab);
        menu.Items.Add(closeItem);

        if (vm.OpenTabs.Count > 1)
        {
            var closeOthersItem = new MenuItem
            {
                Header = vm.Loc["Tab.CloseOthers"],
                Foreground = new SolidColorBrush(Color.Parse("#F87171"))
            };
            closeOthersItem.Click += (_, _) => vm.CloseOtherSessionTabs(tab);
            menu.Items.Add(closeOthersItem);
        }
    }

    private static bool IsInsideInteractiveControl(object? source, Visual stopAt)
    {
        if (source is not Visual v) return false;
        for (Visual? cur = v; cur is not null && !ReferenceEquals(cur, stopAt); cur = cur.GetVisualParent())
        {
            if (cur is Button or TextBox) return true;
        }
        return false;
    }

    private async void OnTreeNodePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { Tag: NodeItemViewModel nodeVm } border || DataContext is not MainWorkbenchViewModel vm)
        {
            return;
        }

        if (nodeVm.IsEditing || IsInsideInteractiveControl(e.Source, border)) return;

        if (!ReferenceEquals(vm.SelectedNode, nodeVm))
        {
            vm.SelectNodeCommand.Execute(nodeVm);
        }

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount >= 2)
        {
            await vm.ConnectNodeAsync(nodeVm);
        }
    }

    private async void OnDashboardRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { Tag: NodeItemViewModel nodeVm } border || DataContext is not MainWorkbenchViewModel vm)
        {
            return;
        }

        if (IsInsideInteractiveControl(e.Source, border)) return;

        if (!ReferenceEquals(vm.SelectedNode, nodeVm))
        {
            vm.SelectNodeCommand.Execute(nodeVm);
        }

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.ClickCount >= 2)
        {
            await vm.ConnectNodeAsync(nodeVm);
        }
    }
}
