using System.Text;
using System.Text.RegularExpressions;
using ThinkJetGpib.Bridge;
using ThinkJetGpib.Driver;
using Xunit;

namespace ThinkJetGpib.Tests;

/// <summary>The bridge's own halftoning of 8-bit graphics (issue #2).</summary>
public class HalftonerTests
{
    private const byte White = 0, Black = 7;
    private static readonly byte Grey102 = Palette.Index(102, 102, 102), Grey153 = Palette.Index(153, 153, 153);
    private static readonly byte Grey204 = Palette.Index(204, 204, 204);

    /// <summary>A page of palette indexes, drawn with <paramref name="draw"/>(x, y) on the driver's
    /// 1/192 in grid, halftoned to the printer's dots: dots[printer row][x].</summary>
    private static bool[][] Halftone(int width, int height, Func<int, int, byte> draw, double dotGain = HalftoneSettings.DefaultDotGain)
    {
        var plane = new GreyPlane();
        for (int y = 0; y < height; y++)
        {
            var row = new byte[width];
            for (int x = 0; x < width; x++) row[x] = draw(x, y);
            plane.AddRow(y, 0, row);
        }
        var dots = new bool[(height + 1) / 2][];
        for (int r = 0; r < dots.Length; r++) dots[r] = new bool[width];
        foreach (var (row, bits) in Halftoner.Render(plane, new HalftoneSettings(dotGain)))
            for (int x = 0; x < width; x++)
                if (row < dots.Length && (bits[x >> 3] & (0x80 >> (x & 7))) != 0) dots[row][x] = true;
        return dots;
    }

    private static double Coverage(bool[][] dots, int x0, int x1, int r0, int r1)
    {
        int on = 0, n = 0;
        for (int r = r0; r < r1; r++)
            for (int x = x0; x < x1; x++) { n++; if (dots[r][x]) on++; }
        return (double)on / n;
    }

    /// <summary>Windows' 4 x 4 dither between two palette entries, the first on
    /// <paramref name="first"/> of every 16 dots.</summary>
    private static byte Dither(int x, int y, byte a, byte b, int first)
    {
        int[] bayer = { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };
        return bayer[(y % 4) * 4 + x % 4] < first ? a : b;
    }

    [Fact]
    public void PaletteMatchesWhatUnidrvSends()
    {
        Assert.Equal(255, Palette.Luma[White]);
        Assert.Equal(0, Palette.Luma[Black]);
        Assert.True(Palette.IsWhite(White));
        Assert.True(Palette.IsWhite(215));
        Assert.Equal(172, Grey204);  // 36*4 + 6*4 + 4
        Assert.Equal(204, Palette.R[Grey204]);
        Assert.Equal(255, Palette.Luma[Palette.Index(255, 255, 255)]);
        // Index = 36 B + 6 G + R.
        Assert.Equal((51, 0, 0), (Palette.R[1], Palette.G[1], Palette.B[1]));
        Assert.Equal((0, 0, 51), (Palette.R[36], Palette.G[36], Palette.B[36]));
    }

    [Fact]
    public void AWhitePageHasNoDots()
    {
        var plane = new GreyPlane();
        plane.AddRow(10, 0, new byte[200]);
        Assert.True(plane.IsEmpty);
        Assert.Empty(Halftoner.Render(plane));
    }

    [Fact]
    public void BlackAreasPrintSolidWithSharpEdges()
    {
        // A box from x 20 to 99 and driver row 11 (the second half of printer row 5) to 70.
        var dots = Halftone(140, 90, (x, y) => x is >= 20 and < 100 && y is >= 11 and < 71 ? Black : White);
        Assert.Equal(1.0, Coverage(dots, 20, 100, 5, 35));
        Assert.Equal(0.0, Coverage(dots, 0, 20, 0, 45));
        Assert.Equal(0.0, Coverage(dots, 100, 140, 0, 45));
        Assert.Equal(0.0, Coverage(dots, 0, 140, 0, 5));
    }

    [Fact]
    public void ThinLinesPrintSolidWhateverTheirShade()
    {
        // 20% grey lines, as Windows sends them: a 2-dot horizontal rule, a 1-dot vertical line
        // and a 1-dot diagonal, which Windows would otherwise dither into faint dots.
        var dots = Halftone(200, 120, (x, y) =>
            (y is 20 or 21 && x is >= 10 and < 190) || (x == 100 && y is >= 40 and < 100) || (y >= 40 && y < 100 && x == y + 20)
                ? Grey204 : White);
        Assert.Equal(1.0, Coverage(dots, 10, 190, 10, 11));
        for (int r = 21; r < 49; r++)
        {
            Assert.True(dots[r][100], $"vertical line, row {r}");
            Assert.True(dots[r][2 * r + 20] || dots[r][2 * r + 21], $"diagonal, row {r}");
        }
    }

