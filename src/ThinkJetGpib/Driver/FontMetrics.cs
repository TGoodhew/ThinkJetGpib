using System.Text;
using ThinkJetGpib.Printer;

namespace ThinkJetGpib.Driver;

/// <summary>
/// Builds the Unidrv font files for the printer's built-in fonts: one UFM (font metrics) per
/// pitch and one GTT (glyph translation table, Unicode to Roman-8) they all share. The layouts
/// are UNIFM_HDR, UNIDRVINFO, PRINTIFI32 and UNI_GLYPHSETDATA from the WDK's prntfont.h.
///
/// Units are the driver's, 1/192 in both ways (a printer dot row is two units). Windows sees each
/// font as 9 pt (a 12-row em) on a 16-row (1/6 in) line, so single-spaced text lands at the
/// printer's own 6 lines per inch.
/// </summary>
public static class FontMetrics
{
    public const int GlyphTableId = 100;

    // GDI line metrics, in printer rows times units per row: 12 rows above the baseline, 4 below.
    private const short Ascender = 12 * ThinkJet.UnitsPerRow;
    private const short Descender = 4 * ThinkJet.UnitsPerRow;
    private const short EmHeight = 12 * ThinkJet.UnitsPerRow;
    private const short CapHeight = 9 * ThinkJet.UnitsPerRow;
    private const short XHeight = 6 * ThinkJet.UnitsPerRow;

    private const uint FM_INFO_TECH_BITMAP = 0x2, FM_INFO_1BPP = 0x20, FM_INFO_INTEGER_WIDTH = 0x800,
        FM_INFO_CONSTANT_WIDTH = 0x1000, FM_INFO_NOT_CONTIGUOUS = 0x2000, FM_INFO_RIGHT_HANDED = 0x80000,
        FM_INFO_OPTICALLY_FIXED_PITCH = 0x400000;
    private const ushort FM_SEL_BOLD = 0x20, FM_SEL_REGULAR = 0x40, FM_NO_EMBEDDING = 0x2;
    private const ushort DF_NOITALIC = 0x1, DF_NO_DOUBLE_UNDERLINE = 0x10, DF_NO_STRIKETHRU = 0x20;
    private const byte FIXED_PITCH = 0x01, FF_MODERN = 0x30, ANSI_CHARSET = 0;
    private const byte MTYPE_DIRECT = 0x02;
    private const int CC_NOPRECNV = 0xFFFF;
    private const uint Version1 = 0x00010000;
    private const uint CodePage = 1252;
    private const int SizeofPrintIfi32 = 184;

    /// <summary>The UNIFM font metrics for one font.</summary>
    public static byte[] Ufm(ThinkJetFont font)
    {
        byte[] unidrvInfo = UnidrvInfo(font);
        byte[] ifi = IfiMetrics(font);

        const int loUnidrvInfo = 48; // UNIFM_HDR is 44 bytes; start the next part 8-aligned
        int loIfi = Align(loUnidrvInfo + unidrvInfo.Length, 8);
        int size = loIfi + ifi.Length;

        var w = new Writer();
        w.U32((uint)size);
        w.U32(Version1);
        w.U32(CodePage);
        w.I32(GlyphTableId);
        w.U32(loUnidrvInfo);
        w.U32((uint)loIfi);
        w.U32(0); // loExtTextMetric: none
        w.U32(0); // loWidthTable: none, fixed pitch uses fwdAveCharWidth
        w.U32(0); // loKernPair: none
        w.U32(0); w.U32(0);
        w.PadTo(loUnidrvInfo);
        w.Bytes(unidrvInfo);
        w.PadTo(loIfi);
        w.Bytes(ifi);
        return w.ToArray();
    }

    private static byte[] UnidrvInfo(ThinkJetFont font)
    {
        const int fixedSize = 48;
        byte[] select = font.SelectCommand;
        int size = Align(fixedSize + select.Length, 4);

        var w = new Writer();
        w.U32((uint)size);
        w.U32(0);   // flGenFlags: a resident, non-scalable font
        w.U16(0);   // wType
        w.U16(DF_NOITALIC | DF_NO_DOUBLE_UNDERLINE | DF_NO_STRIKETHRU);
        w.U16(ThinkJet.UnitsPerInch);   // font resolution, across and down
        w.U16(ThinkJet.UnitsPerInch);
        w.I16(0);   // sYAdjust
        w.I16(0);   // sYMoved
        w.U16(0);   // wPrivateData
        w.I16(0);   // sShift
        w.U32((uint)select.Length); w.U32(fixedSize); // SelectFont, right after this structure
        w.U32(0); w.U32(0);                           // UnSelectFont: none
        w.U16(0); w.U16(0); w.U16(0); w.U16(0);
        w.Bytes(select);
        w.PadTo(size);
        return w.ToArray();
    }

