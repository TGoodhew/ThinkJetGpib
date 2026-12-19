using ThinkJetGpib.Printer;

namespace ThinkJetGpib.Bridge;

/// <summary>How the bridge turns shades of grey into dots (bridge.ini).</summary>
/// <param name="DotGain">How much darker dots print than their share of the grid: a printed area
/// covers 1 - (1 - c)^DotGain of the paper when a fraction c of its grid positions have a dot.
/// 1 means no gain; higher values print shading lighter.</param>
public sealed record HalftoneSettings(double DotGain = HalftoneSettings.DefaultDotGain)
{
    /// <summary>From the grey step wedge printed through Windows' dithering (issue #2, bench
    /// 2026-12-19): 15% of the grid printed about 24% dark, 50% about 64%.</summary>
    public const double DefaultDotGain = 1.5;

    public static readonly HalftoneSettings Default = new();
}

/// <summary>
/// The 256-entry palette Unidrv uses for the driver's 8-bit "Colour and grey" mode (TJ2225.gpd,
/// *PaletteProgrammable? FALSE): the 6 x 6 x 6 colour cube, index = 36 B + 6 G + R with levels
/// 0-5 times 51, except that index 0 is white and 7 is black (the cube's own black and white
/// swap places); 215 and above are unused. Measured by printing every grey and cube colour to a
/// file (issue #2, 2026-12-19).
/// </summary>
public static class Palette
{
    public static readonly byte[] R = new byte[256], G = new byte[256], B = new byte[256];
    /// <summary>Each entry's lightness, 0 black to 255 white (Rec. 601 weights).</summary>
    public static readonly byte[] Luma = new byte[256];

    static Palette()
    {
        for (int i = 0; i < 256; i++)
        {
            (int r, int g, int b) = i switch
            {
                0 => (255, 255, 255),
                7 => (0, 0, 0),
                >= 215 => (255, 255, 255),
                _ => (i % 6 * 51, i / 6 % 6 * 51, i / 36 * 51),
            };
            R[i] = (byte)r; G[i] = (byte)g; B[i] = (byte)b;
            Luma[i] = Lightness(r, g, b);
        }
    }

    public static bool IsWhite(byte index) => index == 0 || index >= 215;

    /// <summary>The palette index of a colour on the cube (each channel a multiple of 51).</summary>
    public static byte Index(int r, int g, int b)
    {
        if (r == 255 && g == 255 && b == 255) return 0;
        if (r == 0 && g == 0 && b == 0) return 7;
        return (byte)(b / 51 * 36 + g / 51 * 6 + r / 51);
    }

    public static byte Lightness(int r, int g, int b) => (byte)Math.Clamp((int)Math.Round(0.299 * r + 0.587 * g + 0.114 * b), 0, 255);
}

/// <summary>Graphics sent at 8 bits per pixel: palette indexes on the driver's 1/192 in grid.</summary>
public sealed class GreyPlane
{
    public const int Width = ThinkJet.HighDensityDots;
    /// <summary>Rows beyond this (about 42 in) are ignored, so a bad job cannot exhaust memory.</summary>
    public const int MaxRows = 8192;

    private readonly List<byte[]?> _rows = new();

    public int Height => _rows.Count;
    public bool IsEmpty { get; private set; } = true;

    public byte[]? Row(int y) => y >= 0 && y < _rows.Count ? _rows[y] : null;

    /// <summary>Places one row of palette indexes at driver row <paramref name="y"/>, starting
    /// <paramref name="x"/> dots from the left. White leaves what is already there.</summary>
    public void AddRow(int y, int x, ReadOnlySpan<byte> data)
    {
        if (y < 0 || y >= MaxRows || x < 0 || x >= Width) return;
        int n = Math.Min(data.Length, Width - x);
        while (n > 0 && Palette.IsWhite(data[n - 1])) n--;
        if (n == 0) return;
        while (_rows.Count <= y) _rows.Add(null);
        byte[] row = _rows[y] ??= new byte[Width];
        for (int i = 0; i < n; i++)
            if (!Palette.IsWhite(data[i])) row[x + i] = data[i];
        IsEmpty = false;
    }
}