    [Fact]
    public void ShadedAreasArePartlyCoveredAndDarkerShadesMoreSo()
    {
        // Two 120 x 60 dot areas Windows dithered: 50/50 grey 102 and 153 (mean 128, which Windows'
        // brightening curve gives a grey of 64), and 50/50 grey 153 and 204 (mean 178: grey 113).
        var dark = Halftone(120, 60, (x, y) => Dither(x, y, Grey102, Grey153, 8));
        var light = Halftone(120, 60, (x, y) => Dither(x, y, Grey153, Grey204, 8));
        double d = Coverage(dark, 10, 110, 5, 25), l = Coverage(light, 10, 110, 5, 25);
        Assert.InRange(d, 0.5, 0.7);   // 1 - (64/255)^(1/1.5) = 0.60
        Assert.InRange(l, 0.32, 0.52); // 1 - (113/255)^(1/1.5) = 0.42
    }

    [Fact]
    public void DotGainLightensShading()
    {
        Func<int, int, byte> area = (x, y) => Dither(x, y, Grey102, Grey153, 8);
        Assert.True(Coverage(Halftone(120, 60, area, 1.0), 10, 110, 5, 25) > Coverage(Halftone(120, 60, area, 2.5), 10, 110, 5, 25) + 0.15);
    }

    [Fact]
    public void TheLightestShadesDoNotTurnIntoSpecks()
    {
        // Grey 240 as Windows sends it: one dot in 16 tinted in each colour channel.
        byte[] tints = { Palette.Index(204, 255, 255), Palette.Index(255, 204, 255), Palette.Index(255, 255, 204) };
        var dots = Halftone(160, 80, (x, y) =>
        {
            int k = (y % 4) * 4 + x % 4;
            return k is 0 or 5 or 10 ? tints[k / 5] : White;
        });
        Assert.InRange(Coverage(dots, 10, 150, 5, 35), 0.0, 0.08);
    }

    [Fact]
    public void BlackTextOnAShadedBandPrintsSolidWithWhiteSpaceBesideIt()
    {
        // A mid-grey band with a 2-dot black stroke down it at x 100-101.
        var dots = Halftone(200, 80, (x, y) => x is 100 or 101 ? Black : Dither(x, y, Grey102, Grey153, 8));
        for (int r = 5; r < 35; r++)
        {
            Assert.True(dots[r][100] && dots[r][101], $"row {r}");
            Assert.False(dots[r][98] || dots[r][99] || dots[r][102] || dots[r][103], $"margin, row {r}");
        }
        Assert.InRange(Coverage(dots, 20, 80, 5, 35), 0.45, 0.75);
    }

    [Fact]
    public void ALightBandStaysShadedRightUpToTheTextOnIt()
    {
        // "Black" in 9 pt on a 10% band, as Unidrv sent it (from the halftone test page): the
        // band is a 4 x 4 tile of single-channel tints. Below the text are 10 rows of band, too
        // few to count as an area on their own; under the "c" they used to print as a black
        // checker (the 25% band below, from row 44, is part of the reason). Driver rows 16-32 are
        // the text, 34-42 the band below it.
        const int W = 120, H = 67;
        byte[] crop;
        using (var s = typeof(HalftonerTests).Assembly.GetManifestResourceStream("ThinkJetGpib.Tests.Data.text-on-10pc-band.bin")!)
        {
            crop = new byte[W * H];
            s.ReadExactly(crop);
        }
        var dots = Halftone(W, H, (x, y) => crop[y * W + x]);
        // The "B" stem is black, the band beside and below the text is lightly shaded.
        for (int r = 9; r < 16; r++) Assert.True(dots[r][14] && dots[r][15], $"stem, row {r}");
        Assert.InRange(Coverage(dots, 44, 60, 17, 21), 0.0, 0.2);
        Assert.InRange(Coverage(dots, 0, W, 17, 21), 0.0, 0.2);
    }

    [Fact]
    public void WhiteTextOnABlackAreaStaysWhite()
    {
        var dots = Halftone(160, 80, (x, y) => x is 80 or 81 ? White : Black);
        for (int r = 5; r < 35; r++) Assert.False(dots[r][80] || dots[r][81], $"row {r}");
        Assert.Equal(1.0, Coverage(dots, 10, 70, 5, 35));
    }
}

public class GreyJobTests
{
    private static byte[] Job(params object[] parts)
    {
        var s = new MemoryStream();
        foreach (object part in parts)
        {
            byte[] b = part as byte[] ?? Encoding.Latin1.GetBytes((string)part);
            s.Write(b);
        }
        return s.ToArray();
    }

    private static byte[] Row(int n, byte index) => Enumerable.Repeat(index, n).ToArray();