    private static byte[] IfiMetrics(ThinkJetFont font)
    {
        short width = (short)font.Width;
        var map = Roman8.Map;

        // Strings and the bold simulation follow the fixed structure.
        int dpFamily = SizeofPrintIfi32;
        byte[] family = Utf16z(font.Name);
        int dpStyle = dpFamily + family.Length;
        byte[] style = Utf16z("Regular");
        int dpFace = dpStyle + style.Length;
        int dpUnique = dpFace + family.Length;
        int dpFontSim = Align(dpUnique + family.Length, 4);
        const int fontSimSize = 12, fontDiffSize = 20;
        int size = dpFontSim + fontSimSize + fontDiffSize;

        var w = new Writer();
        w.U32((uint)size);
        w.U32(0);                       // cjIfiExtra
        w.I32(dpFamily); w.I32(dpStyle); w.I32(dpFace); w.I32(dpUnique);
        w.I32(dpFontSim);
        w.I32(0); w.I32(0); w.I32(0);   // lEmbedId, lItalicAngle, lCharBias
        w.I32(0);                       // dpCharSets
        w.U8(ANSI_CHARSET);
        w.U8((byte)(FIXED_PITCH | FF_MODERN));
        w.U16(400);
        w.U32(FM_INFO_TECH_BITMAP | FM_INFO_1BPP | FM_INFO_INTEGER_WIDTH | FM_INFO_CONSTANT_WIDTH |
              FM_INFO_NOT_CONTIGUOUS | FM_INFO_RIGHT_HANDED | FM_INFO_OPTICALLY_FIXED_PITCH);
        w.U16(FM_SEL_REGULAR);
        w.U16(FM_NO_EMBEDDING);
        w.I16(EmHeight);                // fwdUnitsPerEm
        w.I16(EmHeight);                // fwdLowestPPEm
        w.I16(Ascender); w.I16(Descender);              // Win
        w.I16(Ascender); w.I16(-Descender); w.I16(0);   // Mac ascender, descender, line gap
        w.I16(Ascender); w.I16(-Descender); w.I16(0);   // Typo
        w.I16(width);                   // fwdAveCharWidth
        w.I16(width);                   // fwdMaxCharInc
        w.I16(CapHeight);
        w.I16(XHeight);
        w.I16(width); w.I16(16); w.I16(0); w.I16(4);    // subscript size x/y, offset x/y
        w.I16(width); w.I16(16); w.I16(0); w.I16(8);    // superscript
        w.I16(2); w.I16(-4);            // underscore size, position
        w.I16(2); w.I16(8);             // strikeout size, position
        w.U8(0x20); w.U8(0xFE); w.U8((byte)'?'); w.U8(0x20);   // Win 3.1 first/last/default/break
        w.U16(map[0].Unicode); w.U16(map[^1].Unicode); w.U16('?'); w.U16(' ');
        w.I32(1); w.I32(0);             // ptlBaseline
        w.I32(ThinkJet.UnitsPerInch); w.I32(ThinkJet.UnitsPerInch);  // ptlAspect
        w.I32(0); w.I32(1);             // ptlCaret
        w.I32(0); w.I32(Ascender); w.I32(width); w.I32(-Descender); // rclFontBox
        w.Bytes(new byte[4]);           // achVendId
        w.U32(0);                       // cKerningPairs
        w.U32(0);                       // ulPanoseCulture
        // PANOSE: text family, any serif, medium weight, monospaced.
        w.Bytes(new byte[] { 2, 0, 6, 9, 0, 0, 0, 0, 0, 0 });
        w.PadTo(dpFamily);
        w.Bytes(family); w.Bytes(style); w.Bytes(family); w.Bytes(family);
        w.PadTo(dpFontSim);

        // FONTSIM: bold only. The printer's bold doesn't change the advance.
        w.I32(fontSimSize); w.I32(0); w.I32(0);
        w.U8(0); w.U8(0); w.U8(0);
        w.U8(8);                        // PANOSE weight: bold
        w.U16(700);
        w.U16(FM_SEL_BOLD);
        w.I16(width); w.I16(width);
        w.I32(0); w.I32(1);             // ptlCaret
        return w.ToArray();
    }

