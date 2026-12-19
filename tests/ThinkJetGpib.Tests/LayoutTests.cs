using System.Text;
using ThinkJetGpib.Bridge;
using ThinkJetGpib.Printer;
using Xunit;

namespace ThinkJetGpib.Tests;

/// <summary>
/// A model of the HP 2225A built from the bench tests: where each character and graphics row
/// lands for a stream of ThinkJet commands. Text's 12-row cell starts at the current paper row;
/// a graphics row prints at the current paper row and advances the paper one row.
/// </summary>
internal sealed class ThinkJetModel
{
    public sealed class Page
    {
        public List<(int X, int Row, Pitch Pitch, bool Bold, bool Underline, byte Code)> Chars { get; } = new();
        public Dictionary<int, byte[]> Rows { get; } = new();
    }

    public List<Page> Pages { get; } = new() { new Page() };
    public int HighDensityRowBytes { get; private set; } = 80;

    public static ThinkJetModel Run(byte[] stream)
    {
        var m = new ThinkJetModel();
        m.Execute(stream);
        return m;
    }

    private void Execute(byte[] s)
    {
        int row = 0, x = 0;
        Pitch pitch = Pitch.Normal;
        bool bold = false, underline = false;
        int lf = 16;
        for (int i = 0; i < s.Length; i++)
        {
            byte b = s[i];
            switch (b)
            {
                case 0x0D: x = 0; break;
                case 0x0A: row += lf; break;
                case 0x0C: Pages.Add(new Page()); row = 0; x = 0; break;
                case 0x0E: bold = true; break;
                case 0x0F: bold = false; break;
                case 0x1B:
                    string seq = ReadEscape(s, ref i, out byte[]? data);
                    switch (seq)
                    {
                        case "&k0S": pitch = Pitch.Normal; break;
                        case "&k1S": pitch = Pitch.Expanded; break;
                        case "&k2S": pitch = Pitch.Compressed; break;
                        case "&k3S": pitch = Pitch.ExpandedCompressed; break;
                        case "&dD": underline = true; break;
                        case "&d@": underline = false; break;
                        case "&l6D": lf = 16; break;
                        case "&l8D": lf = 12; break;
                        case "*r1280S": HighDensityRowBytes = 160; break;
                        case "*r640S": HighDensityRowBytes = 80; break;
                        case "*rB": case "&k0G": break;
                        default:
                            if (seq.StartsWith("*b") && seq.EndsWith('W'))
                            {
                                if (data!.Length > 0) Pages[^1].Rows[row] = data;
                                row++;
                            }
                            else throw new InvalidOperationException($"Unexpected command ESC{seq}");
                            break;
                    }
                    break;
                default:
                    if (b < 0x20) throw new InvalidOperationException($"Unexpected control 0x{b:X2}");
                    if (b != ' ')
                        Pages[^1].Chars.Add((x, row, pitch, bold, underline, b));
                    else if (underline)
                        throw new InvalidOperationException("Positioning space sent while underlining");
                    x += ThinkJet.Width(pitch);
                    break;
            }
        }
        if (Pages[^1].Chars.Count == 0 && Pages[^1].Rows.Count == 0) Pages.RemoveAt(Pages.Count - 1);
    }

    private static string ReadEscape(byte[] s, ref int i, out byte[]? data)
    {
        var sb = new StringBuilder();
        data = null;
        int j = i + 1;
        sb.Append((char)s[j]);
        j++;
        while (j < s.Length && !(s[j] >= 'A' && s[j] <= 'Z' || s[j] == '@')) sb.Append((char)s[j++]);
        sb.Append((char)s[j]);
        string seq = sb.ToString();
        if (seq.StartsWith("*b") && seq.EndsWith('W'))
        {
            int n = int.Parse(seq[2..^1]);
            data = s[(j + 1)..(j + 1 + n)];
            j += n;
        }
        i = j;
        return seq;
    }
}

/// <summary>Builds jobs in the driver's language, as TJ2225.gpd makes Unidrv send them.</summary>
internal sealed class DriverJob
{
    private readonly MemoryStream _s = new();

    public DriverJob() => Raw("\x1B%-12345X@TJLAYOUT\r\n");