/// <summary>
/// Turns a page of 8-bit graphics (<see cref="GreyPlane"/>) into the printer's dots, on its
/// 192 x 96 dpi grid (issue #2). Windows has already reduced every colour to the
/// <see cref="Palette"/>, dithering the ones between its entries in a 4 x 4 pattern. The bridge:
///   1. finds thin features and prints them solid: anything inked narrower than about 8 dots
///      (text, rules, outlines), whatever its colour, on white; and on shaded areas, marks much
///      darker than their surroundings (text on a band). A 2-dot white margin is kept around the
///      latter so they stay readable. Thin white marks on dark areas (white text) stay white;
///   2. recovers every other area's grey from the mean of each 4 x 4 cell, undoing the
///      brightening curve Windows applies before dithering;
///   3. merges each pair of rows (the printer's rows are 1/96 in) and error-diffuses the grey
///      into dots, with a correction for dot gain (<see cref="HalftoneSettings.DotGain"/>).
/// </summary>
public static class Halftoner
{
    public const int Width = GreyPlane.Width;
    /// <summary>Half the size of the largest feature still counted as thin: 4 means up to 8 dots.</summary>
    private const int ThinRadius = 4;
    /// <summary>How much darker (or lighter) than its surroundings a mark on a shaded area must
    /// be, in lightness levels, to print solid. Above the 51-level step between palette entries,
    /// so Windows' dithering inside an area never counts.</summary>
    private const int Contrast = 110;
    /// <summary>The lightest grey a thin feature can be: lighter ones are left to the shading.
    /// Windows dithers the lightest shades into scattered single-channel tints (pale yellow,
    /// magenta and cyan dots), which would otherwise pass for specks of ink.</summary>
    private const int ThinMaxTone = 235;
    /// <summary>Shades lighter than this (20% grey) have their dither gaps closed before areas are found.</summary>
    private const int LightShade = 204;
    /// <summary>A background at least this light counts as near white (a 10% band is about 230-255
    /// in Windows' dither), and on it dots darker than <see cref="MarkOnNearWhite"/> that touch
    /// each other are a mark. Windows' tints of light shades are 225 and lighter, or, where two
    /// channels coincide, 210-219 but scattered.</summary>
    private const int NearWhite = 230, MarkOnNearWhite = 215;

    /// <summary>Windows' brightening curve before it dithers to the palette: the mean lightness of
    /// a patch of grey g, for g = 0, 8, 16 ... 248, 255 (measured, issue #2). Exact palette greys
    /// (51, 102, 153, 204) print as themselves and are left out.</summary>
    private static readonly byte[] Curve =
    {
        0, 9, 16, 41, 67, 87, 99, 111, 127, 132, 147, 153, 162, 169, 178, 183,
        191, 198, 201, 207, 213, 217, 226, 229, 230, 233, 240, 242, 249, 249, 252, 252, 255,
    };

    /// <summary>The grey g whose patch has mean lightness m.</summary>
    private static readonly byte[] Uncurve = BuildUncurve();

    /// <summary>The printer's dot rows for <paramref name="plane"/>: (row from the top of the page
    /// in 1/96 in, 160 bytes of dots, MSB leftmost). Rows without dots are left out.</summary>
    public static IEnumerable<(int Row, byte[] Bits)> Render(GreyPlane plane, HalftoneSettings? settings = null)
    {
        settings ??= HalftoneSettings.Default;
        int first = 0;
        while (first < plane.Height && plane.Row(first) is null) first++;
        if (first >= plane.Height) return Array.Empty<(int, byte[])>();
        // Start on an even row so row pairs match the printer's rows, with a margin for the filters.
        int top = Math.Max(0, first - 2 * ThinRadius) & ~1;
        int height = plane.Height - top;
        return new Page(plane, top, height, settings).Dots();
    }

