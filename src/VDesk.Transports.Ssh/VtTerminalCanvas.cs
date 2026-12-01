using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;

namespace VDesk.Transports.Ssh;

public sealed class VtTerminalCanvas : Control
{
    private static readonly FontFamily ResolvedMonoFamily = ResolveMonoFontFamily();
    private static readonly Typeface NormalTypeface = new(ResolvedMonoFamily);
    private static readonly Typeface BoldTypeface = new(ResolvedMonoFamily, FontStyle.Normal, FontWeight.Bold);
    private static readonly SolidColorBrush BgBrush = new(VtScreenBuffer.DefaultBg);
    private static readonly SolidColorBrush CursorBrush = new(Color.Parse("#CC6183F7"));
    private static readonly SolidColorBrush PreeditBgBrush = new(Color.Parse("#E61C253B"));
    private static readonly Pen PreeditUnderlinePen = new(new SolidColorBrush(Color.Parse("#6384F7")), 1.5);
    private static readonly Pen UnfocusedCursorPen = new(new SolidColorBrush(Color.Parse("#6183F7")), 1.2);

    private static readonly GlyphTypeface? NormalGlyphTypeface = TryResolveGlyphTypeface(NormalTypeface);
    private static readonly GlyphTypeface? BoldGlyphTypeface = TryResolveGlyphTypeface(BoldTypeface) ?? NormalGlyphTypeface;
    private static readonly ushort[] NormalAsciiGlyphs = BuildAsciiGlyphTable(NormalGlyphTypeface);
    private static readonly ushort[] BoldAsciiGlyphs = BuildAsciiGlyphTable(BoldGlyphTypeface);
    private static readonly long MinCoalesceIntervalTicks = Stopwatch.Frequency * 4 / 1000; // 4ms (~240Hz cap under heavy floods)

    /// <summary>
    /// Y-independent visual cache attached to each <see cref="VtRow"/>.
    /// Survives terminal line scrolling and scrollback navigation with zero text re-shaping.
    /// </summary>
    private sealed class RowVisualCache : IDisposable
    {
        public ulong Version;
        public double CellWidth;
        public readonly List<(double X, double Width, IBrush Brush)> BgSpans = [];
        public readonly List<(IBrush Brush, GlyphRun Run)> FastGlyphRuns = [];
        public readonly List<(double X, FormattedText Text)> FallbackTextRuns = [];

        public void ClearRuns()
        {
            BgSpans.Clear();
            foreach (var (_, run) in FastGlyphRuns) run.Dispose();
            FastGlyphRuns.Clear();
            FallbackTextRuns.Clear();
        }

        public void Dispose() => ClearRuns();
    }

    private sealed class VtImeClient(VtTerminalCanvas owner) : TextInputMethodClient
    {
        public override Visual TextViewVisual => owner;
        public override bool SupportsPreedit => true;
        public override bool SupportsSurroundingText => false;
        public override string SurroundingText => string.Empty;
        public override Rect CursorRectangle => owner.GetCursorRect();
        public override TextSelection Selection { get; set; }

        public override void SetPreeditText(string? preeditText) => owner.UpdatePreedit(preeditText);
        public override void SetPreeditText(string? preeditText, int? cursorPos) => owner.UpdatePreedit(preeditText);
        public void NotifyCursorMoved() => RaiseCursorRectangleChanged();
    }

    private readonly Dictionary<Color, SolidColorBrush> _brushCache = new();
    private readonly DispatcherTimer _blinkTimer;
    private readonly DispatcherTimer _floodCoalesceTimer;
    private readonly VtImeClient _imeClient;
    private readonly object _rxLock = new();
    private readonly Decoder _rxDecoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder _pendingRx = new(16384);
    private int _rxFlushScheduled;
    private long _lastUiFlushTimestamp;
    private string? _preeditText;

    private double _cellWidth = 8.0;
    private double _cellHeight = 18.0;
    private double _baselineY = 14.0;
    private double _fontSizePx = 13.0;
    private const double PaddingPx = 10.0;
    private double? _touchDragLastY;
    private double _touchDragRemainderPx;

