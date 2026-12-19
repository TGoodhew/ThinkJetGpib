using ThinkJetGpib.Printer;

namespace ThinkJetGpib.Bridge;

/// <summary>One character the driver placed on the page.</summary>
/// <param name="X">Left edge, in 1/192 in from the start of the print line.</param>
/// <param name="Baseline">Printer dot row (1/96 in) of the baseline, from the top of the page.</param>
public readonly record struct PageChar(int X, int Baseline, Pitch Pitch, bool Bold, bool Underline, byte Code);

/// <summary>Everything on one page: characters, and graphics as high-density (192 dpi) dot rows.</summary>
public sealed class LayoutPage
{
    public const int RowBytes = ThinkJet.HighDensityDots / 8;

    public List<PageChar> Chars { get; } = new();
    public SortedDictionary<int, byte[]> Rows { get; } = new();
    /// <summary>Graphics sent at 8 bits per pixel, until <see cref="Complete"/> turns them into dots.</summary>
    public GreyPlane? Grey { get; private set; }
    public bool IsEmpty => Chars.Count == 0 && Rows.Count == 0 && (Grey is null || Grey.IsEmpty);

    /// <summary>Places a row of 8-bit graphics (palette indexes) at driver row <paramref name="y"/>
    /// (1/192 in), starting <paramref name="x"/> dots from the left.</summary>
    public void AddGreyRow(int y, int x, ReadOnlySpan<byte> indexes) => (Grey ??= new GreyPlane()).AddRow(y, x, indexes);

    /// <summary>Halftones any 8-bit graphics into <see cref="Rows"/>.</summary>
    public void Complete(HalftoneSettings? settings = null)
    {
        if (Grey is null) return;
        foreach (var (row, bits) in Halftoner.Render(Grey, settings)) AddRow(row, 0, bits);
        Grey = null;
    }

    /// <summary>ORs a row of graphics bits (MSB = leftmost) into dot row <paramref name="y"/>,
    /// starting <paramref name="x"/> dots (1/192 in) from the left.</summary>
    public void AddRow(int y, int x, ReadOnlySpan<byte> bits)
    {
        if (y < 0 || x < 0 || x >= ThinkJet.HighDensityDots) return;
        int last = bits.Length - 1;
        while (last >= 0 && bits[last] == 0) last--;
        if (last < 0) return;

        if (!Rows.TryGetValue(y, out byte[]? row)) Rows[y] = row = new byte[RowBytes];
        int shift = x % 8, start = x / 8;
        for (int i = 0; i <= last; i++)
        {
            int at = start + i;
            if (at >= RowBytes) break;
            row[at] |= (byte)(bits[i] >> shift);
            if (shift != 0 && at + 1 < RowBytes) row[at + 1] |= (byte)(bits[i] << (8 - shift));
        }
    }
}

/// <summary>
/// Reads a job from the ThinkJetGpib driver and returns it page by page. The driver (TJ2225.gpd)
/// speaks a small PCL-style language the bridge understands but the ThinkJet does not:
///   ESC*p#X  ESC*p#Y      absolute position in 1/192 in (for text, Y is the baseline)
///   ESC*b#W data          one 1/192 in graphics row at the current position, then Y moves down 1;
///                         each pair of rows is merged into one 1/96 in printer row
///   ESC*t#G               what the rows hold: 1 = one bit per dot (Windows has dithered them),
///                         8 = one palette index per dot, which <see cref="Halftoner"/> turns into dots
///   ESC&amp;k#S  ESC(s#B  ESC&amp;dD  ESC&amp;d@   pitch, bold, underline (the ThinkJet's own commands)
///   printable bytes       Roman-8 characters, each advancing X by its pitch
///   FF                    end of page
/// Anything else is skipped. <see cref="PageRenderer"/> then turns each page into commands the
/// printer can follow.
/// </summary>
public sealed class LayoutParser(Stream input, HalftoneSettings? halftone = null)
{
    /// <summary>The first bytes of every job the driver sends (its CmdStartDoc).</summary>
    public static readonly byte[] Signature = ThinkJet.Ascii("\x1B%-12345X@TJLAYOUT");

    private readonly ByteReader _in = new(input);
    private int _x, _y; // driver units, 1/192 in
    private Pitch _pitch = Pitch.Normal;
    private bool _bold, _underline;
    private int _lineFeedRows = ThinkJet.LineFeedRows;
    private int _bitsPerPixel = 1;

    public IEnumerable<LayoutPage> Pages()
    {
        var page = new LayoutPage();
        while (true)
        {
            int b = _in.ReadByte();
            if (b < 0) break;
            switch (b)
            {
                case ThinkJet.Esc: Escape(page); break;
                case ThinkJet.CR: _x = 0; break;
                case ThinkJet.LF: _y += _lineFeedRows * ThinkJet.UnitsPerRow; break;
                case 0x08: _x = Math.Max(0, _x - ThinkJet.Width(_pitch)); break;
                case ThinkJet.BoldOn: _bold = true; break;
                case ThinkJet.BoldOff: _bold = false; break;
                case ThinkJet.FF:
                    page.Complete(halftone);
                    yield return page;
                    page = new LayoutPage();
                    _x = _y = 0;
                    break;
                default:
                    if (b >= 0x20 && b != 0x7F && b is < 0x80 or > 0x9F)
                    {
                        page.Chars.Add(new PageChar(_x, BaselineRow(_y), _pitch, _bold, _underline, (byte)b));
                        _x += ThinkJet.Width(_pitch);
                    }
                    break;
            }
        }
        if (!page.IsEmpty)
        {
            page.Complete(halftone);
            yield return page;
        }
    }

