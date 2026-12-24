using ThinkJetGpib.Printer;

namespace ThinkJetGpib.Bridge;

/// <summary>How the bridge turns shades of grey into dots (bridge.ini).</summary>
/// <param name="DotGain">How much darker dots print than their share of the grid: a printed area
/// covers 1 - (1 - c)^DotGain of the paper when a fraction c of its grid positions have a dot.
/// 1 means no gain; higher values print shading lighter.</param>
public sealed record HalftoneSettings(double DotGain = HalftoneSettings.DefaultDotGain)
{
    /// <summary>From the grey step wedge printed through Windows' dithering (issue #2, bench
    /// 2026-12-19): 15% of the grid printed about 24% dark, 50% about 64%. The wedge printed with it
    /// on 2026-12-23 came out within about 7 points of even steps up to 80%.</summary>
    public const double DefaultDotGain = 1.5;

    public static readonly HalftoneSettings Default = new();
}

/// <summary>Graphics sent in colour (24 bits per pixel), kept as lightness on the driver's
/// 1/192 in grid: 0 black to 255 white.</summary>
public sealed class GreyPlane
{
    public const int Width = ThinkJet.HighDensityDots;
    /// <summary>Rows beyond this (about 42 in) are ignored, so a bad job cannot exhaust memory.</summary>
    public const int MaxRows = 8192;

    private readonly List<byte[]?> _rows = new();

    public int Height => _rows.Count;
    public bool IsEmpty { get; private set; } = true;

    public byte[]? Row(int y) => y >= 0 && y < _rows.Count ? _rows[y] : null;

    /// <summary>A colour's lightness (Rec. 601 weights).</summary>
    public static byte Lightness(int r, int g, int b) => (byte)((299 * r + 587 * g + 114 * b + 500) / 1000);

    /// <summary>Places one row of red, green, blue bytes at driver row <paramref name="y"/>, starting
    /// <paramref name="x"/> dots from the left. White leaves what is already there.</summary>
    public void AddRow(int y, int x, ReadOnlySpan<byte> rgb)
    {
        if (y < 0 || y >= MaxRows || x < 0 || x >= Width) return;
        int n = Math.Min(rgb.Length / 3, Width - x);
        while (n > 0 && rgb[3 * n - 3] == 255 && rgb[3 * n - 2] == 255 && rgb[3 * n - 1] == 255) n--;
        if (n == 0) return;
        while (_rows.Count <= y) _rows.Add(null);
        byte[]? row = _rows[y];
        if (row is null)
        {
            _rows[y] = row = new byte[Width];
            Array.Fill(row, (byte)255);
        }
        for (int i = 0; i < n; i++)
        {
            byte v = Lightness(rgb[3 * i], rgb[3 * i + 1], rgb[3 * i + 2]);
            if (v != 255) row[x + i] = v;
        }
        IsEmpty = false;
    }
}

/// <summary>
/// Turns a page of colour graphics (<see cref="GreyPlane"/>) into the printer's dots, on its
/// 192 x 96 dpi grid (issue #2). The colours arrive exactly as the program drew them, so the bridge:
///   1. finds the areas: anything of one shade at least 9 dots across both ways, and whatever of
///      the same shade joins on to it (the parts of a band between and beside letters);
///   2. compares every other dot with its background, the commonest shade around it. Dots clearly
///      darker (text, rules, outlines, whatever their colour) print solid black, with 2 dots of
///      white beside them so they stay readable on shading. Dots clearly lighter than a shaded
///      background (white text on a dark band) stay white. Where no shade is common enough to be a
///      background (a photograph), nothing is singled out;
///   3. merges each pair of rows (the printer's rows are 1/96 in) and error-diffuses the rest
///      into dots, with a correction for dot gain (<see cref="HalftoneSettings.DotGain"/>).
/// </summary>
public static class Halftoner
{
    public const int Width = GreyPlane.Width;
    /// <summary>Half the size of the largest feature still counted as thin: 4 means up to 8 dots.</summary>
    private const int ThinRadius = 4;
    /// <summary>The most the shade may vary across a 9 x 9 dot patch of an area.</summary>
    private const int FlatRange = 16;
    /// <summary>How far one dot's shade may be from its neighbour's to belong to the same area.</summary>
    private const int SameShade = 6;
    /// <summary>The background is looked for this many dots each way (about 1/6 in square).</summary>
    private const int BackgroundRadius = 16;
    /// <summary>The share of those dots, in percent, a shade needs to be the background.</summary>
    private const int BackgroundShare = 40;
    /// <summary>Lightness from which a dot counts as paper and never gets a dot from shading.</summary>
    private const int Paper = 250;
    /// <summary>The lightest shade a line or letter on paper can have and print solid (8% grey).</summary>
    private const int LightestMark = 235;
    /// <summary>How much darker or lighter than a shaded background a mark must be.</summary>
    private const int ContrastOnLight = 40, Contrast = 60;
    private const int LightBackground = 200;
    /// <summary>On backgrounds darker than this, light marks get a black outline.</summary>
    private const int DarkBackground = 110;

