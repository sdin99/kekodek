using System.Text;
using Avalonia.Media;

namespace VDesk.Transports.Ssh;

public record struct VtCell(char Ch, Color Fg, Color Bg, bool Bold, bool IsWideContinuation = false)
{
    public static VtCell Blank(Color defaultFg, Color defaultBg) => new(' ', defaultFg, defaultBg, false);
}

/// <summary>
/// Heap-allocated terminal row carrying its own mutation version and Y-independent render cache.
/// Scrolling shifts VtRow references in O(rows) without invalidating pre-shaped GlyphRuns on unchanged lines.
/// </summary>
public sealed class VtRow : IDisposable
{
    public readonly VtCell[] Cells;
    public ulong Version;
    public IDisposable? RenderCache;

    public VtRow(int cols, VtCell blank, ulong version)
    {
        Cells = new VtCell[cols];
        Array.Fill(Cells, blank);
        Version = version;
    }

    public void Dispose()
    {
        RenderCache?.Dispose();
        RenderCache = null;
    }
}

/// <summary>
/// True 2D cell-grid VT100 / xterm-256color terminal screen state machine.
/// Supports interactive bash/zsh line editing, Tab completion, arrow history, SGR 16/256/TrueColor,
/// scroll regions (DECSTBM), scrollback history, DEC Special Graphics, Bracketed Paste, and Alternate Screen Buffer (?1049h/l).
/// </summary>
public sealed class VtScreenBuffer
{
    public static readonly Color DefaultFg = Color.Parse("#E5E9F0");
    public static readonly Color DefaultBg = Color.Parse("#0B0D12");

    private static readonly Color[] Ansi16 =
    [
        Color.Parse("#171B26"), // 0 Black
        Color.Parse("#F87171"), // 1 Red
        Color.Parse("#4ADE80"), // 2 Green
        Color.Parse("#FBBF24"), // 3 Yellow
        Color.Parse("#60A5FA"), // 4 Blue
        Color.Parse("#C084FC"), // 5 Magenta
        Color.Parse("#22D3EE"), // 6 Cyan
        Color.Parse("#E2E8F0"), // 7 White
        Color.Parse("#64748B"), // 8 Bright Black
        Color.Parse("#FCA5A5"), // 9 Bright Red
        Color.Parse("#86EFAC"), // 10 Bright Green
        Color.Parse("#FDE047"), // 11 Bright Yellow
        Color.Parse("#93C5FD"), // 12 Bright Blue
        Color.Parse("#D8B4FE"), // 13 Bright Magenta
        Color.Parse("#67E8F9"), // 14 Bright Cyan
        Color.Parse("#FFFFFF")  // 15 Bright White
    ];

    private enum State
    {
        Ground,
        Esc,
        Csi,
        Osc,
        OscEsc,
        Charset
    }

    private const int MaxScrollback = 1500;
    private readonly List<VtRow> _scrollback = new(256);

    private VtRow[] _primaryRows;
    private VtRow[] _altRows;
    private ulong _mutationSeq = 1;
    private bool _usingAltScreen;
    private bool _lineDrawingCharset;
    private bool _charsetG0Target = true;

    private int _savedPrimaryRow;
    private int _savedPrimaryCol;
    private int _savedCursorRow;
    private int _savedCursorCol;

    private int _scrollTop;
    private int _scrollBottom;

    // SGR Attributes
    private Color _curFg = DefaultFg;
    private Color _curBg = DefaultBg;
    private bool _curBold;
    private bool _curInverse;

    private State _state = State.Ground;
    private readonly StringBuilder _csiBuf = new(32);
    private bool _wrapPending;

    public int Cols { get; private set; }
    public int Rows { get; private set; }
    public int CursorRow { get; private set; }
    public int CursorCol { get; private set; }
    public bool CursorVisible { get; private set; } = true;
    public bool ApplicationCursorKeys { get; private set; }
    public bool BracketedPasteMode { get; private set; }
    public int ScrollbackCount => _usingAltScreen ? 0 : _scrollback.Count;

