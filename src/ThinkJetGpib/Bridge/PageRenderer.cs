using ThinkJetGpib.Printer;

namespace ThinkJetGpib.Bridge;

/// <summary>
/// Turns pages from <see cref="LayoutParser"/> into commands the HP 2225A can follow. The printer
/// can only feed paper forward and has no command that moves the head across the line, so each
/// page is printed top to bottom:
///   - down the page: line feeds (16 rows) for long moves, empty graphics rows (ESC*b0W, one row
///     each) for the rest;
///   - across the line: from a carriage return, spaces in a mix of pitches (a space advances
///     exactly one character: 16, 32, 9 or 18 half-dots), to within half a dot;
///   - a line of text is printed at the row where its 12-row cell starts, before any graphics rows
///     that overlap it (graphics sent after text print over it, starting at the cell's top row).
/// One renderer is used per job, since it tracks the printer's mode settings from page to page.
/// </summary>
public sealed class PageRenderer(bool highDensity = true)
{
    /// <summary>A character this close (in half-dots) to the head's position is printed there.</summary>
    private const int SnapDistance = 3;

    private readonly MemoryStream _out = new();
    private Pitch _pitch = Pitch.Normal;
    private bool _bold, _underline;
    private int _paperRow;
    private bool _graphicsOpen;

    /// <summary>Puts the printer in a known state at the start of the job.</summary>
    public byte[] JobStart()
    {
        Emit(ThinkJet.Ascii("\x1B&k0G"));          // CR is just CR, LF just LF
        Emit(ThinkJet.Ascii("\x1B&l6D"));          // 6 lines per inch: LF = 16 rows
        Emit(highDensity ? ThinkJet.HighDensity : ThinkJet.LowDensity);
        Emit(ThinkJet.SelectPitch(Pitch.Normal));
        Emit(ThinkJet.UnderlineOff);
        Emit(ThinkJet.BoldOff);
        Emit(ThinkJet.CR);
        _pitch = Pitch.Normal;
        _bold = _underline = false;
        return Take();
    }

    /// <summary>The commands for one page, ending with a form feed.</summary>
    public byte[] Render(LayoutPage page)
    {
        _paperRow = 0;
        _graphicsOpen = false;

        var lines = page.Chars
            .Where(c => c.X >= 0 && c.X + ThinkJet.Width(c.Pitch) <= ThinkJet.LineWidth)
            .GroupBy(c => Math.Max(0, c.Baseline - ThinkJet.CellAscent))
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.X).ToList());

        var rows = new SortedSet<int>(lines.Keys);
        rows.UnionWith(page.Rows.Keys);

        foreach (int row in rows)
        {
            if (lines.TryGetValue(row, out var line))
            {
                MoveTo(row);
                EndGraphics();
                Text(line);
            }
            if (page.Rows.TryGetValue(row, out byte[]? bits))
            {
                MoveTo(row);
                GraphicsRow(bits);
            }
        }
        EndGraphics();
        if (_underline) Emit(ThinkJet.UnderlineOff);
        _underline = false;
        Emit(ThinkJet.FF);
        return Take();
    }

    /// <summary>Feeds the paper forward so <paramref name="row"/> is under the top of the head.</summary>
    private void MoveTo(int row)
    {
        int gap = row - _paperRow;
        if (gap <= 0) return;
        if (gap >= ThinkJet.LineFeedRows)
        {
            EndGraphics();
            for (int i = 0; i < gap / ThinkJet.LineFeedRows; i++) Emit(ThinkJet.LF);
            gap %= ThinkJet.LineFeedRows;
        }
        for (int i = 0; i < gap; i++) Emit(ThinkJet.DotRowHeader(0));
        if (gap > 0) _graphicsOpen = true;
        _paperRow = row;
    }

    private void GraphicsRow(byte[] bits)
    {
        ReadOnlySpan<byte> data = highDensity ? bits : ToLowDensity(bits);
        int length = data.Length;
        while (length > 0 && data[length - 1] == 0) length--;
        Emit(ThinkJet.DotRowHeader(length));
        Emit(data[..length]);
        _graphicsOpen = true;
        _paperRow++;
    }

    /// <summary>Prints buffered graphics rows, so text that follows lands below them.</summary>
    private void EndGraphics()
    {
        if (!_graphicsOpen) return;
        Emit(ThinkJet.EndGraphics);
        _graphicsOpen = false;
    }

    /// <summary>One line of text, all on the current paper row, sorted left to right.</summary>
    private void Text(List<PageChar> line)
    {
        Emit(ThinkJet.CR);
        int head = 0;
        foreach (PageChar c in line)
        {
            int gap = c.X - head;
            if (Math.Abs(gap) <= SnapDistance)
            {
                // Close enough: print it right here (applications place fixed-pitch text a
                // fraction of a dot off the printer's grid, and that should not cost a CR).
            }
            else if (gap < 0 || (!Spacing.IsExact(gap) && Spacing.IsExact(c.X)))
            {
                // Behind the head (the line is overstruck), or reachable exactly only from the
                // left margin: start again from there.
                Emit(ThinkJet.CR);
                head = 0;
            }
            if (c.X - head > SnapDistance)
            {
                if (_underline) { Emit(ThinkJet.UnderlineOff); _underline = false; }
                head += Space(c.X - head, c.Pitch);
            }
            SetPitch(c.Pitch);
            if (c.Bold != _bold) { Emit(c.Bold ? ThinkJet.BoldOn : ThinkJet.BoldOff); _bold = c.Bold; }
            if (c.Underline != _underline) { Emit(c.Underline ? ThinkJet.UnderlineOn : ThinkJet.UnderlineOff); _underline = c.Underline; }
            Emit(c.Code);
            head += ThinkJet.Width(c.Pitch);
        }
        Emit(ThinkJet.CR);
    }

    /// <summary>Moves the head right by about <paramref name="distance"/> half-dots with spaces,
    /// ending in <paramref name="next"/>'s pitch where that is free. Returns the distance moved.</summary>
    private int Space(int distance, Pitch next)
    {
        int[] counts = Spacing.Best(distance);
        // Spaces in the current pitch first and the next character's pitch last, to switch as
        // little as possible.
        var order = new List<Pitch> { _pitch };
        order.AddRange(Spacing.Pitches.Where(p => p != _pitch && p != next));
        if (next != _pitch) order.Add(next);

        int moved = 0;
        foreach (Pitch p in order)
        {
            int n = counts[(int)p];
            if (n == 0) continue;
            SetPitch(p);
            for (int i = 0; i < n; i++) Emit((byte)' ');
            moved += n * ThinkJet.Width(p);
        }
        return moved;
    }

    private void SetPitch(Pitch pitch)
    {
        if (pitch == _pitch) return;
        Emit(ThinkJet.SelectPitch(pitch));
        _pitch = pitch;
    }

    private static byte[] ToLowDensity(byte[] bits)
    {
        // Each pair of 192-dpi dots becomes one 96-dpi dot.
        var low = new byte[bits.Length / 2];
        for (int dot = 0; dot < ThinkJet.LowDensityDots; dot++)
        {
            int a = 2 * dot, b = a + 1;
            bool on = (bits[a / 8] & (0x80 >> (a % 8))) != 0 || (bits[b / 8] & (0x80 >> (b % 8))) != 0;
            if (on) low[dot / 8] |= (byte)(0x80 >> (dot % 8));
        }
        return low;
    }

    private void Emit(byte b) => _out.WriteByte(b);
    private void Emit(ReadOnlySpan<byte> bytes) => _out.Write(bytes);

    private byte[] Take()
    {
        byte[] bytes = _out.ToArray();
        _out.SetLength(0);
        return bytes;
    }
}