    /// <summary>The UNI_GLYPHSETDATA (GTT): every character in <see cref="Roman8.Map"/>, one
    /// Roman-8 byte each.</summary>
    public static byte[] GlyphTable()
    {
        var map = Roman8.Map;

        var runs = new List<(char Low, int Count)>();
        foreach (var (u, _) in map)
        {
            if (runs.Count > 0 && runs[^1].Low + runs[^1].Count == u)
                runs[^1] = (runs[^1].Low, runs[^1].Count + 1);
            else
                runs.Add((u, 1));
        }

        const int headerSize = 48, codePageInfoSize = 20;
        int loRuns = headerSize;
        int loCodePages = loRuns + 4 * runs.Count;
        int loMapTable = Align(loCodePages + codePageInfoSize, 4);
        int mapTableSize = 8 + 4 * map.Count;
        int size = loMapTable + mapTableSize;

        var w = new Writer();
        w.U32((uint)size);
        w.U32(Version1);
        w.U32(0);                       // dwFlags
        w.I32(CC_NOPRECNV);             // no predefined table: this one is complete
        w.U32((uint)map.Count);
        w.U32((uint)runs.Count);
        w.U32((uint)loRuns);
        w.U32(1);                       // one code page
        w.U32((uint)loCodePages);
        w.U32((uint)loMapTable);
        w.U32(0); w.U32(0);
        foreach (var (low, count) in runs) { w.U16(low); w.U16((ushort)count); }
        w.U32(CodePage);
        w.U32(0); w.U32(0);             // SelectSymbolSet: none needed
        w.U32(0); w.U32(0);             // UnSelectSymbolSet
        w.PadTo(loMapTable);
        w.U32((uint)mapTableSize);
        w.U32((uint)map.Count);
        foreach (var (_, code) in map)
        {
            w.U8(0);                    // code page index
            w.U8(MTYPE_DIRECT);
            w.U8(code); w.U8(0);
        }
        return w.ToArray();
    }

    /// <summary>File name of the driver's resource DLL (the GPD's *ResourceDLL).</summary>
    public const string DllName = "TJ2225.DLL";

    /// <summary>All resources for the driver's resource DLL: the GTT, one UFM per font, and the
    /// threshold halftone pattern.</summary>
    public static IReadOnlyList<(int Type, int Id, byte[] Data)> Resources()
    {
        var list = new List<(int, int, byte[])> { (ResourceDll.RC_GTT, GlyphTableId, GlyphTable()) };
        foreach (ThinkJetFont font in ThinkJet.Fonts) list.Add((ResourceDll.RC_UFM, font.ResourceId, Ufm(font)));
        list.Add((ResourceDll.RC_HTPATTERN, ThresholdPattern.ResourceId, ThresholdPattern.Build()));
        return list;
    }

    /// <summary>The driver's resource DLL, holding every font file.</summary>
    public static byte[] BuildResourceDll() => ResourceDll.Build(Resources());

    private static byte[] Utf16z(string s) => Encoding.Unicode.GetBytes(s + "\0");
    private static int Align(int n, int to) => (n + to - 1) / to * to;

    /// <summary>Little-endian writer for the fixed binary layouts.</summary>
    internal sealed class Writer
    {
        private readonly MemoryStream _s = new();
        public int Position => (int)_s.Position;
        public void U8(byte v) => _s.WriteByte(v);
        public void U16(ushort v) { U8((byte)v); U8((byte)(v >> 8)); }
        public void U16(char v) => U16((ushort)v);
        public void U16(int v) => U16((ushort)v);
        public void I16(short v) => U16((ushort)v);
        public void I16(int v) => U16((ushort)(short)v);
        public void U32(uint v) { U16((ushort)v); U16((ushort)(v >> 16)); }
        public void U32(int v) => U32((uint)v);
        public void I32(int v) => U32((uint)v);
        public void U64(ulong v) { U32((uint)v); U32((uint)(v >> 32)); }
        public void Bytes(ReadOnlySpan<byte> b) => _s.Write(b);
        public void PadTo(int offset)
        {
            if (offset < Position) throw new InvalidOperationException($"Layout overrun: at {Position}, wanted {offset}.");
            while (Position < offset) U8(0);
        }
        public byte[] ToArray() => _s.ToArray();
    }
}