    public VtScreenBuffer(int cols = 120, int rows = 36)
    {
        Cols = Math.Clamp(cols, 20, 400);
        Rows = Math.Clamp(rows, 5, 200);
        _primaryRows = CreateBlankRows(Cols, Rows);
        _altRows = CreateBlankRows(Cols, Rows);
        _scrollTop = 0;
        _scrollBottom = Rows - 1;
    }

    private VtRow[] ActiveRows => _usingAltScreen ? _altRows : _primaryRows;

    public ulong GetRowVersion(int displayRow) =>
        (uint)displayRow < (uint)Rows ? ActiveRows[displayRow].Version : 0;

    public VtRow? GetVisibleRow(int displayRow, int scrollOffsetFromBottom)
    {
        if ((uint)displayRow >= (uint)Rows) return null;
        if (_usingAltScreen || scrollOffsetFromBottom <= 0)
        {
            return ActiveRows[displayRow];
        }

        var virtualRow = _scrollback.Count + displayRow - scrollOffsetFromBottom;
        if (virtualRow < 0) return null;
        if (virtualRow < _scrollback.Count) return _scrollback[virtualRow];

        var gridRow = virtualRow - _scrollback.Count;
        return (uint)gridRow < (uint)Rows ? _primaryRows[gridRow] : null;
    }

    public VtCell GetVisibleCell(int displayRow, int col, int scrollOffsetFromBottom)
    {
        if (col < 0 || col >= Cols) return VtCell.Blank(DefaultFg, DefaultBg);
        var row = GetVisibleRow(displayRow, scrollOffsetFromBottom);
        return row is not null && col < row.Cells.Length
            ? row.Cells[col]
            : VtCell.Blank(DefaultFg, DefaultBg);
    }

    public string DumpScreenText()
    {
        var sb = new StringBuilder(Cols * Rows);
        var rows = ActiveRows;
        for (var r = 0; r < Rows; r++)
        {
            var cells = rows[r].Cells;
            var lineEnd = -1;
            for (var c = Cols - 1; c >= 0; c--)
            {
                if (cells[c].Ch != ' ')
                {
                    lineEnd = c;
                    break;
                }
            }

            for (var c = 0; c <= lineEnd; c++)
            {
                if (!cells[c].IsWideContinuation)
                {
                    sb.Append(cells[c].Ch);
                }
            }

            if (r < Rows - 1) sb.Append('\n');
        }

        return sb.ToString().TrimEnd('\n');
    }

    public void Resize(int newCols, int newRows)
    {
        newCols = Math.Clamp(newCols, 20, 400);
        newRows = Math.Clamp(newRows, 5, 200);
        if (newCols == Cols && newRows == Rows) return;

        var nextPrimary = CopyRows(_primaryRows, Cols, Rows, newCols, newRows);
        var nextAlt = CopyRows(_altRows, Cols, Rows, newCols, newRows);
        DisposeRows(_primaryRows);
        DisposeRows(_altRows);
        _primaryRows = nextPrimary;
        _altRows = nextAlt;
        Cols = newCols;
        Rows = newRows;
        _scrollTop = 0;
        _scrollBottom = Rows - 1;
        CursorRow = Math.Clamp(CursorRow, 0, Rows - 1);
        CursorCol = Math.Clamp(CursorCol, 0, Cols - 1);
        _wrapPending = false;
    }

    public void Reset()
    {
        foreach (var sb in _scrollback) sb.Dispose();
        _scrollback.Clear();
        DisposeRows(_primaryRows);
        DisposeRows(_altRows);
        _primaryRows = CreateBlankRows(Cols, Rows);
        _altRows = CreateBlankRows(Cols, Rows);
        _usingAltScreen = false;
        _lineDrawingCharset = false;
        CursorRow = 0;
        CursorCol = 0;
        _scrollTop = 0;
        _scrollBottom = Rows - 1;
        ResetAttributes();
        CursorVisible = true;
        ApplicationCursorKeys = false;
        BracketedPasteMode = false;
        _state = State.Ground;
        _wrapPending = false;
    }