/// <summary>
/// The cheapest set of spaces for each distance across the line. A space advances 16 (normal),
/// 32 (expanded), 9 (compressed) or 18 (expanded-compressed) half-dots, so every distance from
/// 120 half-dots up can be reached exactly, and shorter ones to within a dot or two.
/// </summary>
internal static class Spacing
{
    public static readonly Pitch[] Pitches = { Pitch.Normal, Pitch.Expanded, Pitch.Compressed, Pitch.ExpandedCompressed };

    private const int Max = ThinkJet.LineWidth + 32;
    private static readonly int[][] Table = Build();

    /// <summary>Spaces per pitch (indexed by <see cref="Pitch"/>) to move about <paramref name="distance"/> half-dots.</summary>
    public static int[] Best(int distance) => Table[Math.Clamp(distance, 0, Max)];

    /// <summary>True if spaces can move exactly <paramref name="distance"/> half-dots.</summary>
    public static bool IsExact(int distance) => distance >= 0 && distance <= Max && Moved(Best(distance)) == distance;

    public static int Moved(int[] counts) => Pitches.Sum(p => counts[(int)p] * ThinkJet.Width(p));

    private static int[][] Build()
    {
        // Fewest spaces that sum exactly to each distance.
        var spaces = new int[Max + 1];
        var via = new int[Max + 1];
        Array.Fill(spaces, int.MaxValue);
        spaces[0] = 0;
        for (int d = 1; d <= Max; d++)
            foreach (Pitch p in Pitches)
            {
                int w = ThinkJet.Width(p);
                if (w <= d && spaces[d - w] != int.MaxValue && spaces[d - w] + 1 < spaces[d])
                {
                    spaces[d] = spaces[d - w] + 1;
                    via[d] = (int)p;
                }
            }

        var table = new int[Max + 1][];
        for (int d = 0; d <= Max; d++)
        {
            // Nearest reachable distance, preferring to fall short over overshooting.
            int reach = d;
            for (int off = 0; off <= Max; off++)
            {
                if (d - off >= 0 && spaces[d - off] != int.MaxValue) { reach = d - off; break; }
                if (d + off <= Max && spaces[d + off] != int.MaxValue) { reach = d + off; break; }
            }
            var counts = new int[4];
            for (int r = reach; r > 0; r -= ThinkJet.Width((Pitch)via[r])) counts[via[r]]++;
            table[d] = counts;
        }
        return table;
    }
}
