namespace ThinkJetGpib.Driver;

/// <summary>
/// The halftone pattern for the driver's "Solid black, no shading" choice (Printing Preferences >
/// Advanced > Dithering; TJ2225.gpd, *rcHTPatternID). Instead of dithering, Windows prints each dot
/// black or white by whether it is darker than one threshold: coloured and grey text and lines
/// print solid black, and light fills and shading print white (issue #2).
///
/// The resource (RC_HTPATTERN) is HTNumPatterns patterns of width x height bytes, each rounded up
/// to a multiple of 4. Each byte is an additive intensity threshold: 0 is always black, and 1-255
/// are the levels of grey (winddi.h, GDIINFO.pHTPatA). But GDI scales a pattern so that its largest
/// cell is 255 (measured in Windows Sandbox, December 2026): a pattern that is all one value prints
/// only pure black. So every cell has <see cref="Level"/> except one at 255, which prints only pure
/// black: one dot in 256 missing from grey text, which can't be seen.
/// </summary>
public static class ThresholdPattern
{
    public const int ResourceId = 1;
    /// <summary>The pattern's width and height (*HTPatternSize).</summary>
    public const int Size = 16;

    /// <summary>
    /// The threshold. Measured (black-and-white mode, solid grey fills): 16 cuts at 212/213, 24 at
    /// 197/198, 32 at 183/184, 40 at 170/171, 48 at 158/159, 64 at 136/137, 96 at 100/101. 32 prints
    /// greys up to 183 (28% black) black: 35% grey text and orange print solid, a 25% grey band white.
    /// </summary>
    public const byte Level = 32;

    public static byte[] Build()
    {
        byte[] pattern = Enumerable.Repeat(Level, Size * Size).ToArray();
        pattern[0] = 255;
        return pattern;
    }
}