    public void Feed(ReadOnlySpan<char> chars)
    {
        foreach (var ch in chars)
        {
            ProcessChar(ch);
        }
    }

    private void ProcessChar(char ch)
    {
        switch (_state)
        {
            case State.Ground:
                if (ch == '\x1b') _state = State.Esc;
                else if (ch == '\r') { CursorCol = 0; _wrapPending = false; }
                else if (ch is '\n' or '\v' or '\f') LineFeed();
                else if (ch == '\b') { if (CursorCol > 0) CursorCol--; _wrapPending = false; }
                else if (ch == '\t')
                {
                    var nextStop = ((CursorCol / 8) + 1) * 8;
                    CursorCol = Math.Min(Cols - 1, nextStop);
                    _wrapPending = false;
                }
                else if (ch == '\x07') { /* Bell */ }
                else if (ch >= ' ') PutGraphicChar(ch);
                break;

            case State.Esc:
                if (ch == '[') { _csiBuf.Clear(); _state = State.Csi; }
                else if (ch == ']') _state = State.Osc;
                else if (ch is '(' or ')' or '*' or '+') { _charsetG0Target = ch == '('; _state = State.Charset; }
                else if (ch == '7') { _savedCursorRow = CursorRow; _savedCursorCol = CursorCol; _state = State.Ground; }
                else if (ch == '8') { CursorRow = Math.Clamp(_savedCursorRow, 0, Rows - 1); CursorCol = Math.Clamp(_savedCursorCol, 0, Cols - 1); _state = State.Ground; }
                else if (ch == 'M') { ReverseIndex(); _state = State.Ground; }
                else if (ch == 'D') { LineFeed(); _state = State.Ground; }
                else if (ch == 'E') { CursorCol = 0; LineFeed(); _state = State.Ground; }
                else if (ch == 'c') { Reset(); }
                else _state = State.Ground;
                break;

            case State.Charset:
                if (_charsetG0Target)
                {
                    _lineDrawingCharset = ch == '0';
                }
                _state = State.Ground;
                break;

            case State.Osc:
                if (ch == '\x07') _state = State.Ground;
                else if (ch == '\x1b') _state = State.OscEsc;
                break;

            case State.OscEsc:
                _state = ch == '\\' ? State.Ground : State.Osc;
                break;

            case State.Csi:
                if (ch >= 0x40 && ch <= 0x7E)
                {
                    DispatchCsi(ch, _csiBuf.ToString());
                    _state = State.Ground;
                }
                else if (_csiBuf.Length < 64)
                {
                    _csiBuf.Append(ch);
                }
                break;
        }
    }

    public static bool IsWideChar(char ch) =>
        (ch >= '\u1100' && ch <= '\u11FF') ||
        (ch >= '\u2E80' && ch <= '\u9FFF') ||
        (ch >= '\uAC00' && ch <= '\uD7AF') ||
        (ch >= '\uF900' && ch <= '\uFAFF') ||
        (ch >= '\uFE10' && ch <= '\uFE6F') ||
        (ch >= '\uFF01' && ch <= '\uFF60') ||
        (ch >= '\uFFE0' && ch <= '\uFFE6');

    private static char MapDecLineDrawing(char ch) => ch switch
    {
        'j' => '┘',
        'k' => '┐',
        'l' => '┌',
        'm' => '└',
        'n' => '┼',
        'q' => '─',
        't' => '├',
        'u' => '┤',
        'v' => '┴',
        'w' => '┬',
        'x' => '│',
        'a' => '▒',
        '`' => '◆',
        'f' => '°',
        'g' => '±',
        _ => ch
    };

