using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using VDesk.Application.Localization;
using VDesk.Transports.Ssh;

namespace VDesk.UI.Mobile.Controls;

/// <summary>
/// Two-row scrollable special-key strip docked above the mobile soft keyboard for SSH &amp; Deck PTY sessions.
/// Supports sticky one-shot Ctrl and Alt modifiers.
/// </summary>
public sealed class MobileTerminalKeyBar : Border
{
    private static readonly IBrush KeyIdleBg = new SolidColorBrush(Color.Parse("#1A2030"));
    private static readonly IBrush KeyActiveBg = new SolidColorBrush(Color.Parse("#4F74F3"));
    private static readonly IBrush KeyBorder = new SolidColorBrush(Color.Parse("#283148"));

    private readonly Button _ctrlBtn;
    private readonly Button _altBtn;
    private VtTerminalCanvas? _terminal;
    private bool _stickyCtrl;
    private bool _stickyAlt;

    public bool IsCtrlArmed => _stickyCtrl;
    public bool IsAltArmed => _stickyAlt;

    public MobileTerminalKeyBar()
    {
        Background = new SolidColorBrush(Color.Parse("#10141F"));
        BorderBrush = new SolidColorBrush(Color.Parse("#22293B"));
        BorderThickness = new Thickness(0, 1, 0, 0);
        Padding = new Thickness(6, 5);

        _ctrlBtn = MakeKeyButton("Ctrl", isSticky: true);
        _ctrlBtn.Click += (_, _) =>
        {
            _stickyCtrl = !_stickyCtrl;
            RefreshStickyVisuals();
            _terminal?.Focus();
        };

        _altBtn = MakeKeyButton("Alt", isSticky: true);
        _altBtn.Click += (_, _) =>
        {
            _stickyAlt = !_stickyAlt;
            RefreshStickyVisuals();
            _terminal?.Focus();
        };

        var row1 = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Children =
            {
                MakeSeqButton("Esc", "\x1b"),
                MakeSeqButton("Tab", "\t"),
                _ctrlBtn,
                _altBtn,
                MakeRawButton("^C", [0x03]),
                MakeCursorButton("↑", "\x1bOA", "\x1b[A"),
                MakeCursorButton("↓", "\x1bOB", "\x1b[B"),
                MakeCursorButton("←", "\x1bOD", "\x1b[D"),
                MakeCursorButton("→", "\x1bOC", "\x1b[C"),
                MakeActionButton(LocalizationService.T("Mobile.KeyPaste"), async () =>
                {
                    if (_terminal is not null)
                    {
                        await _terminal.PasteClipboardAsync();
                        _terminal.Focus();
                    }
                })
            }
        };

        var row2 = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Children =
            {
                MakeCursorButton("Home", "\x1bOH", "\x1b[H"),
                MakeCursorButton("End", "\x1bOF", "\x1b[F"),
                MakeSeqButton("PgUp", "\x1b[5~"),
                MakeSeqButton("PgDn", "\x1b[6~"),
                MakeSeqButton("-", "-"),
                MakeSeqButton("/", "/"),
                MakeSeqButton("|", "|"),
                MakeSeqButton("~", "~"),
                MakeActionButton("A-", () =>
                {
                    _terminal?.AdjustFontSize(-1.0);
                    _terminal?.Focus();
                    return Task.CompletedTask;
                }),
                MakeActionButton("A+", () =>
                {
                    _terminal?.AdjustFontSize(1.0);
                    _terminal?.Focus();
                    return Task.CompletedTask;
                })
            }
        };

        Child = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new ScrollViewer
                {
                    HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden,
                    VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                    Content = row1
                },
                new ScrollViewer
                {
                    HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden,
                    VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                    Content = row2
                }
            }
        };
    }

    public void Attach(VtTerminalCanvas terminal)
    {
        if (_terminal is not null)
        {
            _terminal.OutboundModifierInterceptor = null;
        }

        _terminal = terminal;
        _terminal.OutboundModifierInterceptor = ApplyAndConsumeStickyModifiers;
    }

    public byte[] ApplyAndConsumeStickyModifiers(byte[] raw)
    {
        if (!_stickyCtrl && !_stickyAlt) return raw;

        var ctrl = _stickyCtrl;
        var alt = _stickyAlt;
        _stickyCtrl = false;
        _stickyAlt = false;
        RefreshStickyVisuals();

        return VtModifierTransformer.ApplyModifiers(raw, ctrl, alt);
    }

    private void RefreshStickyVisuals()
    {
        _ctrlBtn.Background = _stickyCtrl ? KeyActiveBg : KeyIdleBg;
        _altBtn.Background = _stickyAlt ? KeyActiveBg : KeyIdleBg;
    }

    private Button MakeSeqButton(string label, string seq) =>
        MakeRawButton(label, Encoding.UTF8.GetBytes(seq));

    private Button MakeRawButton(string label, byte[] raw)
    {
        var b = MakeKeyButton(label);
        b.Click += (_, _) =>
        {
            if (_terminal is null) return;
            var transformed = ApplyAndConsumeStickyModifiers(raw);
            _terminal.SendDirectBytes(transformed);
            _terminal.Focus();
        };
        return b;
    }

    private Button MakeCursorButton(string label, string appSeq, string normalSeq)
    {
        var b = MakeKeyButton(label);
        b.Click += (_, _) =>
        {
            if (_terminal is null) return;
            var seq = _terminal.Buffer.ApplicationCursorKeys ? appSeq : normalSeq;
            _terminal.SendDirectBytes(Encoding.UTF8.GetBytes(seq));
            _terminal.Focus();
        };
        return b;
    }

    private static Button MakeActionButton(string label, Func<Task> action)
    {
        var b = MakeKeyButton(label);
        b.Click += async (_, _) => await action();
        return b;
    }

    private static Button MakeKeyButton(string label, bool isSticky = false) => new()
    {
        Content = label,
        FontSize = 11.5,
        FontWeight = isSticky ? FontWeight.SemiBold : FontWeight.Normal,
        Foreground = Brushes.White,
        Background = KeyIdleBg,
        BorderBrush = KeyBorder,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 5),
        MinWidth = 38,
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
        Focusable = false
    };
}