    /// <summary>The printer's dot rows for <paramref name="plane"/>: (row from the top of the page
    /// in 1/96 in, 160 bytes of dots, MSB leftmost). Rows without dots are left out.</summary>
    public static IEnumerable<(int Row, byte[] Bits)> Render(GreyPlane plane, HalftoneSettings? settings = null)
    {
        settings ??= HalftoneSettings.Default;
        int first = 0;
        while (first < plane.Height && plane.Row(first) is null) first++;
        if (first >= plane.Height) return Array.Empty<(int, byte[])>();
        // Start on an even row so row pairs match the printer's rows, with a margin of paper above
        // and below for the background.
        int top = Math.Max(0, first - BackgroundRadius) & ~1;
        return new Page(plane, top, plane.Height - top + BackgroundRadius, settings).Dots();
    }

    private sealed class Page
    {
        private readonly int _top, _h, _n;
        private readonly HalftoneSettings _settings;
        private readonly byte[] _tone;
        private readonly bool[] _black, _white;
        /// <summary>1 for each dot of a light mark, which stays white whatever is in the other row.</summary>
        private readonly byte[] _light;

        public Page(GreyPlane plane, int top, int height, HalftoneSettings settings)
        {
            _top = top; _h = height; _n = Width * height; _settings = settings;
            _tone = new byte[_n];
            Array.Fill(_tone, (byte)255);
            for (int y = 0; y < height; y++)
                if (plane.Row(top + y) is byte[] row) Buffer.BlockCopy(row, 0, _tone, y * Width, Width);
            (_black, _white, _light) = Marks(Areas());
        }

        /// <summary>The dots that belong to an area rather than to a thin feature.</summary>
        private bool[] Areas()
        {
            int r = ThinRadius;
            byte[] lo = Filter(_tone, r, r, max: false), hi = Filter(_tone, r, r, max: true);
            var flat = new byte[_n];
            for (int p = 0; p < _n; p++) flat[p] = hi[p] - lo[p] <= FlatRange ? (byte)1 : (byte)0;
            // Every dot of a flat patch, not just its centre.
            byte[] covered = Filter(flat, r, r, max: true);

            var area = new bool[_n];
            var queue = new Stack<int>();
            for (int p = 0; p < _n; p++)
                if (covered[p] != 0) { area[p] = true; queue.Push(p); }
            while (queue.Count > 0)
            {
                int p = queue.Pop(), x = p % Width;
                if (x > 0) Join(p, p - 1);
                if (x < Width - 1) Join(p, p + 1);
                if (p >= Width) Join(p, p - Width);
                if (p < _n - Width) Join(p, p + Width);
            }
            return area;

            void Join(int from, int to)
            {
                if (area[to] || Math.Abs(_tone[from] - _tone[to]) > SameShade) return;
                area[to] = true;
                queue.Push(to);
            }
        }