    private void PutGraphicChar(char ch)
    {
        if (_lineDrawingCharset)
        {
            ch = MapDecLineDrawing(ch);
        }

        var wide = IsWideChar(ch);
        if (_wrapPending || (wide && CursorCol >= Cols - 1))
        {
            if (CursorCol == Cols - 1 && wide)
            {
                var curRow = ActiveRows[CursorRow];
                curRow.Cells[CursorCol] = CurrentBlankCell();
                curRow.Version = ++_mutationSeq;
            }
            CursorCol = 0;
            LineFeed();
            _wrapPending = false;
        }

        var fg = _curInverse ? _curBg : _curFg;
        var bg = _curInverse ? _curFg : _curBg;
        var row = ActiveRows[CursorRow];
        var cells = row.Cells;

        if (cells[CursorCol].IsWideContinuation && CursorCol > 0)
        {
            cells[CursorCol - 1] = CurrentBlankCell();
        }
        if (CursorCol + 1 < Cols && cells[CursorCol + 1].IsWideContinuation)
        {
            cells[CursorCol + 1] = CurrentBlankCell();
        }

        cells[CursorCol] = new VtCell(ch, fg, bg, _curBold, IsWideContinuation: false);
        row.Version = ++_mutationSeq;

        if (wide && CursorCol + 1 < Cols)
        {
            if (CursorCol + 2 < Cols && cells[CursorCol + 2].IsWideContinuation)
            {
                cells[CursorCol + 2] = CurrentBlankCell();
            }
            cells[CursorCol + 1] = new VtCell(' ', fg, bg, _curBold, IsWideContinuation: true);
            if (CursorCol + 1 >= Cols - 1)
            {
                _wrapPending = true;
            }
            else
            {
                CursorCol += 2;
            }
        }
        else if (CursorCol >= Cols - 1)
        {
            _wrapPending = true;
        }
        else
        {
            CursorCol++;
        }
    }

    private void LineFeed()
    {
        _wrapPending = false;
        if (CursorRow == _scrollBottom)
        {
            ScrollUp(_scrollTop, _scrollBottom, 1, recordScrollback: !_usingAltScreen && _scrollTop == 0);
        }
        else if (CursorRow < Rows - 1)
        {
            CursorRow++;
        }
    }

    private void ReverseIndex()
    {
        _wrapPending = false;
        if (CursorRow == _scrollTop)
        {
            ScrollDown(_scrollTop, _scrollBottom, 1);
        }
        else if (CursorRow > 0)
        {
            CursorRow--;
        }
    }

