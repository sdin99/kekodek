using Avalonia;
using Avalonia.Controls;
using VDesk.UI.Shared.Abstractions;
using VDesk.UI.Shared.ViewModels;

namespace VDesk.UI.Shared.Controls;

/// <summary>
/// Arranges persistent OpenTabs children in single-pane (Full) or side-by-side Split View (SplitLeft / SplitRight)
/// WITHOUT ever re-parenting controls in the visual tree, keeping Win32 NativeControlHost (RDP / Hyper-V 2179) HWNDs 100% alive!
/// </summary>
public sealed class SplitViewportPanel : Panel
{
    public const double SplitterWidth = 6.0;

    public static readonly StyledProperty<bool> IsSplitActiveProperty =
        AvaloniaProperty.Register<SplitViewportPanel, bool>(nameof(IsSplitActive), false);

    public static readonly StyledProperty<double> SplitRatioProperty =
        AvaloniaProperty.Register<SplitViewportPanel, double>(nameof(SplitRatio), 0.5);

    static SplitViewportPanel()
    {
        AffectsMeasure<SplitViewportPanel>(IsSplitActiveProperty, SplitRatioProperty);
        AffectsArrange<SplitViewportPanel>(IsSplitActiveProperty, SplitRatioProperty);
    }

    public bool IsSplitActive
    {
        get => GetValue(IsSplitActiveProperty);
        set => SetValue(IsSplitActiveProperty, value);
    }

    public double SplitRatio
    {
        get => GetValue(SplitRatioProperty);
        set => SetValue(SplitRatioProperty, value);
    }

    private static SessionViewportSlot GetSlot(Control child) =>
        (child.DataContext as SessionTabViewModel)?.ViewportSlot ?? SessionViewportSlot.Hidden;

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = double.IsInfinity(availableSize.Width) ? 1280 : Math.Max(0, availableSize.Width);
        var h = double.IsInfinity(availableSize.Height) ? 800 : Math.Max(0, availableSize.Height);
        var ratio = Math.Clamp(SplitRatio, 0.2, 0.8);
        var usableW = Math.Max(0, w - SplitterWidth);
        var leftW = Math.Floor(usableW * ratio);
        var rightW = Math.Max(0, usableW - leftW);

        foreach (var child in Children)
        {
            var slot = GetSlot(child);
            if (!IsSplitActive)
            {
                if (slot != SessionViewportSlot.Hidden)
                {
                    child.Measure(new Size(w, h));
                }
                else
                {
                    child.Measure(default);
                }
                continue;
            }

            switch (slot)
            {
                case SessionViewportSlot.SplitLeft:
                    child.Measure(new Size(leftW, h));
                    break;
                case SessionViewportSlot.SplitRight:
                    child.Measure(new Size(rightW, h));
                    break;
                case SessionViewportSlot.Full:
                    child.Measure(new Size(w, h));
                    break;
                default:
                    child.Measure(default);
                    break;
            }
        }

        InvalidateArrange();
        return new Size(w, h);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var w = Math.Max(0, finalSize.Width);
        var h = Math.Max(0, finalSize.Height);
        var ratio = Math.Clamp(SplitRatio, 0.2, 0.8);
        var usableW = Math.Max(0, w - SplitterWidth);
        var leftW = Math.Floor(usableW * ratio);
        var rightX = leftW + SplitterWidth;
        var rightW = Math.Max(0, w - rightX);

        foreach (var child in Children)
        {
            var slot = GetSlot(child);
            if (!IsSplitActive)
            {
                if (slot != SessionViewportSlot.Hidden)
                {
                    child.Arrange(new Rect(0, 0, w, h));
                }
                else
                {
                    child.Arrange(default);
                }
                continue;
            }

            switch (slot)
            {
                case SessionViewportSlot.SplitLeft:
                    child.Arrange(new Rect(0, 0, leftW, h));
                    break;
                case SessionViewportSlot.SplitRight:
                    child.Arrange(new Rect(rightX, 0, rightW, h));
                    break;
                case SessionViewportSlot.Full:
                    child.Arrange(new Rect(0, 0, w, h));
                    break;
                default:
                    child.Arrange(default);
                    break;
            }
        }

        return finalSize;
    }
}