    public DriverJob Raw(string text) { _s.Write(Encoding.Latin1.GetBytes(text)); return this; }
    public DriverJob Bytes(byte[] b) { _s.Write(b); return this; }
    /// <summary>Moves to <paramref name="x"/> (1/192 in) and printer row <paramref name="row"/>
    /// (1/96 in, two driver units).</summary>
    public DriverJob MoveTo(int x, int row) => Raw($"\x1B*p{x}X\x1B*p{row * ThinkJet.UnitsPerRow}Y");
    public DriverJob Font(Pitch p) => Raw($"\x1B&k{(int)p}S");
    public DriverJob Text(string t) => Raw(t);
    /// <summary>One printer row of graphics: the same bits in both of its driver rows.</summary>
    public DriverJob Row(byte[] bits) => HalfRow(bits).HalfRow(bits);
    /// <summary>One driver row (1/192 in) of graphics.</summary>
    public DriverJob HalfRow(byte[] bits) => Raw($"\x1B*b{bits.Length}W").Bytes(bits);
    public DriverJob PageEnd() => Raw("\x0C");
    public byte[] ToArray() => _s.ToArray();
}

public class LayoutParserTests
{
    private static List<LayoutPage> Parse(byte[] job) => new LayoutParser(new MemoryStream(job)).Pages().ToList();

    [Fact]
    public void TextIsPlacedAtTheCursorAndAdvancesByPitch()
    {
        var job = new DriverJob().MoveTo(100, 50).Text("AB").Font(Pitch.Compressed).Text("c").PageEnd().ToArray();
        var page = Assert.Single(Parse(job));
        Assert.Equal(new[] { (100, 50, Pitch.Normal), (116, 50, Pitch.Normal), (132, 50, Pitch.Compressed) },
                     page.Chars.Select(c => (c.X, c.Baseline, c.Pitch)));
        Assert.Equal("ABc", Encoding.ASCII.GetString(page.Chars.Select(c => c.Code).ToArray()));
    }

    [Fact]
    public void BoldAndUnderlineFollowTheDriverCommands()
    {
        var job = new DriverJob().MoveTo(0, 20)
            .Raw("a\x1B(s1Bb\x1B&dDc\x1B(s0Bd\x1B&d@e").PageEnd().ToArray();
        var chars = Assert.Single(Parse(job)).Chars;
        Assert.Equal(new[] { false, true, true, false, false }, chars.Select(c => c.Bold));
        Assert.Equal(new[] { false, false, true, true, false }, chars.Select(c => c.Underline));
    }

    [Fact]
    public void GraphicsRowsLandOnSuccessiveRows()
    {
        var job = new DriverJob().MoveTo(0, 20).Raw("\x1B*rA")
            .Row(new byte[] { 0xFF }).Row(new byte[] { 0x00 }).Row(new byte[] { 0x81, 0x00 })
            .Raw("\x1B*rB").PageEnd().ToArray();
        var page = Assert.Single(Parse(job));
        Assert.Equal(new[] { 20, 22 }, page.Rows.Keys);
        Assert.Equal(0xFF, page.Rows[20][0]);
        Assert.Equal(0x81, page.Rows[22][0]);
    }

    [Fact]
    public void GraphicsRowAtAnUnalignedXIsShifted()
    {
        var job = new DriverJob().MoveTo(4, 0).Row(new byte[] { 0xFF }).PageEnd().ToArray();
        byte[] row = Assert.Single(Parse(job)).Rows[0];
        Assert.Equal(0x0F, row[0]);
        Assert.Equal(0xF0, row[1]);
    }

    [Fact]
    public void CombinedParametersAndUnknownCommandsAreHandled()
    {
        // ESC*p100x40Y sets both; ESC&l1O (unknown) is skipped; ESC(s10H is skipped.
        var job = new DriverJob().Raw("\x1B*p100x40Y\x1B&l1O\x1B(s10HZ").PageEnd().ToArray();
        var c = Assert.Single(Assert.Single(Parse(job)).Chars);
        Assert.Equal((100, 20, (byte)'Z'), (c.X, c.Baseline, c.Code));
    }

    [Fact]
    public void EachPairOfDriverRowsIsMergedIntoOnePrinterRow()
    {
        var job = new DriverJob().Raw("\x1B*p0x10Y")
            .HalfRow(new byte[] { 0xF0 }).HalfRow(new byte[] { 0x0F })   // rows 10, 11 -> printer row 5
            .HalfRow(new byte[] { 0x80 })                                // row 12 -> printer row 6
            .PageEnd().ToArray();
        var page = Assert.Single(Parse(job));
        Assert.Equal(new[] { 5, 6 }, page.Rows.Keys);
        Assert.Equal(0xFF, page.Rows[5][0]);
        Assert.Equal(0x80, page.Rows[6][0]);
    }