    private void DispatchCsi(char finalByte, string rawParams)
    {
        var isPrivate = rawParams.StartsWith('?');
        var clean = isPrivate ? rawParams[1..] : rawParams;

        Span<int> stackParts = stackalloc int[16];
        var partCount = 0;
        if (!string.IsNullOrEmpty(clean))
        {
            var span = clean.AsSpan();
            while (partCount < stackParts.Length)
            {
                var semi = span.IndexOf(';');
                var token = semi < 0 ? span : span[..semi];
                stackParts[partCount++] = int.TryParse(token, out var v) ? v : 0;
                if (semi < 0) break;
                span = span[(semi + 1)..];
            }
        }
        var parts = stackParts[..partCount];

        static int Param(ReadOnlySpan<int> p, int idx, int defVal) => idx < p.Length && p[idx] > 0 ? p[idx] : defVal;
        static int ParamZeroAllowed(ReadOnlySpan<int> p, int idx, int defVal) => idx < p.Length ? p[idx] : defVal;

        if (isPrivate)
        {
            var set = finalByte == 'h';
            if (finalByte is 'h' or 'l')
            {
                for (var i = 0; i < parts.Length; i++)
                {
                    var mode = parts[i];
                    switch (mode)
                    {
                        case 1:
                            ApplicationCursorKeys = set;
                            break;
                        case 25:
                            CursorVisible = set;
                            break;
                        case 47 or 1047 or 1049:
                            SwitchAltScreen(set, saveRestoreCursor: mode == 1049);
                            break;
                        case 2004:
                            BracketedPasteMode = set;
                            break;
                    }
                }
            }
            return;
        }

        _wrapPending = false;
        switch (finalByte)
        {
            case 'A':
                CursorRow = Math.Max(0, CursorRow - Param(parts, 0, 1));
                break;
            case 'B':
                CursorRow = Math.Min(Rows - 1, CursorRow + Param(parts, 0, 1));
                break;
            case 'C':
                CursorCol = Math.Min(Cols - 1, CursorCol + Param(parts, 0, 1));
                break;
            case 'D':
                CursorCol = Math.Max(0, CursorCol - Param(parts, 0, 1));
                break;
            case 'E':
                CursorCol = 0;
                CursorRow = Math.Min(Rows - 1, CursorRow + Param(parts, 0, 1));
                break;
            case 'F':
                CursorCol = 0;
                CursorRow = Math.Max(0, CursorRow - Param(parts, 0, 1));
                break;
            case 'G' or '`':
                CursorCol = Math.Clamp(Param(parts, 0, 1) - 1, 0, Cols - 1);
                break;
            case 'd':
                CursorRow = Math.Clamp(Param(parts, 0, 1) - 1, 0, Rows - 1);
                break;
            case 'H' or 'f':
                CursorRow = Math.Clamp(Param(parts, 0, 1) - 1, 0, Rows - 1);
                CursorCol = Math.Clamp(Param(parts, 1, 1) - 1, 0, Cols - 1);
                break;
            case 'J':
                EraseInDisplay(ParamZeroAllowed(parts, 0, 0));
                break;
            case 'K':
                EraseInLine(ParamZeroAllowed(parts, 0, 0));
                break;
            case 'L':
                ScrollDown(CursorRow, _scrollBottom, Param(parts, 0, 1));
                break;
            case 'M':
                ScrollUp(CursorRow, _scrollBottom, Param(parts, 0, 1), recordScrollback: false);
                break;
            case '@':
                InsertBlankChars(Param(parts, 0, 1));
                break;
            case 'P':
                DeleteChars(Param(parts, 0, 1));
                break;
            case 'X':
                EraseChars(Param(parts, 0, 1));
                break;
            case 'S':
                ScrollUp(_scrollTop, _scrollBottom, Param(parts, 0, 1), recordScrollback: false);
                break;
            case 'T':
                ScrollDown(_scrollTop, _scrollBottom, Param(parts, 0, 1));
                break;
            case 'r':
                var top = Math.Clamp(Param(parts, 0, 1) - 1, 0, Rows - 1);
                var bot = Math.Clamp(Param(parts, 1, Rows) - 1, 0, Rows - 1);
                if (top < bot)
                {
                    _scrollTop = top;
                    _scrollBottom = bot;
                    CursorRow = 0;
                    CursorCol = 0;
                }
                break;
            case 'm':
                if (parts.Length == 0)
                {
                    ResetAttributes();
                }
                else
                {
                    ApplySgr(parts);
                }
                break;
            case 's':
                _savedCursorRow = CursorRow;
                _savedCursorCol = CursorCol;
                break;
            case 'u':
                CursorRow = Math.Clamp(_savedCursorRow, 0, Rows - 1);
                CursorCol = Math.Clamp(_savedCursorCol, 0, Cols - 1);
                break;
        }
    }

    private void SwitchAltScreen(bool enable, bool saveRestoreCursor)
    {
        if (enable && !_usingAltScreen)
        {
            if (saveRestoreCursor)
            {
                _savedPrimaryRow = CursorRow;
                _savedPrimaryCol = CursorCol;
            }
            DisposeRows(_altRows);
            _altRows = CreateBlankRows(Cols, Rows);
            _usingAltScreen = true;
            CursorRow = 0;
            CursorCol = 0;
            _scrollTop = 0;
            _scrollBottom = Rows - 1;
        }
        else if (!enable && _usingAltScreen)
        {
            _usingAltScreen = false;
            _scrollTop = 0;
            _scrollBottom = Rows - 1;
            if (saveRestoreCursor)
            {
                CursorRow = Math.Clamp(_savedPrimaryRow, 0, Rows - 1);
                CursorCol = Math.Clamp(_savedPrimaryCol, 0, Cols - 1);
            }
        }
    }