    /// <summary>For diagnosis: what the halftoner decided for each dot of <paramref name="plane"/>,
    /// from its first row: forced black, forced white, the tone it shades, and the area tone.</summary>
    internal static (bool[] Black, bool[] White, byte[] Tone, byte[] Area) Inspect(GreyPlane plane)
    {
        var page = new Page(plane, 0, plane.Height, HalftoneSettings.Default);
        return (page.BlackDots, page.WhiteDots, page.ToneOf, page.AreaOf);
    }

    private sealed class Page
    {
        public bool[] BlackDots => _black;
        public bool[] WhiteDots => _white;
        public byte[] ToneOf => _tone;
        public byte[] AreaOf => _area;
        private readonly int _top, _h, _n;
        private readonly HalftoneSettings _settings;
        private readonly byte[] _idx, _luma;
        private readonly bool[] _black, _white;
        private readonly byte[] _tone;
        /// <summary>The cell means without the edge rule: what an area looks like from a little
        /// way off, for telling areas from thin features.</summary>
        private readonly byte[] _area;

        public Page(GreyPlane plane, int top, int height, HalftoneSettings settings)
        {
            _top = top; _h = height; _n = Width * height; _settings = settings;
            _idx = new byte[_n];
            for (int y = 0; y < height; y++)
                if (plane.Row(top + y) is byte[] row) Buffer.BlockCopy(row, 0, _idx, y * Width, Width);
            _luma = new byte[_n];
            for (int p = 0; p < _n; p++) _luma[p] = Palette.Luma[_idx[p]];

            (_, _area) = Tones(null);
            (_black, _white) = Features();
            (_tone, _) = Tones(_black);
        }