    [Theory]
    [InlineData(40, 20)]   // glyph's last driver row 39 is in printer row 19, the row above 20
    [InlineData(41, 21)]   // last driver row 40 is in printer row 20
    public void BaselinesMapToThePrinterRowBelowTheGlyph(int y, int row)
    {
        var job = new DriverJob().Raw($"\x1B*p0x{y}YZ").PageEnd().ToArray();
        Assert.Equal(row, Assert.Single(Assert.Single(Parse(job)).Chars).Baseline);
    }

    [Fact]
    public void FormFeedsSplitPagesAndAnUnterminatedLastPageIsKept()
    {
        var job = new DriverJob().MoveTo(0, 20).Text("1").PageEnd().MoveTo(0, 20).Text("2").ToArray();
        Assert.Equal(2, Parse(job).Count);
    }
}

public class PageRendererTests
{
    private static ThinkJetModel RenderAndRun(byte[] job, BridgeConfig? config = null)
    {
        var output = new MemoryStream();
        PrintJob.Open(new MemoryStream(job), config ?? new BridgeConfig(), out bool translated).CopyTo(output);
        Assert.True(translated);
        return ThinkJetModel.Run(output.ToArray());
    }

    private static byte[] Render(byte[] job)
    {
        var output = new MemoryStream();
        PrintJob.Open(new MemoryStream(job), new BridgeConfig(), out _).CopyTo(output);
        return output.ToArray();
    }

    [Fact]
    public void TextCellTopIsTenRowsAboveTheBaseline()
    {
        var model = RenderAndRun(new DriverJob().MoveTo(32, 42).Text("Hi").PageEnd().ToArray());
        var page = Assert.Single(model.Pages);
        Assert.Equal(new[] { (32, 32), (48, 32) }, page.Chars.Select(c => (c.X, c.Row)));
    }

    [Fact]
    public void LongMovesUseLineFeeds()
    {
        byte[] output = Render(new DriverJob().MoveTo(0, 10 + 16 * 5 + 3).Text("X").PageEnd().ToArray());
        string s = Encoding.Latin1.GetString(output);
        Assert.Equal(5, s.Count(ch => ch == '\n'));
        Assert.Equal(3, CountOf(s, "\x1B*b0W"));
    }

    [Theory]
    [InlineData(25, 1, 1)]   // one normal (16) + one compressed (9)
    [InlineData(32, 0, 0)]   // one expanded, or two normal
    [InlineData(120, -1, -1)]
    [InlineData(1001, -1, -1)]
    public void SpacingReachesTheExactPosition(int x, int normal, int compressed)
    {
        var model = RenderAndRun(new DriverJob().MoveTo(x, 10).Text("Q").PageEnd().ToArray());
        Assert.Equal(x, Assert.Single(Assert.Single(model.Pages).Chars).X);
        if (normal >= 0)
        {
            int[] counts = SpacingCounts(x);
            Assert.Equal(normal, counts[(int)Pitch.Normal]);
            Assert.Equal(compressed, counts[(int)Pitch.Compressed]);
        }
    }

    private static int[] SpacingCounts(int distance) => Spacing.Best(distance);

    [Fact]
    public void EveryDistanceFrom120HalfDotsIsExact()
    {
        for (int d = 120; d <= ThinkJet.LineWidth; d++)
        {
            Assert.True(Spacing.IsExact(d));
            Assert.Equal(d, Spacing.Moved(SpacingCounts(d)));
        }
    }

    [Fact]
    public void ShortUnreachableDistancesAreWithinTwoDots()
    {
        for (int d = 0; d < 120; d++)
        {
            Assert.InRange(Spacing.Moved(SpacingCounts(d)) - d, -4, 4);
        }
    }

    [Fact]
    public void TextPrintsBeforeTheGraphicsThatOverlapIt()
    {
        // Graphics rows 0-3 and a text cell starting at row 0: the text must be sent first, then
        // the rows (which then print over the cell from its top), with no ESC*rB in between.
        var job = new DriverJob().MoveTo(0, 0);
        for (int i = 0; i < 4; i++) job.Row(new byte[] { 0xF0 });
        byte[] output = Render(job.MoveTo(0, ThinkJet.CellAscent).Text("T").PageEnd().ToArray());
        string s = Encoding.Latin1.GetString(output);
        int text = s.IndexOf('T'), firstRow = s.IndexOf("\x1B*b1W", StringComparison.Ordinal);
        Assert.True(text < firstRow);
        Assert.DoesNotContain("\x1B*rB", s[text..firstRow]);

        var page = Assert.Single(ThinkJetModel.Run(output).Pages);
        Assert.Equal(0, Assert.Single(page.Chars).Row);
        Assert.Equal(new[] { 0, 1, 2, 3 }, page.Rows.Keys.OrderBy(k => k));
    }