    private void EraseInDisplay(int mode)
    {
        var rows = ActiveRows;
        var blank = CurrentBlankCell();
        switch (mode)
        {
            case 0:
                for (var c = CursorCol; c < Cols; c++) rows[CursorRow].Cells[c] = blank;
                rows[CursorRow].Version = ++_mutationSeq;
                for (var r = CursorRow + 1; r < Rows; r++) ClearRow(rows[r], blank);
                break;
            case 1:
                for (var r = 0; r < CursorRow; r++) ClearRow(rows[r], blank);
                for (var c = 0; c <= CursorCol; c++) rows[CursorRow].Cells[c] = blank;
                rows[CursorRow].Version = ++_mutationSeq;
                break;
            case 2 or 3:
                for (var r = 0; r < Rows; r++) ClearRow(rows[r], blank);
                if (mode == 3)
                {
                    foreach (var sb in _scrollback) sb.Dispose();
                    _scrollback.Clear();
                }
                break;
        }
    }

    private void EraseInLine(int mode)
    {
        var row = ActiveRows[CursorRow];
        var blank = CurrentBlankCell();
        switch (mode)
        {
            case 0:
                for (var c = CursorCol; c < Cols; c++) row.Cells[c] = blank;
                row.Version = ++_mutationSeq;
                break;
            case 1:
                for (var c = 0; c <= CursorCol; c++) row.Cells[c] = blank;
                row.Version = ++_mutationSeq;
                break;
            case 2:
                ClearRow(row, blank);
                break;
        }
    }

    private void InsertBlankChars(int count)
    {
        var row = ActiveRows[CursorRow];
        count = Math.Min(count, Cols - CursorCol);
        for (var c = Cols - 1; c >= CursorCol + count; c--)
        {
            row.Cells[c] = row.Cells[c - count];
        }
        var blank = CurrentBlankCell();
        for (var c = CursorCol; c < CursorCol + count; c++)
        {
            row.Cells[c] = blank;
        }
        row.Version = ++_mutationSeq;
    }

    private void DeleteChars(int count)
    {
        var row = ActiveRows[CursorRow];
        count = Math.Min(count, Cols - CursorCol);
        for (var c = CursorCol; c < Cols - count; c++)
        {
            row.Cells[c] = row.Cells[c + count];
        }
        var blank = CurrentBlankCell();
        for (var c = Cols - count; c < Cols; c++)
        {
            row.Cells[c] = blank;
        }
        row.Version = ++_mutationSeq;
    }

    private void EraseChars(int count)
    {
        var row = ActiveRows[CursorRow];
        var end = Math.Min(Cols, CursorCol + count);
        var blank = CurrentBlankCell();
        for (var c = CursorCol; c < end; c++)
        {
            row.Cells[c] = blank;
        }
        row.Version = ++_mutationSeq;
    }

    private void ScrollUp(int top, int bottom, int lines, bool recordScrollback)
    {
        var rows = ActiveRows;
        lines = Math.Clamp(lines, 1, bottom - top + 1);

        for (var i = 0; i < lines; i++)
        {
            var outgoing = rows[top + i];
            if (recordScrollback)
            {
                if (_scrollback.Count >= MaxScrollback)
                {
                    _scrollback[0].Dispose();
                    _scrollback.RemoveAt(0);
                }
                _scrollback.Add(outgoing);
            }
            else
            {
                outgoing.Dispose();
            }
        }

        // Shift row object references directly — Version & RenderCache stay 100% valid!
        for (var r = top; r <= bottom - lines; r++)
        {
            rows[r] = rows[r + lines];
        }

        var blank = CurrentBlankCell();
        for (var r = bottom - lines + 1; r <= bottom; r++)
        {
            rows[r] = new VtRow(Cols, blank, ++_mutationSeq);
        }
    }

    private void ScrollDown(int top, int bottom, int lines)
    {
        var rows = ActiveRows;
        lines = Math.Clamp(lines, 1, bottom - top + 1);

        for (var r = bottom - lines + 1; r <= bottom; r++)
        {
            rows[r].Dispose();
        }

        for (var r = bottom; r >= top + lines; r--)
        {
            rows[r] = rows[r - lines];
        }

        var blank = CurrentBlankCell();
        for (var r = top; r < top + lines; r++)
        {
            rows[r] = new VtRow(Cols, blank, ++_mutationSeq);
        }
    }