    [Fact]
    public void EightBitRowsAreHalftonedAndOneBitRowsAreNot()
    {
        // 40 black rows in 8-bit mode, then a 1-bit row lower down.
        var parts = new List<object> { "\x1B*t8G", "\x1B*p0X\x1B*p100Y" };
        for (int i = 0; i < 40; i++) { parts.Add("\x1B*b64W"); parts.Add(Row(64, 7)); }
        parts.Add("\x1B*t1G\x1B*p400Y\x1B*b2W"); parts.Add(new byte[] { 0xF0, 0x0F });
        parts.Add("\x0C");
        LayoutPage page = Assert.Single(new LayoutParser(new MemoryStream(Job(parts.ToArray()))).Pages());

        Assert.Null(page.Grey);
        Assert.Equal(Enumerable.Range(50, 20).Append(200), page.Rows.Keys);
        Assert.All(Enumerable.Range(50, 20), r => Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF }, page.Rows[r][..8]));
        Assert.Equal(new byte[] { 0xF0, 0x0F }, page.Rows[200][..2]);
    }

    [Fact]
    public void TheModeCarriesOverToLaterPages()
    {
        byte[] job = Job("\x1B*t8G", "\x1B*p0Y\x1B*b4W", Row(4, 7), "\x0C", "\x1B*p0Y\x1B*b4W", Row(4, 7), "\x0C");
        var pages = new LayoutParser(new MemoryStream(job)).Pages().ToList();
        Assert.Equal(2, pages.Count);
        Assert.All(pages, p => Assert.Equal(0xF0, p.Rows[0][0]));
    }

    [Fact]
    public void DotGainIsReadFromBridgeIni()
    {
        Assert.Equal(HalftoneSettings.DefaultDotGain, BridgeConfig.Parse(Array.Empty<string>()).Halftone.DotGain);
        Assert.Equal(2.25, BridgeConfig.Parse(new[] { "DotGain=2.25" }).DotGain);
        Assert.Throws<FormatException>(() => BridgeConfig.Parse(new[] { "DotGain=0.5" }));

        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".ini");
        try
        {
            new BridgeConfig { DotGain = 1.75 }.Save(path);
            Assert.Equal(1.75, BridgeConfig.Load(path).DotGain);
        }
        finally { File.Delete(path); }
    }
}

public class HalftoneDriverTests
{
    private static string Gpd()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string path = Path.Combine(dir.FullName, "driver", "TJ2225.gpd");
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException("driver/TJ2225.gpd not found above the test output folder.");
    }

    private static string Option(string name)
    {
        Match m = Regex.Match(Gpd(), @"\*Option:\s*" + name + @"\s*\{(?<body>(?:[^{}]|\{[^{}]*\})*)\}");
        Assert.True(m.Success, $"option {name} not found");
        return m.Groups["body"].Value;
    }

    /// <summary>The only 8-bit form Unidrv accepts (issue #2): with *Color?: FALSE, or at 24 bits,
    /// it refuses to create the device context.</summary>
    [Fact]
    public void ColourModeSendsPaletteIndexesWithItsMarker()
    {
        string grey = Option("Grey");
        Assert.Matches(@"\*DevBPP:\s*8", grey);
        Assert.Matches(@"\*DrvBPP:\s*8", grey);
        Assert.Matches(@"\*Color\?:\s*TRUE", grey);
        Assert.Matches(@"\*PaletteSize:\s*256", grey);
        Assert.Matches(@"\*PaletteProgrammable\?:\s*FALSE", grey);
        Assert.Contains("\"<1B>*t8G\"", grey);
        Assert.Contains("\"<1B>*t1G\"", Option("Mono"));
    }

    [Fact]
    public void SolidBlackOptionUsesThePatternInTheDll()
    {
        string option = Option("SolidBlack");
        Assert.Matches($@"\*rcHTPatternID:\s*{ThresholdPattern.ResourceId}\b", option);
        Assert.Matches($@"\*HTPatternSize:\s*PAIR\({ThresholdPattern.Size},\s*{ThresholdPattern.Size}\)", option);

        var pattern = Assert.Single(FontMetrics.Resources(), r => r.Type == ResourceDll.RC_HTPATTERN);
        Assert.Equal(ThresholdPattern.ResourceId, pattern.Id);
        Assert.Equal(ThresholdPattern.Size * ThresholdPattern.Size, pattern.Data.Length);
        // One threshold everywhere but one cell at 255: GDI scales a pattern so its largest cell is
        // 255, so a uniform pattern would print only pure black.
        Assert.Equal(255, pattern.Data.Max());
        Assert.Single(pattern.Data, b => b == 255);
        Assert.Equal(pattern.Data.Length - 1, pattern.Data.Count(b => b == ThresholdPattern.Level));
    }
}