    [Fact]
    public void GraphicsAreFlushedBeforeTextBelowThem()
    {
        var job = new DriverJob().MoveTo(0, 0);
        for (int i = 0; i < 12; i++) job.Row(new byte[] { 0xFF });
        byte[] output = Render(job.MoveTo(0, 12 + ThinkJet.CellAscent).Text("T").PageEnd().ToArray());
        string s = Encoding.Latin1.GetString(output);
        Assert.True(s.LastIndexOf("\x1B*rB", StringComparison.Ordinal) < s.IndexOf('T'));
        Assert.Equal(12, Assert.Single(Assert.Single(ThinkJetModel.Run(output).Pages).Chars).Row);
    }

    [Fact]
    public void UnderlineIsOffWhileSpacing()
    {
        // ThinkJetModel throws if a positioning space is sent while underlining.
        var job = new DriverJob().MoveTo(0, 10).Raw("\x1B&dDab").MoveTo(64, 10).Raw("cd\x1B&d@").PageEnd().ToArray();
        var chars = Assert.Single(RenderAndRun(job).Pages).Chars;
        Assert.All(chars, c => Assert.True(c.Underline));
        Assert.Equal(new[] { 0, 16, 64, 80 }, chars.Select(c => c.X));
    }

    [Fact]
    public void TextSlightlyOffThePitchGridPrintsWithoutReturningTheCarriage()
    {
        // An application spacing 12 cpi text 17 half-dots apart instead of 16.
        var job = new DriverJob();
        for (int i = 0; i < 3; i++) job.MoveTo(160 + 17 * i, 10).Text("x");
        byte[] output = Render(job.PageEnd().ToArray());
        Assert.Contains("xxx", Encoding.Latin1.GetString(output));
        Assert.Equal(new[] { 160, 176, 192 }, Assert.Single(ThinkJetModel.Run(output).Pages).Chars.Select(c => c.X));
    }

    [Fact]
    public void OverlappingTextOnALineIsOverstruck()
    {
        var job = new DriverJob().MoveTo(32, 10).Text("B").MoveTo(0, 10).Text("A").MoveTo(32, 10).Raw("\x1B(s1BB\x1B(s0B").PageEnd().ToArray();
        var chars = Assert.Single(RenderAndRun(job).Pages).Chars;
        Assert.Equal(new[] { (0, 'A', false), (32, 'B', false), (32, 'B', true) },
                     chars.Select(c => (c.X, (char)c.Code, c.Bold)).OrderBy(c => c.Item1).ThenBy(c => c.Item3));
    }

    [Fact]
    public void GraphicsPrintInHighDensityEvenWithTheOldLowDensitySetting()
    {
        // HighDensityGraphics=false was removed (issue #8); a bridge.ini that still has it loads.
        var config = BridgeConfig.Parse(new[] { "HighDensityGraphics=false" });
        var job = new DriverJob().MoveTo(0, 0).Row(new byte[] { 0b1100_0011, 0xFF }).PageEnd().ToArray();
        var model = RenderAndRun(job, config);
        Assert.Equal(160, model.HighDensityRowBytes);
        Assert.Equal(new byte[] { 0b1100_0011, 0xFF }, Assert.Single(model.Pages).Rows[0]);
    }