        /// <summary>Which dots print solid black, and which stay white, before any shading.</summary>
        private (bool[] Black, bool[] White) Features()
        {
            int N = _n;
            var ink = new byte[N];
            for (int p = 0; p < N; p++) ink[p] = Palette.IsWhite(_idx[p]) ? (byte)0 : (byte)1;

            // Inked areas, with Windows' dithering holes filled and stray dither dots dropped: a dot
            // is in if most of its 3 x 3 neighbourhood is inked, or if it is inked and touches another
            // inked dot (a line one dot wide, in any direction, to its ends). Light shades, whose
            // dither dots can touch, are kept out by ThinMaxTone and by counting as areas.
            byte[] count = BoxSum3(ink);
            var solid = new byte[N];
            for (int p = 0; p < N; p++)
                solid[p] = count[p] >= 5 || (ink[p] != 0 && count[p] >= 2) ? (byte)255 : (byte)0;

            // Areas at least 9 dots across both ways survive an opening; what doesn't is thin. In
            // shades lighter than 20% grey, gaps of up to 2 dots are closed first: Windows dithers
            // them into scattered clusters of tinted dots (each colour channel separately), and they
            // should count as one area. Darker shades are dithered densely enough without. Shades
            // lighter than ThinMaxTone (a 5% band) count as paper.
            int r = ThinRadius;
            // Only light dots (the tints) are joined, so text on a light band is never merged into
            // it. Whether a shade is light is judged by the lightest cell mean nearby: beside text
            // on a band, the cells take in the text and look darker than the band.
            var lightInk = new byte[N];
            for (int p = 0; p < N; p++) lightInk[p] = ink[p] != 0 && _luma[p] > LightShade ? (byte)1 : (byte)0;
            byte[] joined = Filter(Filter(lightInk, 1, 1, 1, 1, max: true), 1, 1, 1, 1, max: false);
            byte[] nearbyArea = Filter(Filter(_area, r, r, 0, 0, max: true), 0, 0, r, r, max: true);
            for (int p = 0; p < N; p++)
                joined[p] = (solid[p] != 0 || (joined[p] != 0 && nearbyArea[p] > LightShade)) && _area[p] <= ThinMaxTone ? (byte)255 : (byte)0;
            byte[] large = Filter(Filter(joined, r, r, r, r, max: false), r, r, r, r, max: true);
            byte[] nearLarge = Filter(large, r, r, r, r, max: true);
            // Lightness with small dark features filled in (closing) and small light ones removed (opening).
            byte[] closed = Filter(Filter(_luma, r, r, r, r, max: true), r, r, r, r, max: false);
            byte[] opened = Filter(Filter(_luma, r, r, r, r, max: false), r, r, r, r, max: true);

            // Dots on a near-white area darker than MarkOnNearWhite that touch another such dot. The
            // background is judged by its tone (the cell means, with small dark features filled in):
            // a mid grey dithered with white dots is not near white.
            byte[] closedTone = Filter(Filter(_area, r, r, r, r, max: true), r, r, r, r, max: false);
            var faint = new byte[N];
            for (int p = 0; p < N; p++)
                faint[p] = large[p] != 0 && closedTone[p] >= NearWhite && _luma[p] <= MarkOnNearWhite ? (byte)1 : (byte)0;
            byte[] faintCount = BoxSum3(faint);

            var black = new byte[N];
            var whiteMark = new byte[N];
            for (int p = 0; p < N; p++)
            {
                // A thin feature, unless it is light tints in a light tone beside a shaded area: the
                // edge of a band, too narrow between text and the band's end to count as an area itself.
                bool thin = solid[p] != 0 && large[p] == 0 && _area[p] <= ThinMaxTone && !(lightInk[p] != 0 && nearLarge[p] != 0 && _area[p] > LightShade);
                // On a shaded area, a mark much darker than its surroundings; on a near-white one
                // (a 10% band), any line of dots darker than 15% grey: Windows brightens grey text
                // into a dither of 153 and 204.
                bool darkMark = large[p] != 0 &&
                                (closed[p] - _luma[p] >= Contrast || (faint[p] != 0 && faintCount[p] >= 2));
                if (thin || darkMark) black[p] = 255;
                if (_luma[p] - opened[p] >= Contrast) whiteMark[p] = 255;
            }

            // Two dots of white space beside every thin feature: it keeps text on a band readable,
            // and without it the 4 x 4 cell means would put stray dots along the edges of text.
            // White marks on dark areas grow by a dot, since ink spreads into them.
            byte[] beside = Filter(Filter(black, 2, 2, 0, 0, max: true), 0, 0, 2, 2, max: true);
            byte[] whiteGrown = Filter(Filter(whiteMark, 1, 1, 0, 0, max: true), 0, 0, 1, 1, max: true);

            var blackOut = new bool[N];
            var whiteOut = new bool[N];
            for (int p = 0; p < N; p++)
            {
                blackOut[p] = black[p] != 0 && whiteMark[p] == 0;
                whiteOut[p] = !blackOut[p] && (beside[p] != 0 || whiteGrown[p] != 0);
            }
            return (blackOut, whiteOut);
        }

        /// <summary>The grey each dot stands for, from the mean of its 4 x 4 cell: Windows' palette
        /// dithering repeats every 4 dots both ways, and only mixes entries one step (51) apart in
        /// each channel. Tone: a cell that is all one entry, or that mixes entries further apart (the
        /// edge of a shape), is the dot's own colour. Area: the cell mean regardless, or the own
        /// colour where the cell is all one entry; it is what an area looks like from a little way
        /// off, for telling areas from thin features. Dots in <paramref name="skip"/> (thin features
        /// already printing solid) are left out of every cell, so the band beside a line of text
        /// keeps the band's own shade.</summary>
        private (byte[] Tone, byte[] Area) Tones(bool[]? skip)
        {
            var tone = new byte[_n];
            var area = new byte[_n];
            var mixed = new bool[_n];
            Array.Fill(mixed, true);
            var means = new byte[3][];
            byte[][] channels = { Palette.R, Palette.G, Palette.B };
            for (int c = 0; c < 3; c++)
            {
                var value = new byte[_n];
                for (int p = 0; p < _n; p++) value[p] = channels[c][_idx[p]];
                byte[] loSource = value, hiSource = value;
                if (skip is not null)
                {
                    loSource = (byte[])value.Clone();
                    hiSource = (byte[])value.Clone();
                    for (int p = 0; p < _n; p++)
                        if (skip[p]) { loSource[p] = 255; hiSource[p] = 0; }
                }
                byte[] lo = Filter(Filter(loSource, 1, 2, 0, 0, max: false), 0, 0, 1, 2, max: false);
                byte[] hi = Filter(Filter(hiSource, 1, 2, 0, 0, max: true), 0, 0, 1, 2, max: true);
                for (int p = 0; p < _n; p++)
                    if (hi[p] - lo[p] > 51) mixed[p] = false;
                means[c] = Mean(value, skip);
            }
            for (int p = 0; p < _n; p++)
            {
                byte i = _idx[p];
                // All one entry in every channel: the dot's own colour.
                bool flat = means[0][p] == Palette.R[i] && means[1][p] == Palette.G[i] && means[2][p] == Palette.B[i];
                area[p] = flat ? _luma[p] : Palette.Lightness(Uncurve[means[0][p]], Uncurve[means[1][p]], Uncurve[means[2][p]]);
                tone[p] = mixed[p] && !flat ? area[p] : _luma[p];
            }
            return (tone, area);
        }

