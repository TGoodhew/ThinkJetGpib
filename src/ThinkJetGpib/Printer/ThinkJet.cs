namespace ThinkJetGpib.Printer;

/// <summary>The four print pitches. The value is the n in the pitch command ESC &amp; k n S.</summary>
public enum Pitch
{
    Normal = 0,
    Expanded = 1,
    Compressed = 2,
    ExpandedCompressed = 3,
}

/// <summary>One of the printer's built-in fonts, as Windows sees it.</summary>
/// <param name="ResourceId">ID of its font metrics (UFM) in the driver's resource DLL.</param>
/// <param name="Width">Character advance in 1/192 in.</param>
public sealed record ThinkJetFont(int ResourceId, string Name, Pitch Pitch, int Width)
{
    /// <summary>The escape sequence that selects this pitch.</summary>
    public byte[] SelectCommand => ThinkJet.SelectPitch(Pitch);
}

/// <summary>
/// Facts about the HP 2225A, from its Reference Manual (02225-90007) and measured on the bench
/// (GPIB0::5, Oct 2026).
///
/// Across the line a dot is 1/96 in (1/192 in in high-density graphics) and a line holds 640 dots
/// (6.67 in). Down the page a dot row is 1/96 in. Text is printed in one 12-row pass of the head;
/// in that "text cell" capitals fill rows 1-9 and descenders rows 10-11, and the cell's row 0
/// lines up with the first graphics row sent after the text. Text column c starts at graphics dot
/// 8c. There is no command that moves the head across the line, so positions are reached with
/// spaces; a space advances exactly one character in every pitch.
/// </summary>
public static class ThinkJet
{
    /// <summary>The driver's page units, across and down: 1/192 in. Across, that is the high-density
    /// dot grid on which every pitch's width is whole. Down, it keeps Windows' pixels square; the
    /// bridge merges each pair of rows into one printer row.</summary>
    public const int UnitsPerInch = 192;
    /// <summary>A dot row on the printer: 1/96 in.</summary>
    public const int RowsPerInch = 96;
    /// <summary>Driver units per printer dot row.</summary>
    public const int UnitsPerRow = UnitsPerInch / RowsPerInch;

    /// <summary>Width of the print line in 1/192 in (6.67 in).</summary>
    public const int LineWidth = 1280;
    /// <summary>Dots in one high-density (192 dpi) graphics row.</summary>
    public const int HighDensityDots = 1280;

    /// <summary>Height of a line of text in dot rows (one pass of the head).</summary>
    public const int CellRows = 12;
    /// <summary>Rows of the text cell above the baseline (capitals sit in rows 1-9).</summary>
    public const int CellAscent = 10;
    /// <summary>Rows the paper moves for a line feed at the default 6 lines per inch.</summary>
    public const int LineFeedRows = 16;

    public static readonly ThinkJetFont[] Fonts =
    {
        new(1, "ThinkJet 12cpi", Pitch.Normal, 16),
        new(2, "ThinkJet 21.3cpi", Pitch.Compressed, 9),
        new(3, "ThinkJet 6cpi", Pitch.Expanded, 32),
        new(4, "ThinkJet 10.7cpi", Pitch.ExpandedCompressed, 18),
    };

    /// <summary>Character advance of a pitch in 1/192 in.</summary>
    public static int Width(Pitch pitch) => pitch switch
    {
        Pitch.Normal => 16,
        Pitch.Expanded => 32,
        Pitch.Compressed => 9,
        Pitch.ExpandedCompressed => 18,
        _ => throw new ArgumentOutOfRangeException(nameof(pitch)),
    };

    public const byte Esc = 0x1B;
    public const byte CR = 0x0D;
    public const byte LF = 0x0A;
    public const byte FF = 0x0C;
    /// <summary>Ctrl-N: bold on.</summary>
    public const byte BoldOn = 0x0E;
    /// <summary>Ctrl-O: bold off.</summary>
    public const byte BoldOff = 0x0F;

    public static byte[] SelectPitch(Pitch pitch) => Ascii($"\x1B&k{(int)pitch}S");
    public static readonly byte[] UnderlineOn = Ascii("\x1B&dD");
    public static readonly byte[] UnderlineOff = Ascii("\x1B&d@");
    public static readonly byte[] EndGraphics = Ascii("\x1B*rB");
    public static readonly byte[] HighDensity = Ascii("\x1B*r1280S");

    /// <summary>
    /// Resets the printer with data alone, after a job stopped at any byte. The NULs complete a dot
    /// row that was cut short (a full row is 160 bytes), which would otherwise swallow the command.
    /// ESC E then prints what is buffered, restores the defaults and feeds the page out (Reference
    /// Manual, "Resets").
    /// </summary>
    public static readonly byte[] ResetAfterPartialJob = [.. new byte[HighDensityDots / 8], Esc, (byte)'E'];

    /// <summary>ESC * b n W followed by the n bytes of one dot row; the paper then advances one row.</summary>
    public static byte[] DotRowHeader(int bytes) => Ascii($"\x1B*b{bytes}W");

    public static byte[] Ascii(string s) => System.Text.Encoding.ASCII.GetBytes(s);
}