    [Fact]
    public void RandomPagesRoundTripThroughThePrinterModel()
    {
        var random = new Random(2225);
        for (int trial = 0; trial < 50; trial++)
        {
            var job = new DriverJob();
            var expectedChars = new List<(int X, int Row, Pitch Pitch, byte Code)>();
            var expectedRows = new Dictionary<int, byte[]>();
            int pages = random.Next(1, 3);
            for (int p = 0; p < pages; p++)
            {
                // Lines of text: runs of characters in one pitch, separated by gaps the bridge
                // has to space across (more than its snap distance).
                var baselines = new HashSet<int>();
                for (int line = 0; line < random.Next(0, 12); line++)
                {
                    int baseline = ThinkJet.CellAscent + random.Next(0, 1000);
                    if (!baselines.Add(baseline)) continue;
                    int x = 120 + random.Next(0, 200);
                    while (true)
                    {
                        Pitch pitch = (Pitch)random.Next(4);
                        int width = ThinkJet.Width(pitch);
                        int count = random.Next(1, 8);
                        if (x + count * width > ThinkJet.LineWidth) break;
                        byte[] codes = Enumerable.Range(0, count).Select(_ => (byte)random.Next('A', 'Z' + 1)).ToArray();
                        job.MoveTo(x, baseline).Font(pitch).Bytes(codes);
                        for (int k = 0; k < count; k++)
                            if (p == pages - 1) expectedChars.Add((x + k * width, baseline - ThinkJet.CellAscent, pitch, codes[k]));
                        x += count * width + random.Next(4, 300);
                    }
                }
                for (int i = 0; i < random.Next(0, 40); i++)
                {
                    int y = random.Next(0, 1008);
                    var bits = new byte[random.Next(1, 160)];
                    random.NextBytes(bits);
                    bits[^1] |= 1;
                    job.MoveTo(0, y).Row(bits);
                    if (p == pages - 1)
                    {
                        var full = expectedRows.TryGetValue(y, out var prev) ? prev : new byte[160];
                        for (int k = 0; k < bits.Length; k++) full[k] |= bits[k];
                        expectedRows[y] = full;
                    }
                }
                job.PageEnd();
            }

            var model = RenderAndRun(job.ToArray());
            var last = model.Pages[^1];
            Assert.Equal(expectedChars.OrderBy(c => c.Row).ThenBy(c => c.X).ThenBy(c => c.Code),
                         last.Chars.Select(c => (c.X, c.Row, c.Pitch, c.Code)).OrderBy(c => c.Row).ThenBy(c => c.X).ThenBy(c => c.Code));
            Assert.Equal(expectedRows.Keys.OrderBy(k => k), last.Rows.Keys.OrderBy(k => k));
            foreach (var (row, bits) in expectedRows)
            {
                byte[] got = last.Rows[row];
                Assert.Equal(bits.AsSpan(0, got.Length).ToArray(), got);
                Assert.All(bits.Skip(got.Length), b => Assert.Equal(0, b));
            }
        }
    }

    private static int CountOf(string s, string what)
    {
        int n = 0;
        for (int i = s.IndexOf(what, StringComparison.Ordinal); i >= 0; i = s.IndexOf(what, i + 1, StringComparison.Ordinal)) n++;
        return n;
    }
}

public class PrintJobTests
{
    [Fact]
    public void RawJobsPassThroughUnchanged()
    {
        byte[] raw = Encoding.Latin1.GetBytes("\x1B*rA\x1B*b1W\xFF\x1B*rB\x0C");
        var output = new MemoryStream();
        PrintJob.Open(new MemoryStream(raw), new BridgeConfig(), out bool translated).CopyTo(output);
        Assert.False(translated);
        Assert.Equal(raw, output.ToArray());
    }

    [Fact]
    public void ShortRawJobsPassThroughUnchanged()
    {
        byte[] raw = { 0x41, 0x0D, 0x0A };
        var output = new MemoryStream();
        PrintJob.Open(new MemoryStream(raw), new BridgeConfig(), out bool translated).CopyTo(output);
        Assert.False(translated);
        Assert.Equal(raw, output.ToArray());
    }

    [Fact]
    public void DriverJobsStartByResettingThePrinter()
    {
        var output = new MemoryStream();
        PrintJob.Open(new MemoryStream(new DriverJob().MoveTo(0, 10).Text("x").PageEnd().ToArray()), new BridgeConfig(), out bool translated).CopyTo(output);
        Assert.True(translated);
        string s = Encoding.Latin1.GetString(output.ToArray());
        Assert.StartsWith("\x1B&k0G\x1B&l6D\x1B*r1280S", s);
        Assert.EndsWith("\x0C", s);
    }

    [Fact]
    public void CaptureSavesTheJobAsReceived()
    {
        string dir = Path.Combine(Path.GetTempPath(), "tj-capture-" + Guid.NewGuid());
        try
        {
            byte[] job = new DriverJob().MoveTo(0, 10).Text("x").PageEnd().ToArray();
            using (Stream captured = PrintJob.Capture(new MemoryStream(job), dir))
            using (Stream translated = PrintJob.Open(captured, new BridgeConfig(), out _))
                translated.CopyTo(Stream.Null);
            Assert.Equal(job, File.ReadAllBytes(Assert.Single(Directory.GetFiles(dir))));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void AConnectionThatSendsNothingLeavesNoCapture()
    {
        string dir = Path.Combine(Path.GetTempPath(), "tj-capture-" + Guid.NewGuid());
        using (Stream captured = PrintJob.Capture(new MemoryStream(), dir))
            captured.CopyTo(Stream.Null);
        Assert.False(Directory.Exists(dir) && Directory.EnumerateFiles(dir).Any());
    }
}