        /// <summary>The mean of <paramref name="value"/> over each dot's 4 x 4 cell (x-1..x+2,
        /// y-1..y+2), leaving out dots in <paramref name="skip"/>; a cell with nothing left is the
        /// dot's own value.</summary>
        private byte[] Mean(byte[] value, bool[]? skip)
        {
            int W = Width, H = _h;
            var sumAcross = new int[_n];
            var countAcross = new byte[_n];
            for (int y = 0; y < H; y++)
            {
                int row = y * W;
                for (int x = 0; x < W; x++)
                {
                    int sum = 0, n = 0;
                    for (int dx = -1; dx <= 2; dx++)
                    {
                        int xx = x + dx;
                        if (xx < 0 || xx >= W || (skip is not null && skip[row + xx])) continue;
                        sum += value[row + xx]; n++;
                    }
                    sumAcross[row + x] = sum;
                    countAcross[row + x] = (byte)n;
                }
            }
            var mean = new byte[_n];
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int sum = 0, n = 0;
                    for (int dy = -1; dy <= 2; dy++)
                    {
                        int yy = y + dy;
                        if (yy < 0 || yy >= H) continue;
                        sum += sumAcross[yy * W + x]; n += countAcross[yy * W + x];
                    }
                    int p = y * W + x;
                    mean[p] = n == 0 ? value[p] : (byte)((sum + n / 2) / n);
                }
            return mean;
        }

        /// <summary>Merges each pair of rows into one printer row and error-diffuses the shading
        /// (Floyd-Steinberg, alternating direction).</summary>
        public IEnumerable<(int Row, byte[] Bits)> Dots()
        {
            int W = Width;
            float[] coverage = CoverageTable(_settings.DotGain);
            var current = new float[W + 2];
            var next = new float[W + 2];
            int rows = (_h + 1) / 2;
            for (int r = 0; r < rows; r++)
            {
                int y0 = 2 * r, y1 = 2 * r + 1;
                bool hasSecond = y1 < _h;
                var bits = new byte[W / 8];
                bool any = false;
                bool leftToRight = r % 2 == 0;
                int dir = leftToRight ? 1 : -1;
                for (int k = 0; k < W; k++)
                {
                    int x = leftToRight ? k : W - 1 - k;
                    int p0 = y0 * W + x, p1 = y1 * W + x;
                    bool on;
                    if (_black[p0] || (hasSecond && _black[p1])) on = true;
                    else if (_white[p0] || (hasSecond && _white[p1])) on = false;
                    else
                    {
                        // The two rows' mean, or the darker at the edge of a shape (so a shape
                        // that starts on the second row has a solid edge, not a speckled one).
                        int t0 = _tone[p0], t1 = hasSecond ? _tone[p1] : t0;
                        int t = Math.Abs(t0 - t1) > 51 ? Math.Min(t0, t1) : (t0 + t1 + 1) / 2;
                        float v = coverage[t] + current[x + 1];
                        on = v >= 0.5f;
                        float e = v - (on ? 1f : 0f);
                        current[x + 1 + dir] += e * (7f / 16);
                        next[x + 1 - dir] += e * (3f / 16);
                        next[x + 1] += e * (5f / 16);
                        next[x + 1 + dir] += e * (1f / 16);
                    }
                    if (on)
                    {
                        bits[x >> 3] |= (byte)(0x80 >> (x & 7));
                        any = true;
                    }
                }
                (current, next) = (next, current);
                Array.Clear(next);
                if (any) yield return ((_top / 2) + r, bits);
            }
        }