    private void ApplySgr(ReadOnlySpan<int> codes)
    {
        for (var i = 0; i < codes.Length; i++)
        {
            var code = codes[i];
            switch (code)
            {
                case 0:
                    ResetAttributes();
                    break;
                case 1:
                    _curBold = true;
                    break;
                case 22:
                    _curBold = false;
                    break;
                case 7:
                    _curInverse = true;
                    break;
                case 27:
                    _curInverse = false;
                    break;
                case >= 30 and <= 37:
                    _curFg = Ansi16[code - 30 + (_curBold ? 8 : 0)];
                    break;
                case 39:
                    _curFg = DefaultFg;
                    break;
                case >= 40 and <= 47:
                    _curBg = Ansi16[code - 40];
                    break;
                case 49:
                    _curBg = DefaultBg;
                    break;
                case >= 90 and <= 97:
                    _curFg = Ansi16[code - 90 + 8];
                    break;
                case >= 100 and <= 107:
                    _curBg = Ansi16[code - 100 + 8];
                    break;
                case 38 or 48:
                    var isFg = code == 38;
                    if (i + 2 < codes.Length && codes[i + 1] == 5)
                    {
                        var col256 = Decode256Color(codes[i + 2]);
                        if (isFg) _curFg = col256; else _curBg = col256;
                        i += 2;
                    }
                    else if (i + 4 < codes.Length && codes[i + 1] == 2)
                    {
                        var rgb = Color.FromRgb(
                            (byte)Math.Clamp(codes[i + 2], 0, 255),
                            (byte)Math.Clamp(codes[i + 3], 0, 255),
                            (byte)Math.Clamp(codes[i + 4], 0, 255));
                        if (isFg) _curFg = rgb; else _curBg = rgb;
                        i += 4;
                    }
                    break;
            }
        }
    }

    private static Color Decode256Color(int idx)
    {
        idx = Math.Clamp(idx, 0, 255);
        if (idx < 16) return Ansi16[idx];
        if (idx < 232)
        {
            var cube = idx - 16;
            byte Comp(int v) => v == 0 ? (byte)0 : (byte)(55 + v * 40);
            return Color.FromRgb(Comp(cube / 36), Comp((cube / 6) % 6), Comp(cube % 6));
        }
        var gray = (byte)(8 + (idx - 232) * 10);
        return Color.FromRgb(gray, gray, gray);
    }

    private void ResetAttributes()
    {
        _curFg = DefaultFg;
        _curBg = DefaultBg;
        _curBold = false;
        _curInverse = false;
    }

    private VtCell CurrentBlankCell()
    {
        var bg = _curInverse ? _curFg : _curBg;
        return new VtCell(' ', DefaultFg, bg, false);
    }

    private VtRow[] CreateBlankRows(int cols, int rows)
    {
        var arr = new VtRow[rows];
        var b = VtCell.Blank(DefaultFg, DefaultBg);
        for (var r = 0; r < rows; r++)
        {
            arr[r] = new VtRow(cols, b, ++_mutationSeq);
        }
        return arr;
    }

    private VtRow[] CopyRows(VtRow[] src, int oldCols, int oldRows, int newCols, int newRows)
    {
        var dst = CreateBlankRows(newCols, newRows);
        var copyR = Math.Min(oldRows, newRows);
        var copyC = Math.Min(oldCols, newCols);
        for (var r = 0; r < copyR; r++)
        {
            Array.Copy(src[r].Cells, 0, dst[r].Cells, 0, copyC);
            dst[r].Version = ++_mutationSeq;
        }
        return dst;
    }

    private void ClearRow(VtRow row, VtCell blank)
    {
        Array.Fill(row.Cells, blank);
        row.Version = ++_mutationSeq;
    }

    private static void DisposeRows(VtRow[] rows)
    {
        for (var i = 0; i < rows.Length; i++)
        {
            rows[i]?.Dispose();
        }
    }
}
