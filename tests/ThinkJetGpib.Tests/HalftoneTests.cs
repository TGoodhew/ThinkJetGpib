using System.Text;
using System.Text.RegularExpressions;
using ThinkJetGpib.Bridge;
using ThinkJetGpib.Driver;
using Xunit;

namespace ThinkJetGpib.Tests;

/// <summary>The bridge's own halftoning of colour graphics (issue #2).</summary>
public class HalftonerTests
{
    private const int White = 0xFFFFFF, Black = 0, Navy = 0x1F4E79;

    private static int Grey(int g) => g << 16 | g << 8 | g;

    /// <summary>A page of 0xRRGGBB colours, drawn with <paramref name="draw"/>(x, y) on the driver's
    /// 1/192 in grid, halftoned to the printer's dots: dots[printer row][x].</summary>
    private static bool[][] Halftone(int width, int height, Func<int, int, int> draw, double dotGain = HalftoneSettings.DefaultDotGain)
    {
        var plane = new GreyPlane();
        for (int y = 0; y < height; y++)
        {
            var row = new byte[3 * width];
            for (int x = 0; x < width; x++)
            {
                int c = draw(x, y);
                (row[3 * x], row[3 * x + 1], row[3 * x + 2]) = ((byte)(c >> 16), (byte)(c >> 8), (byte)c);
            }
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

    /// <summary>Something like a line of text: 2-dot stems every 8 dots, 14 rows high, the first
    /// at x 40 and the last at 152, from row 24 to 37.</summary>
    private static bool Stem(int x, int y) => x is >= 40 and < 160 && y is >= 24 and < 38 && x % 8 < 2;

    [Fact]
    public void AWhitePageHasNoDots()
    {
        var plane = new GreyPlane();
        plane.AddRow(10, 0, Enumerable.Repeat((byte)255, 600).ToArray());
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

    [Theory]
    [InlineData(0xCCCCCC)] // 20% grey
    [InlineData(0x2E75B6)] // blue heading
    [InlineData(0x2E7D32)] // green PASS
    [InlineData(0xED7D31)] // orange
    public void ThinLinesPrintSolidWhateverTheirColour(int colour)
    {
        // A 2-dot horizontal rule, a 1-dot vertical line and a 1-dot diagonal.
        var dots = Halftone(200, 120, (x, y) =>
            (y is 20 or 21 && x is >= 10 and < 190) || (x == 100 && y is >= 40 and < 100) || (y >= 40 && y < 100 && x == y + 20)
                ? colour : White);
        Assert.Equal(1.0, Coverage(dots, 10, 190, 10, 11));
        for (int r = 21; r < 49; r++)
        {
            Assert.True(dots[r][100], $"vertical line, row {r}");
            Assert.True(dots[r][2 * r + 20] && dots[r][2 * r + 21], $"diagonal, row {r}");
        }
    }

    [Fact]
    public void ShadesCoverTheirShareOfThePaperAndEachStepIsDarker()
    {
        // The step wedge: 10% to 90% black. 80% and 90% used to print the same.
        double last = 0;
        for (int percent = 10; percent <= 90; percent += 10)
        {
            int g = (int)Math.Round(255 * (1 - percent / 100.0));
            double c = Coverage(Halftone(120, 80, (_, _) => Grey(g)), 10, 110, 5, 35);
            Assert.InRange(c, 1 - Math.Pow(g / 255.0, 1 / 1.5) - 0.03, 1 - Math.Pow(g / 255.0, 1 / 1.5) + 0.03);
            Assert.True(c > last + 0.04, $"{percent}%: {c:F3} after {last:F3}");
            last = c;
        }
    }

    [Fact]
    public void ASmoothRampHasNoGaps()
    {
        // From white at the left to black at the right over 1024 dots.
        var dots = Halftone(1024, 60, (x, _) => Grey(255 - x / 4));
        double last = 0;
        for (int x = 64; x < 1024; x += 64)
        {
            double c = Coverage(dots, x, x + 64, 4, 26);
            Assert.True(c > last, $"x {x}: {c:F3} after {last:F3}");
            last = c;
        }
    }

    [Fact]
    public void DotGainLightensShading()
    {
        Func<int, int, int> area = (_, _) => Grey(64);
        Assert.True(Coverage(Halftone(120, 60, area, 1.0), 10, 110, 5, 25) > Coverage(Halftone(120, 60, area, 2.5), 10, 110, 5, 25) + 0.15);
    }

    [Theory]
    [InlineData(0x000000, 0.95)]
    [InlineData(0x808080, 0.95)] // the table citations: grey text on a 5% band
    [InlineData(0x000000, 0.90)]
    [InlineData(0x000000, 0.75)]
    [InlineData(0x000000, 0.50)]
    public void TextOnABandPrintsSolidWithWhiteSpaceBesideIt(int colour, double band)
    {
        int shade = Grey((int)Math.Round(255 * band));
        var dots = Halftone(300, 80, (x, y) => Stem(x, y) ? colour : y is >= 16 and < 46 ? shade : White);
        for (int r = 12; r < 19; r++)
            for (int x = 40; x < 156; x++)
                if (x % 8 < 2) Assert.True(dots[r][x], $"stem, row {r}, x {x}");
                else if (x % 8 is 2 or 3 or 6 or 7) Assert.False(dots[r][x], $"margin, row {r}, x {x}");
        // The band keeps its own shade right up to the text, above it and beyond it.
        double expected = 1 - Math.Pow(band, 1 / 1.5);
        Assert.InRange(Coverage(dots, 180, 290, 8, 23), expected - 0.06, expected + 0.06);
        Assert.InRange(Coverage(dots, 40, 160, 8, 11), 0, expected + 0.12);
        Assert.Equal(0.0, Coverage(dots, 0, 300, 0, 8));
    }

    [Theory]
    [InlineData(Black)]
    [InlineData(Navy)]
    public void WhiteTextOnADarkBandStaysWhiteAndTheLettersDoNotFillIn(int band)
    {
        var dots = Halftone(300, 80, (x, y) => Stem(x, y) ? White : y is >= 16 and < 46 ? band : White);
        for (int r = 12; r < 19; r++)
            for (int x = 40; x < 156; x++)
                if (x % 8 < 2) Assert.False(dots[r][x], $"stem, row {r}, x {x}");
                else if (x % 8 is 2 or 3 or 6 or 7) Assert.True(dots[r][x], $"beside it, row {r}, x {x}");
    }

    [Fact]
    public void TheSoftEdgeOfALightShapeIsNotALine()
    {
        // A light disc fading into a mid grey over 6 dots, as in a photograph.
        var dots = Halftone(240, 240, (x, y) =>
        {
            double d = Math.Sqrt((x - 120) * (x - 120) + (y - 120) * (y - 120));
            return Grey((int)(130 + 110 * Math.Clamp((70 - d) / 6, 0, 1)));
        });
        for (int r = 10; r < 110; r++)
        {
            int run = 0;
            for (int x = 0; x < 240; x++)
            {
                run = dots[r][x] ? run + 1 : 0;
                Assert.True(run < 6, $"a line at row {r}, x {x}");
            }
        }
    }
}

public class ColourJobTests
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

    [Fact]
    public void ColourRowsAreHalftonedAndOneBitRowsAreNot()
    {
        // 40 rows of 64 black dots in colour mode, then a 1-bit row lower down.
        var parts = new List<object> { "\x1B*t24G", "\x1B*p0X\x1B*p100Y" };
        for (int i = 0; i < 40; i++) { parts.Add("\x1B*b192W"); parts.Add(new byte[192]); }
        parts.Add("\x1B*t1G\x1B*p400Y\x1B*b2W"); parts.Add(new byte[] { 0xF0, 0x0F });
        parts.Add("\x0C");
        LayoutPage page = Assert.Single(new LayoutParser(new MemoryStream(Job(parts.ToArray()))).Pages());

        Assert.Null(page.Grey);
        Assert.Equal(Enumerable.Range(50, 20).Append(200), page.Rows.Keys);
        Assert.All(Enumerable.Range(50, 20), r =>
        {
            Assert.All(page.Rows[r][..8], b => Assert.Equal(0xFF, b));
            Assert.All(page.Rows[r][8..], b => Assert.Equal(0, b));
        });
        Assert.Equal(new byte[] { 0xF0, 0x0F }, page.Rows[200][..2]);
    }

    [Fact]
    public void ColoursAreRedGreenBlue()
    {
        var plane = new GreyPlane();
        plane.AddRow(0, 0, new byte[] { 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0 });
        Assert.Equal(new byte[] { 76, 150, 29, 0, 255 }, plane.Row(0)![..5]);
    }

    [Fact]
    public void TheModeCarriesOverToLaterPages()
    {
        byte[] job = Job("\x1B*t24G", "\x1B*p0Y\x1B*b12W", new byte[12], "\x0C", "\x1B*p0Y\x1B*b12W", new byte[12], "\x0C");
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

    /// <summary>True colour, never 8 bits per pixel: Unidrv's 8-bit palette has white at index 0,
    /// and text drawn through a mask comes out as white on a block of its own colour. At 24 bits
    /// Unidrv needs *PaletteSize (issue #2).</summary>
    [Fact]
    public void ColourModeSendsTrueColourWithItsMarker()
    {
        string grey = Option("Grey");
        Assert.Matches(@"\*DevBPP:\s*24\b", grey);
        Assert.Matches(@"\*DrvBPP:\s*24\b", grey);
        Assert.Matches(@"\*Color\?:\s*TRUE", grey);
        Assert.Matches(@"\*PaletteSize:\s*1\b", grey);
        Assert.Contains("\"<1B>*t24G\"", grey);
        Assert.Contains("\"<1B>*t1G\"", Option("Mono"));
        Assert.DoesNotMatch(@"(?m)^\s*\*(Dev|Drv)BPP:\s*8\b", Gpd());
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
