namespace ThinkJetGpib.Driver;

/// <summary>
/// The halftone pattern for the driver's "Solid black, no shading" choice (Printing Preferences >
/// Advanced > Dithering; TJ2225.gpd, *rcHTPatternID). Every cell of the pattern has the same
/// threshold, so instead of dithering, Windows prints each dot black or white by whether it is
/// darker than the threshold: coloured and grey text and lines print solid black, and light fills
/// and shading print white (issue #2).
///
/// The resource (RC_HTPATTERN) is HTNumPatterns patterns of width x height bytes, each rounded up
/// to a multiple of 4. Each byte is an additive intensity threshold: 0 is always black, and 1-255
/// are the levels of grey (winddi.h, GDIINFO.pHTPatA).
/// </summary>
public static class ThresholdPattern
{
    public const int ResourceId = 1;
    /// <summary>The pattern's width and height (*HTPatternSize); 4 is the smallest GDI accepts.</summary>
    public const int Size = 4;

    /// <summary>
    /// The threshold, on Windows' scale after its own brightening curve. 228 puts the cut at about
    /// grey 180 (30% black) in the document, if the curve is the one measured for the 8-bit mode
    /// (issue #2): 35% grey text prints black, a 25% grey band white.
    /// </summary>
    public const byte Level = 228;

    public static byte[] Build() => Enumerable.Repeat(Level, Size * Size).ToArray();
}