        private byte[] BoxSum3(byte[] src)
        {
            int W = Width, H = _h;
            var across = new byte[_n];
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int p = y * W + x;
                    across[p] = (byte)(src[p] + (x > 0 ? src[p - 1] : 0) + (x < W - 1 ? src[p + 1] : 0));
                }
            var sum = new byte[_n];
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int p = y * W + x;
                    sum[p] = (byte)(across[p] + (y > 0 ? across[p - W] : 0) + (y < H - 1 ? across[p + W] : 0));
                }
            return sum;
        }

        /// <summary>Minimum or maximum over the window x-left..x+right, y-up..y+down (clipped to the page).</summary>
        private byte[] Filter(byte[] src, int left, int right, int up, int down, bool max)
        {
            int W = Width, H = _h;
            byte[] dst = new byte[_n];
            if (left == 0 && right == 0 && up == 0 && down == 0) { Buffer.BlockCopy(src, 0, dst, 0, _n); return dst; }
            byte[] mid = src;
            if (left != 0 || right != 0)
            {
                mid = new byte[_n];
                for (int y = 0; y < H; y++)
                {
                    int row = y * W;
                    for (int x = 0; x < W; x++)
                    {
                        int a = Math.Max(0, x - left), b = Math.Min(W - 1, x + right);
                        byte v = src[row + a];
                        for (int xx = a + 1; xx <= b; xx++)
                        {
                            byte s = src[row + xx];
                            if (max ? s > v : s < v) v = s;
                        }
                        mid[row + x] = v;
                    }
                }
                if (up == 0 && down == 0) return mid;
            }
            for (int y = 0; y < H; y++)
            {
                int a = Math.Max(0, y - up), b = Math.Min(H - 1, y + down);
                for (int x = 0; x < W; x++)
                {
                    byte v = mid[a * W + x];
                    for (int yy = a + 1; yy <= b; yy++)
                    {
                        byte s = mid[yy * W + x];
                        if (max ? s > v : s < v) v = s;
                    }
                    dst[y * W + x] = v;
                }
            }
            return dst;
        }
    }

    /// <summary>The share of grid positions to fill for each grey, so the printed area looks that
    /// grey: darkness d = (255 - grey) / 255 needs 1 - (1 - d)^(1 / gain).</summary>
    internal static float[] CoverageTable(double dotGain)
    {
        var table = new float[256];
        for (int t = 0; t < 256; t++)
        {
            double d = (255 - t) / 255.0;
            table[t] = (float)(1 - Math.Pow(1 - d, 1 / dotGain));
        }
        table[255] = 0;
        return table;
    }

    private static byte[] BuildUncurve()
    {
        // Sample points of the curve, made non-decreasing.
        var g = new List<int>();
        var m = new List<int>();
        for (int i = 0; i < Curve.Length; i++)
        {
            g.Add(Math.Min(255, i * 8));
            m.Add(Math.Max(Curve[i], m.Count > 0 ? m[^1] : 0));
        }
        var table = new byte[256];
        for (int mean = 0; mean < 256; mean++)
        {
            int i = 1;
            while (i < m.Count - 1 && m[i] < mean) i++;
            int m0 = m[i - 1], m1 = m[i];
            double f = m1 == m0 ? 1 : Math.Clamp((mean - m0) / (double)(m1 - m0), 0, 1);
            table[mean] = (byte)Math.Round(g[i - 1] + f * (g[i] - g[i - 1]));
        }
        return table;
    }
}