    private int _scrollOffsetFromBottom;
    private bool _cursorBlinkOn = true;
    private bool _blinkCursor;

    public static bool GlobalBlinkCursor { get; set; } = false;
    public double FontSizePx => _fontSizePx;

    /// <summary>
    /// Optional one-shot sticky modifier hook used by mobile touch keybars (e.g. Sticky Ctrl / Sticky Alt).
    /// </summary>
    public Func<byte[], byte[]>? OutboundModifierInterceptor { get; set; }

    public void SetFontSize(double sizePx)
    {
        var clamped = Math.Clamp(Math.Round(sizePx * 2.0) / 2.0, 8.0, 24.0);
        if (Math.Abs(clamped - _fontSizePx) < 0.05) return;

        _fontSizePx = clamped;
        MeasureGlyphMetrics();
        RecalculateGridDimensions(Bounds.Size);
        _imeClient.NotifyCursorMoved();
        InvalidateVisual();
    }

    public void AdjustFontSize(double deltaPx) => SetFontSize(_fontSizePx + deltaPx);

    public bool BlinkCursor
    {
        get => _blinkCursor;
        set
        {
            _blinkCursor = value;
            if (value)
            {
                if (!_blinkTimer.IsEnabled) _blinkTimer.Start();
            }
            else
            {
                _blinkTimer.Stop();
                _cursorBlinkOn = true;
                InvalidateVisual();
            }
        }
    }

    public VtScreenBuffer Buffer { get; } = new(120, 36);
    public bool AllowClipboardPaste { get; set; } = true;

    public event Action<byte[]>? UserBytesEntered;
    public event Action<uint, uint, uint, uint>? TerminalGridResized;

    static VtTerminalCanvas()
    {
        TextInputMethodClientRequestedEvent.AddClassHandler<VtTerminalCanvas>((canvas, e) =>
        {
            e.Client = canvas._imeClient;
        });
    }

    public VtTerminalCanvas()
    {
        _imeClient = new VtImeClient(this);
        Focusable = true;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);
        MeasureGlyphMetrics();