    private void Escape(LayoutPage page)
    {
        int c = _in.ReadByte();
        if (c < 0) return;

        if (c == '%')
        {
            // Universal exit / the job signature: ESC % -12345 X, then an optional "@..." line.
            int t;
            do t = _in.ReadByte(); while (t >= 0 && !(t >= 'A' && t <= 'Z'));
            if (Peek() == '@')
                do t = _in.ReadByte(); while (t >= 0 && t != ThinkJet.LF);
            return;
        }

        if (c is < 0x21 or > 0x2F)
        {
            // Two-character escape sequence.
            switch (c)
            {
                case 'E': _pitch = Pitch.Normal; _bold = _underline = false; break;
                case '=': _y += _lineFeedRows * ThinkJet.UnitsPerRow / 2; break;
            }
            return;
        }

        // Parameterized: ESC c [group] value param [value param ...], lowercase params continue.
        int group = Peek() is >= 0x60 and <= 0x7E ? _in.ReadByte() : 0;
        while (true)
        {
            (bool hasSign, int value) = ReadValue();
            int p = _in.ReadByte();
            if (p < 0) return;
            bool more = p is >= 0x60 and <= 0x7E;
            int param = more ? p - 0x20 : p;
            if (param is < 0x40 or > 0x5E) return; // not a parameter character: give up on this sequence
            Command(page, (char)c, (char)group, (char)param, hasSign, value);
            if (!more) return;
        }
    }

    private void Command(LayoutPage page, char c, char group, char param, bool relative, int value)
    {
        switch (c, group, param)
        {
            case ('*', 'p', 'X'): _x = Math.Max(0, relative ? _x + value : value); break;
            case ('*', 'p', 'Y'): _y = relative ? _y + value : value; break;
            case ('*', 'b', 'W'):
                byte[] data = ReadExactly(value);
                if (_bitsPerPixel == 8) page.AddGreyRow(_y, _x, data);
                else page.AddRow(_y / ThinkJet.UnitsPerRow, _x, data);
                _y++;
                break;
            case ('*', 't', 'G'): _bitsPerPixel = value == 8 ? 8 : 1; break;
            case ('&', 'k', 'S'): if (value is >= 0 and <= 3) _pitch = (Pitch)value; break;
            case ('(', 's', 'B'): _bold = value != 0; break;
            case ('&', 'd', 'D'): _underline = true; break;
            case ('&', 'd', '@'): _underline = false; break;
            case ('&', 'l', 'D'): if (value > 0) _lineFeedRows = ThinkJet.RowsPerInch / value; break;
            default:
                if (param == 'W') ReadExactly(value); // some other command with a data block
                break;
        }
    }

    /// <summary>
    /// The printer row of a baseline at driver row <paramref name="y"/>. The glyph sits on the rows
    /// above y, so its last row is y-1; this puts the printed glyph's last row in the printer row
    /// holding y-1.
    /// </summary>
    private static int BaselineRow(int y) => (y + 1) / ThinkJet.UnitsPerRow;

    /// <summary>A PCL value field: optional sign, digits, optional fraction (dropped).</summary>
    private (bool HasSign, int Value) ReadValue()
    {
        bool hasSign = false, negative = false;
        long value = 0;
        int b = Peek();
        if (b is '+' or '-') { hasSign = true; negative = b == '-'; _in.ReadByte(); }
        while (Peek() is >= '0' and <= '9') value = Math.Min(value * 10 + (_in.ReadByte() - '0'), int.MaxValue);
        if (Peek() == '.')
        {
            _in.ReadByte();
            while (Peek() is >= '0' and <= '9') _in.ReadByte();
        }
        return (hasSign, (int)(negative ? -value : value));
    }

    private byte[] ReadExactly(int count) => _in.Read(count);

    private int Peek() => _in.Peek();

    /// <summary>Buffered byte reader with one byte of lookahead, for unseekable streams such as a socket.</summary>
    private sealed class ByteReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _pos, _len;

        public int ReadByte() => _pos < _len || Fill() ? _buffer[_pos++] : -1;

        public int Peek() => _pos < _len || Fill() ? _buffer[_pos] : -1;

        /// <summary>Up to <paramref name="count"/> bytes; fewer only at the end of the stream.</summary>
        public byte[] Read(int count)
        {
            if (count <= 0) return Array.Empty<byte>();
            byte[] data = new byte[count];
            int read = 0;
            while (read < count && (_pos < _len || Fill()))
            {
                int n = Math.Min(count - read, _len - _pos);
                Buffer.BlockCopy(_buffer, _pos, data, read, n);
                _pos += n;
                read += n;
            }
            return read == count ? data : data[..read];
        }

        private bool Fill()
        {
            _pos = 0;
            _len = stream.Read(_buffer, 0, _buffer.Length);
            return _len > 0;
        }
    }
}