        /// <summary>Which dots print solid black, and which stay white, before any shading.</summary>
        private (bool[] Black, bool[] White, byte[] Light) Marks(bool[] area)
        {
            const int R = BackgroundRadius, Bins = 16;
            int W = Width, H = _h;
            byte[] dark = new byte[_n], light = new byte[_n];
            // The page with its thin dark features filled in, and with its thin light ones removed. A
            // mark stands out from these too; the soft edge of something large (the sun in a
            // picture) does not.
            int thin = ThinRadius;
            byte[] filled = Filter(Filter(_tone, thin, thin, max: true), thin, thin, max: false);
            byte[] removed = Filter(Filter(_tone, thin, thin, max: false), thin, thin, max: true);
            // Histograms of the shades in the columns R rows either side of the current row, slid
            // down the page, and of the square around the current dot, slid along the row.
            var count = new int[W * Bins];
            var sum = new int[W * Bins];
            var boxCount = new int[Bins];
            var boxSum = new int[Bins];
            for (int y = -R; y < H; y++)
            {
                Slide(y + R, +1);
                Slide(y - R - 1, -1);
                if (y < 0) continue;
                Array.Clear(boxCount);
                Array.Clear(boxSum);
                for (int x = 0; x < R; x++) SlideBox(x, +1);
                for (int x = 0; x < W; x++)
                {
                    SlideBox(x + R, +1);
                    SlideBox(x - R - 1, -1);
                    int p = y * W + x;
                    if (area[p]) continue;

                    // The commonest shade: the pair of neighbouring bins with the most dots.
                    int best = 0, most = 0, total = boxCount[Bins - 1];
                    for (int b = 0; b < Bins - 1; b++)
                    {
                        int n = boxCount[b] + boxCount[b + 1];
                        total += boxCount[b];
                        if (n >= most) { most = n; best = b; }
                    }
                    if (most * 100 < total * BackgroundShare) continue;
                    int background = (boxSum[best] + boxSum[best + 1]) / most;
                    int tone = _tone[p];
                    int contrast = background >= LightBackground ? ContrastOnLight : Contrast;
                    if (background >= Paper && tone <= LightestMark) contrast = background - tone;
                    if (background - tone >= contrast && 2 * (filled[p] - tone) >= contrast) dark[p] = 1;
                    else if (tone - background >= Contrast && 2 * (tone - removed[p]) >= Contrast) light[p] = 1;
                }
            }

            // White beside dark marks keeps text on a band readable, and black beside light marks
            // keeps white text on a dark one from getting lost among the gaps in the shading. Where
            // the two would meet, the marks themselves win.
            byte[] besideDark = Filter(dark, 2, 2, max: true);
            byte[] besideLight = Filter(light, 2, 2, max: true);
            bool[] black = new bool[_n], white = new bool[_n];
            for (int p = 0; p < _n; p++)
            {
                white[p] = light[p] != 0 || (dark[p] == 0 && besideDark[p] != 0);
                black[p] = !white[p] && (dark[p] != 0 || (besideLight[p] != 0 && _tone[p] < DarkBackground));
            }
            return (black, white, light);

            void Slide(int row, int sign)
            {
                if (row < 0 || row >= H) return;
                for (int x = 0; x < W; x++)
                {
                    int t = _tone[row * W + x], at = x * Bins + (t >> 4);
                    count[at] += sign;
                    sum[at] += sign * t;
                }
            }

            void SlideBox(int column, int sign)
            {
                if (column < 0 || column >= W) return;
                for (int b = 0, at = column * Bins; b < Bins; b++, at++)
                {
                    boxCount[b] += sign * count[at];
                    boxSum[b] += sign * sum[at];
                }
            }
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
                    // The two rows' mean, or the darker at the edge of a shape (so a shape that
                    // starts on the second row has a solid edge, not a speckled one).
                    int t0 = _tone[p0], t1 = hasSecond ? _tone[p1] : t0;
                    int t = Math.Abs(t0 - t1) > 51 ? Math.Min(t0, t1) : (t0 + t1 + 1) / 2;
                    bool on;
                    if (_light[p0] != 0 || (hasSecond && _light[p1] != 0)) on = false;
                    else if (_black[p0] || (hasSecond && _black[p1])) on = true;
                    else if (_white[p0] || (hasSecond && _white[p1]) || t >= Paper) on = false;
                    else
                    {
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

        /// <summary>Minimum or maximum over the dots up to <paramref name="across"/> to each side and
        /// <paramref name="down"/> above and below (clipped to the page).</summary>
        private byte[] Filter(byte[] src, int across, int down, bool max)
        {
            int W = Width, H = _h;
            var mid = new byte[_n];
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int row = y * W, b = Math.Min(W - 1, x + across);
                    byte v = src[row + x];
                    for (int xx = Math.Max(0, x - across); xx <= b; xx++)
                    {
                        byte s = src[row + xx];
                        if (max ? s > v : s < v) v = s;
                    }
                    mid[row + x] = v;
                }
            if (down == 0) return mid;
            var dst = new byte[_n];
            for (int y = 0; y < H; y++)
            {
                int a = Math.Max(0, y - down), b = Math.Min(H - 1, y + down);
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
        return table;
    }
}