        _floodCoalesceTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(4)
        };
        _floodCoalesceTimer.Tick += (_, _) =>
        {
            _floodCoalesceTimer.Stop();
            FlushPendingRxOnUiThread();
        };

        _blinkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(530) };
        _blinkTimer.Tick += (_, _) =>
        {
            if (!_blinkCursor)
            {
                _blinkTimer.Stop();
                _cursorBlinkOn = true;
                return;
            }
            if (IsFocused)
            {
                _cursorBlinkOn = !_cursorBlinkOn;
                InvalidateVisual();
            }
        };

        BlinkCursor = GlobalBlinkCursor;

        GotFocus += (_, _) => { _cursorBlinkOn = true; _imeClient.NotifyCursorMoved(); InvalidateVisual(); };
        LostFocus += (_, _) => { _cursorBlinkOn = true; _preeditText = null; InvalidateVisual(); };
    }

    private static FontFamily ResolveMonoFontFamily()
    {
        try
        {
            var installed = FontManager.Current.SystemFonts;
            foreach (var preferred in new[] { "Cascadia Mono", "Cascadia Code", "JetBrains Mono", "Consolas", "Droid Sans Mono", "monospace" })
            {
                if (installed.Any(f => string.Equals(f.Name, preferred, StringComparison.OrdinalIgnoreCase)))
                {
                    return new FontFamily($"{preferred}, fonts:NotoCjk#Noto Sans CJK KR");
                }
            }
        }
        catch
        {
            // Headless unit test environment
        }
        return new FontFamily("Consolas, Droid Sans Mono, monospace, fonts:NotoCjk#Noto Sans CJK KR");
    }

    private static GlyphTypeface? TryResolveGlyphTypeface(Typeface tf)
    {
        try
        {
            if (FontManager.Current.TryGetGlyphTypeface(tf, out var gtf))
            {
                return gtf;
            }
        }
        catch
        {
            // Headless unit test environment
        }
        return null;
    }

    private static ushort[] BuildAsciiGlyphTable(GlyphTypeface? gtf)
    {
        var table = new ushort[128];
        if (gtf is null) return table;
        try
        {
            var map = gtf.CharacterToGlyphMap;
            for (var ch = 32; ch < 127; ch++)
            {
                if (map.TryGetGlyph(ch, out var glyph))
                {
                    table[ch] = glyph;
                }
            }
        }
        catch
        {
            // Fallback safely if font map unavailable
        }
        return table;
    }

    internal Rect GetCursorRect()
    {
        var cx = PaddingPx + Buffer.CursorCol * _cellWidth;
        var cy = PaddingPx + Buffer.CursorRow * _cellHeight;
        return new Rect(cx, cy, _cellWidth, _cellHeight);
    }

    internal void UpdatePreedit(string? text)
    {
        var next = string.IsNullOrEmpty(text) ? null : text;
        if (_preeditText == next) return;
        _preeditText = next;
        InvalidateVisual();
    }

    /// <summary>
    /// Thread-safe, zero-latency interactive / 240Hz flood-coalesced UTF-8 ingestion.
    /// </summary>
    public void EnqueueUtf8Bytes(ReadOnlySpan<byte> utf8Bytes)
    {
        if (utf8Bytes.IsEmpty) return;

        var maxChars = Encoding.UTF8.GetMaxCharCount(utf8Bytes.Length);
        var rented = ArrayPool<char>.Shared.Rent(maxChars);
        var schedule = false;
        try
        {
            lock (_rxLock)
            {
                var charCount = _rxDecoder.GetChars(utf8Bytes, rented, flush: false);
                if (charCount > 0)
                {
                    _pendingRx.Append(rented, 0, charCount);
                    schedule = Interlocked.CompareExchange(ref _rxFlushScheduled, 1, 0) == 0;
                }
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }

        if (schedule)
        {
            ScheduleUiFlush();
        }
    }

    public void EnqueueText(ReadOnlySpan<char> chars)
    {
        if (chars.IsEmpty) return;
        bool schedule;
        lock (_rxLock)
        {
            _pendingRx.Append(chars);
            schedule = Interlocked.CompareExchange(ref _rxFlushScheduled, 1, 0) == 0;
        }
        if (schedule)
        {
            ScheduleUiFlush();
        }
    }

    private void ScheduleUiFlush()
    {
        var elapsed = Stopwatch.GetTimestamp() - Volatile.Read(ref _lastUiFlushTimestamp);
        if (elapsed >= MinCoalesceIntervalTicks)
        {
            // Idle / interactive keystroke echo: dispatch immediately at Input priority (0ms timer wait!)
            Dispatcher.UIThread.Post(FlushPendingRxOnUiThread, DispatcherPriority.Input);
        }
        else
        {
            // Sustained high-volume flood (e.g. dmesg / find /): coalesce into a 4ms (~240Hz) frame slice
            Dispatcher.UIThread.Post(() =>
            {
                if (!_floodCoalesceTimer.IsEnabled)
                {
                    _floodCoalesceTimer.Start();
                }
            }, DispatcherPriority.Input);
        }
    }

    private void FlushPendingRxOnUiThread()
    {
        string? batch = null;
        lock (_rxLock)
        {
            Interlocked.Exchange(ref _rxFlushScheduled, 0);
            if (_pendingRx.Length > 0)
            {
                batch = _pendingRx.ToString();
                _pendingRx.Clear();
            }
        }

        if (string.IsNullOrEmpty(batch)) return;
        Volatile.Write(ref _lastUiFlushTimestamp, Stopwatch.GetTimestamp());
        Buffer.Feed(batch);
        _scrollOffsetFromBottom = 0;
        _cursorBlinkOn = true;
        _imeClient.NotifyCursorMoved();
        InvalidateVisual();
    }

    public void FeedOutput(ReadOnlySpan<char> chars)
    {
        Buffer.Feed(chars);
        _scrollOffsetFromBottom = 0;
        _cursorBlinkOn = true;
        InvalidateVisual();
    }

    public void ClearAll()
    {
        lock (_rxLock)
        {
            _pendingRx.Clear();
            _rxDecoder.Reset();
            Interlocked.Exchange(ref _rxFlushScheduled, 0);
        }
        _preeditText = null;
        Buffer.Reset();
        _scrollOffsetFromBottom = 0;
        InvalidateVisual();
    }

    public void SyncGridToBounds() => RecalculateGridDimensions(Bounds.Size);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        _cursorBlinkOn = true;
        InvalidateVisual();

        var pt = e.GetCurrentPoint(this);
        if (e.Pointer.Type == PointerType.Touch)
        {
            _touchDragLastY = pt.Position.Y;
            _touchDragRemainderPx = 0;
            return;
        }

        if (pt.Properties.IsRightButtonPressed && AllowClipboardPaste)
        {
            _ = PasteFromClipboardAsync();
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer.Type != PointerType.Touch || _touchDragLastY is not { } lastY) return;

        var maxScroll = Buffer.ScrollbackCount;
        var curY = e.GetPosition(this).Y;
        _touchDragLastY = curY;
        if (maxScroll <= 0) return;

        _touchDragRemainderPx += curY - lastY;
        var lineDelta = (int)(_touchDragRemainderPx / Math.Max(12.0, _cellHeight));
        if (lineDelta != 0)
        {
            _touchDragRemainderPx -= lineDelta * Math.Max(12.0, _cellHeight);
            var next = Math.Clamp(_scrollOffsetFromBottom + lineDelta, 0, maxScroll);
            if (next != _scrollOffsetFromBottom)
            {
                _scrollOffsetFromBottom = next;
                InvalidateVisual();
            }
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer.Type == PointerType.Touch)
        {
            _touchDragLastY = null;
            _touchDragRemainderPx = 0;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var maxScroll = Buffer.ScrollbackCount;
        if (maxScroll <= 0) return;

        var deltaLines = (int)Math.Round(e.Delta.Y * 3);
        var next = Math.Clamp(_scrollOffsetFromBottom + deltaLines, 0, maxScroll);
        if (next != _scrollOffsetFromBottom)
        {
            _scrollOffsetFromBottom = next;
            InvalidateVisual();
        }
        e.Handled = true;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        RecalculateGridDimensions(e.NewSize);
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        _preeditText = null;
        if (string.IsNullOrEmpty(e.Text)) return;
        if (e.Text.Length == 1 && e.Text[0] < ' ') return;

        _scrollOffsetFromBottom = 0;
        EmitUtf8(e.Text);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        // Clipboard Paste: Ctrl+Shift+V (or Shift+Insert)
        if (((ctrl && shift && e.Key == Key.V) || (shift && e.Key == Key.Insert)) && AllowClipboardPaste)
        {
            _ = PasteFromClipboardAsync();
            e.Handled = true;
            return;
        }

        // Ctrl+A .. Ctrl+Z control characters
        if (ctrl && !alt && !shift && e.Key >= Key.A && e.Key <= Key.Z)
        {
            var ctrlByte = (byte)(e.Key - Key.A + 1);
            UserBytesEntered?.Invoke([ctrlByte]);
            _scrollOffsetFromBottom = 0;
            e.Handled = true;
            return;
        }

        var appCursor = Buffer.ApplicationCursorKeys;
        string? seq = e.Key switch
        {
            Key.Enter => "\r",
            Key.Back => "\x7f",
            Key.Tab => shift ? "\x1b[Z" : "\t",
            Key.Escape => "\x1b",
            Key.Up => appCursor ? "\x1bOA" : "\x1b[A",
            Key.Down => appCursor ? "\x1bOB" : "\x1b[B",
            Key.Right => appCursor ? "\x1bOC" : "\x1b[C",
            Key.Left => appCursor ? "\x1bOD" : "\x1b[D",
            Key.Home => appCursor ? "\x1bOH" : "\x1b[H",
            Key.End => appCursor ? "\x1bOF" : "\x1b[F",
            Key.Insert => "\x1b[2~",
            Key.Delete => "\x1b[3~",
            Key.PageUp => "\x1b[5~",
            Key.PageDown => "\x1b[6~",
            Key.F1 => "\x1bOP",
            Key.F2 => "\x1bOQ",
            Key.F3 => "\x1bOR",
            Key.F4 => "\x1bOS",
            Key.F5 => "\x1b[15~",
            Key.F6 => "\x1b[17~",
            Key.F7 => "\x1b[18~",
            Key.F8 => "\x1b[19~",
            Key.F9 => "\x1b[20~",
            Key.F10 => "\x1b[21~",
            Key.F12 => "\x1b[24~",
            _ => null
        };

        if (seq is not null)
        {
            _scrollOffsetFromBottom = 0;
            EmitUtf8(seq);
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.FillRectangle(BgBrush, bounds);

        var rows = Buffer.Rows;
        var cols = Buffer.Cols;
        var scrollOffset = _scrollOffsetFromBottom;

        for (var r = 0; r < rows; r++)
        {
            var y = PaddingPx + r * _cellHeight;
            if (y + _cellHeight < 0 || y > bounds.Height) continue;

            var vtRow = Buffer.GetVisibleRow(r, scrollOffset);
            if (vtRow is null) continue;

            if (vtRow.RenderCache is not RowVisualCache cached)
            {
                cached = new RowVisualCache();
                vtRow.RenderCache = cached;
            }

            if (cached.Version != vtRow.Version || Math.Abs(cached.CellWidth - _cellWidth) > 0.01)
            {
                BuildRowVisuals(cached, vtRow.Cells, cols);
                cached.Version = vtRow.Version;
                cached.CellWidth = _cellWidth;
            }

            foreach (var bg in cached.BgSpans)
            {
                context.FillRectangle(bg.Brush, new Rect(bg.X, y, bg.Width, _cellHeight + 0.5));
            }

            if (cached.FastGlyphRuns.Count > 0 || cached.FallbackTextRuns.Count > 0)
            {
                using (context.PushTransform(Matrix.CreateTranslation(0, y)))
                {
                    foreach (var gr in cached.FastGlyphRuns)
                    {
                        context.DrawGlyphRun(gr.Brush, gr.Run);
                    }
                    foreach (var ft in cached.FallbackTextRuns)
                    {
                        context.DrawText(ft.Text, new Point(ft.X, 1));
                    }
                }
            }
        }

        // Draw Cursor + Active Korean/CJK IME Pre-edit Composition Overlay
        if (scrollOffset == 0)
        {
            var cx = PaddingPx + Buffer.CursorCol * _cellWidth;
            var cy = PaddingPx + Buffer.CursorRow * _cellHeight;

            if (!string.IsNullOrEmpty(_preeditText))
            {
                var preFt = new FormattedText(
                    _preeditText,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    NormalTypeface,
                    FontSizePx,
                    Brushes.White);
                var pw = Math.Max(_cellWidth * 2, preFt.Width + 2);
                var preRect = new Rect(cx, cy, pw, _cellHeight);
                context.FillRectangle(PreeditBgBrush, preRect);
                context.DrawText(preFt, new Point(cx + 1, cy + 1));
                context.DrawLine(PreeditUnderlinePen, new Point(cx, cy + _cellHeight - 1), new Point(cx + pw, cy + _cellHeight - 1));
            }
            else if (Buffer.CursorVisible)
            {
                var cursorRect = new Rect(cx, cy + 1, _cellWidth, _cellHeight - 1);
                if (IsFocused)
                {
                    if (_cursorBlinkOn)
                    {
                        context.FillRectangle(CursorBrush, cursorRect);
                    }
                }
                else
                {
                    context.DrawRectangle(null, UnfocusedCursorPen, cursorRect);
                }
            }
        }
    }

    private void BuildRowVisuals(RowVisualCache target, VtCell[] cells, int cols)
    {
        target.ClearRuns();
        var lenLimit = Math.Min(cols, cells.Length);

        // 1. Coalesce adjacent non-default background colors
        var bgStart = -1;
        var bgColor = VtScreenBuffer.DefaultBg;
        for (var c = 0; c < lenLimit; c++)
        {
            var cellBg = cells[c].Bg;
            if (cellBg != VtScreenBuffer.DefaultBg)
            {
                if (bgStart < 0)
                {
                    bgStart = c;
                    bgColor = cellBg;
                }
                else if (cellBg != bgColor)
                {
                    target.BgSpans.Add((PaddingPx + bgStart * _cellWidth, (c - bgStart) * _cellWidth + 0.5, GetBrush(bgColor)));
                    bgStart = c;
                    bgColor = cellBg;
                }
            }
            else if (bgStart >= 0)
            {
                target.BgSpans.Add((PaddingPx + bgStart * _cellWidth, (c - bgStart) * _cellWidth + 0.5, GetBrush(bgColor)));
                bgStart = -1;
            }
        }
        if (bgStart >= 0)
        {
            target.BgSpans.Add((PaddingPx + bgStart * _cellWidth, (lenLimit - bgStart) * _cellWidth + 0.5, GetBrush(bgColor)));
        }

        // 2. Build ultra-fast GlyphRuns for ASCII runs (0.002ms/run) and FormattedText only for CJK / fallback glyphs
        var runSb = new StringBuilder(lenLimit);
        var runStartCol = 0;
        var curFg = VtScreenBuffer.DefaultFg;
        var curBold = false;
        var curAllFastGlyphs = true;
        var spaceStreak = 0;

        void FlushRun()
        {
            if (runSb.Length == 0) return;
            var len = runSb.Length;
            while (len > 0 && runSb[len - 1] == ' ') len--;
            if (len > 0)
            {
                var text = runSb.ToString(0, len);
                var brush = GetBrush(curFg);
                var gtf = curBold ? BoldGlyphTypeface : NormalGlyphTypeface;
                var asciiMap = curBold ? BoldAsciiGlyphs : NormalAsciiGlyphs;
                var x = PaddingPx + runStartCol * _cellWidth;

                if (curAllFastGlyphs && gtf is not null)
                {
                    var infos = new GlyphInfo[len];
                    var canUseFast = true;
                    for (var i = 0; i < len; i++)
                    {
                        var ch = text[i];
                        ushort gid = ch < 128 ? asciiMap[ch] : (ushort)0;
                        if (gid == 0 && !gtf.CharacterToGlyphMap.TryGetGlyph(ch, out gid))
                        {
                            canUseFast = false;
                            break;
                        }
                        infos[i] = new GlyphInfo(gid, i, _cellWidth);
                    }

                    if (canUseFast)
                    {
                        var gr = new GlyphRun(gtf, FontSizePx, text.AsMemory(), infos, new Point(x, _baselineY));
                        target.FastGlyphRuns.Add((brush, gr));
                        runSb.Clear();
                        spaceStreak = 0;
                        curAllFastGlyphs = true;
                        return;
                    }
                }

                var ft = new FormattedText(
                    text,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    curBold ? BoldTypeface : NormalTypeface,
                    FontSizePx,
                    brush);
                target.FallbackTextRuns.Add((x, ft));
            }
            runSb.Clear();
            spaceStreak = 0;
            curAllFastGlyphs = true;
        }

        for (var c = 0; c < lenLimit; c++)
        {
            var cell = cells[c];
            if (cell.IsWideContinuation) continue;

            var isWide = c + 1 < lenLimit && cells[c + 1].IsWideContinuation;
            var ch = cell.Ch == '\0' ? ' ' : cell.Ch;

            if (isWide)
            {
                FlushRun();
                if (ch != ' ')
                {
                    var ft = new FormattedText(
                        ch.ToString(),
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        cell.Bold ? BoldTypeface : NormalTypeface,
                        FontSizePx,
                        GetBrush(cell.Fg));
                    target.FallbackTextRuns.Add((PaddingPx + c * _cellWidth, ft));
                }
                continue;
            }

            if (ch == ' ')
            {
                if (runSb.Length == 0) continue;
                spaceStreak++;
                if (spaceStreak >= 4)
                {
                    FlushRun();
                    continue;
                }
                if (cell.Fg == curFg && cell.Bold == curBold)
                {
                    runSb.Append(' ');
                }
                else
                {
                    FlushRun();
                }
                continue;
            }

            spaceStreak = 0;
            var fastChar = ch < 127 || (ch >= '\u2500' && ch <= '\u257F'); // ASCII + Box Drawing
            if (runSb.Length == 0)
            {
                runStartCol = c;
                curFg = cell.Fg;
                curBold = cell.Bold;
                curAllFastGlyphs = fastChar;
                runSb.Append(ch);
            }
            else if (cell.Fg == curFg && cell.Bold == curBold)
            {
                if (!fastChar) curAllFastGlyphs = false;
                runSb.Append(ch);
            }
            else
            {
                FlushRun();
                runStartCol = c;
                curFg = cell.Fg;
                curBold = cell.Bold;
                curAllFastGlyphs = fastChar;
                runSb.Append(ch);
            }
        }
        FlushRun();
    }

    public void StopTimers()
    {
        _blinkTimer.Stop();
        _floodCoalesceTimer.Stop();
    }

    private void MeasureGlyphMetrics()
    {
        try
        {
            var sample = new FormattedText(
                "WWWWWWWWWW",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                NormalTypeface,
                FontSizePx,
                Brushes.White);

            if (sample.Width > 10)
            {
                _cellWidth = sample.Width / 10.0;
                _cellHeight = Math.Max(16.0, Math.Ceiling(sample.Height + 2.0));
                _baselineY = Math.Round(sample.Baseline + 1.0, 2);
            }
            else if (NormalGlyphTypeface is { } gtf && gtf.Metrics.DesignEmHeight > 0)
            {
                var scale = FontSizePx / gtf.Metrics.DesignEmHeight;
                var ascent = Math.Abs(gtf.Metrics.Ascent) * scale;
                var descent = Math.Abs(gtf.Metrics.Descent) * scale;
                var lineGap = Math.Max(0, gtf.Metrics.LineGap) * scale;
                _cellHeight = Math.Max(16.0, Math.Ceiling(ascent + descent + lineGap + 2.0));
                _baselineY = Math.Round(ascent + 1.0, 2);
            }
        }
        catch
        {
            _cellWidth = 8.0;
            _cellHeight = 18.0;
            _baselineY = 14.0;
        }
    }

    private void RecalculateGridDimensions(Size size)
    {
        if (size.Width < 120 || size.Height < 80) return;

        var usableW = Math.Max(80, size.Width - PaddingPx * 2);
        var usableH = Math.Max(60, size.Height - PaddingPx * 2);
        var cols = Math.Clamp((int)Math.Floor(usableW / _cellWidth), 20, 320);
        var rows = Math.Clamp((int)Math.Floor(usableH / _cellHeight), 6, 160);

        if (cols != Buffer.Cols || rows != Buffer.Rows)
        {
            Buffer.Resize(cols, rows);
            InvalidateVisual();
            TerminalGridResized?.Invoke((uint)cols, (uint)rows, (uint)usableW, (uint)usableH);
        }
    }

    public Task PasteClipboardAsync() => AllowClipboardPaste ? PasteFromClipboardAsync() : Task.CompletedTask;

    public void SendDirectBytes(byte[] bytes)
    {
        if (bytes is not { Length: > 0 }) return;
        _scrollOffsetFromBottom = 0;
        UserBytesEntered?.Invoke(bytes);
    }

    private async Task PasteFromClipboardAsync()
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return;
            var text = await clipboard.TryGetTextAsync();
            if (!string.IsNullOrEmpty(text))
            {
                var normalized = text.Replace("\r\n", "\r").Replace('\n', '\r');
                var payload = Buffer.BracketedPasteMode
                    ? $"\x1b[200~{normalized}\x1b[201~"
                    : normalized;
                EmitUtf8(payload);
            }
        }
        catch
        {
            // Ignore clipboard errors
        }
    }

    private void EmitUtf8(string s)
    {
        var raw = Encoding.UTF8.GetBytes(s);
        if (OutboundModifierInterceptor is { } interceptor)
        {
            raw = interceptor(raw);
        }
        if (raw.Length > 0)
        {
            UserBytesEntered?.Invoke(raw);
        }
    }

    private SolidColorBrush GetBrush(Color col)
    {
        if (!_brushCache.TryGetValue(col, out var brush))
        {
            brush = new SolidColorBrush(col);
            _brushCache[col] = brush;
        }
        return brush;
    }
}
