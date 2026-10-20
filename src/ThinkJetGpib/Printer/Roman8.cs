namespace ThinkJetGpib.Printer;

/// <summary>
/// Unicode to the printer's character set. The 2225A has HP Roman-8 built in (Reference Manual,
/// Appendix B): ASCII in 0x20-0x7E and accented letters and symbols in 0xA1-0xFE. Its Roman-8
/// predates Ý, ý and 0xF2-0xF5, which print blank, so they are left out. A few common characters
/// that Roman-8 lacks (curly quotes, dashes) map to their nearest plain equivalent.
/// </summary>
public static class Roman8
{
    private static readonly (char Unicode, byte Code)[] Upper =
    {
        ('À', 0xA1), ('Â', 0xA2), ('È', 0xA3), ('Ê', 0xA4), ('Ë', 0xA5),
        ('Î', 0xA6), ('Ï', 0xA7), ('´', 0xA8), ('ˋ', 0xA9), ('ˆ', 0xAA),
        ('¨', 0xAB), ('˜', 0xAC), ('Ù', 0xAD), ('Û', 0xAE), ('₤', 0xAF),
        ('¯', 0xB0), ('°', 0xB3), ('Ç', 0xB4), ('ç', 0xB5), ('Ñ', 0xB6),
        ('ñ', 0xB7), ('¡', 0xB8), ('¿', 0xB9), ('¤', 0xBA), ('£', 0xBB),
        ('¥', 0xBC), ('§', 0xBD), ('ƒ', 0xBE), ('¢', 0xBF),
        ('â', 0xC0), ('ê', 0xC1), ('ô', 0xC2), ('û', 0xC3), ('á', 0xC4),
        ('é', 0xC5), ('ó', 0xC6), ('ú', 0xC7), ('à', 0xC8), ('è', 0xC9),
        ('ò', 0xCA), ('ù', 0xCB), ('ä', 0xCC), ('ë', 0xCD), ('ö', 0xCE),
        ('ü', 0xCF), ('Å', 0xD0), ('î', 0xD1), ('Ø', 0xD2), ('Æ', 0xD3),
        ('å', 0xD4), ('í', 0xD5), ('ø', 0xD6), ('æ', 0xD7), ('Ä', 0xD8),
        ('ì', 0xD9), ('Ö', 0xDA), ('Ü', 0xDB), ('É', 0xDC), ('ï', 0xDD),
        ('ß', 0xDE), ('Ô', 0xDF), ('Á', 0xE0), ('Ã', 0xE1), ('ã', 0xE2),
        ('Ð', 0xE3), ('ð', 0xE4), ('Í', 0xE5), ('Ì', 0xE6), ('Ó', 0xE7),
        ('Ò', 0xE8), ('Õ', 0xE9), ('õ', 0xEA), ('Š', 0xEB), ('š', 0xEC),
        ('Ú', 0xED), ('Ÿ', 0xEE), ('ÿ', 0xEF), ('Þ', 0xF0), ('þ', 0xF1),
        ('—', 0xF6), ('¼', 0xF7), ('½', 0xF8), ('ª', 0xF9), ('º', 0xFA),
        ('«', 0xFB), ('■', 0xFC), ('»', 0xFD), ('±', 0xFE),
    };

    /// <summary>Characters Roman-8 lacks, printed as the closest character it has.</summary>
    private static readonly (char Unicode, byte Code)[] Substitutes =
    {
        (' ', (byte)' '),                          // no-break space
        ('¦', (byte)'|'),                          // broken bar
        ('µ', (byte)'u'),                          // micro sign
        ('·', (byte)'.'),                          // middle dot
        ('¹', (byte)'1'), ('²', (byte)'2'), ('³', (byte)'3'),
        ('×', (byte)'x'),                          // multiplication sign
        ('Ý', (byte)'Y'), ('ý', (byte)'y'),  // Y/y acute: not in this printer's Roman-8
        ('‐', (byte)'-'), ('‑', (byte)'-'), ('‒', (byte)'-'), ('–', (byte)'-'),
        ('−', (byte)'-'),                          // minus sign
        ('‘', (byte)'\''), ('’', (byte)'\''), ('‚', (byte)'\''), ('′', (byte)'\''),
        ('“', (byte)'"'), ('”', (byte)'"'), ('„', (byte)'"'), ('″', (byte)'"'),
        ('‹', (byte)'<'), ('›', (byte)'>'),
        ('•', 0xFC),                               // bullet: Roman-8's small black square
    };

    /// <summary>Every supported character and its byte, sorted by Unicode value.</summary>
    public static IReadOnlyList<(char Unicode, byte Code)> Map { get; } = Build();

    private static List<(char, byte)> Build()
    {
        var map = new SortedDictionary<char, byte>();
        for (int c = 0x20; c <= 0x7E; c++) map[(char)c] = (byte)c;
        foreach (var (u, b) in Upper) map.Add(u, b);
        foreach (var (u, b) in Substitutes) map.Add(u, b);
        return map.Select(kv => (kv.Key, kv.Value)).ToList();
    }

    /// <summary>The Roman-8 byte for <paramref name="c"/>, or null if the printer cannot print it.</summary>
    public static byte? Encode(char c)
    {
        var map = Map;
        int lo = 0, hi = map.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (map[mid].Unicode == c) return map[mid].Code;
            if (map[mid].Unicode < c) lo = mid + 1; else hi = mid - 1;
        }
        return null;
    }
}
