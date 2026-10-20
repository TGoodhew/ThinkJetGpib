using System.Runtime.InteropServices;
using System.Text;
using ThinkJetGpib.Driver;
using ThinkJetGpib.Printer;
using Xunit;

namespace ThinkJetGpib.Tests;

public class Roman8Tests
{
    [Theory]
    [InlineData('A', 0x41)]
    [InlineData('~', 0x7E)]
    [InlineData('é', 0xC5)]
    [InlineData('ß', 0xDE)]
    [InlineData('£', 0xBB)]
    [InlineData('—', 0xF6)]
    [InlineData('’', 0x27)] // right single quote -> apostrophe
    [InlineData('Ý', 0x59)]      // not in this printer's Roman-8 -> Y
    public void Encodes(char c, int expected) => Assert.Equal((byte)expected, Roman8.Encode(c));

    [Theory]
    [InlineData('€')] // euro
    [InlineData('\t')]
    [InlineData('\u007F')]
    public void UnsupportedCharactersHaveNoCode(char c) => Assert.Null(Roman8.Encode(c));

    [Fact]
    public void NeverProducesControlCodesOrTheBlankPositions()
    {
        byte[] blank = { 0xA0, 0xB1, 0xB2, 0xF2, 0xF3, 0xF4, 0xF5, 0xFF };
        Assert.All(Roman8.Map, m =>
        {
            Assert.True(m.Code is >= 0x20 and <= 0x7E or >= 0xA1 and <= 0xFE, $"U+{(int)m.Unicode:X4} -> 0x{m.Code:X2}");
            Assert.DoesNotContain(m.Code, blank);
        });
    }
}

public class FontMetricsTests
{
    private static uint U32(byte[] b, int at) => BitConverter.ToUInt32(b, at);
    private static int I32(byte[] b, int at) => BitConverter.ToInt32(b, at);
    private static ushort U16(byte[] b, int at) => BitConverter.ToUInt16(b, at);
    private static short I16(byte[] b, int at) => BitConverter.ToInt16(b, at);

    private static string Utf16z(byte[] b, int at)
    {
        int end = at;
        while (b[end] != 0 || b[end + 1] != 0) end += 2;
        return Encoding.Unicode.GetString(b, at, end - at);
    }

    [Fact]
    public void GlyphTableMapsEveryCharacterToItsRoman8Byte()
    {
        byte[] gtt = FontMetrics.GlyphTable();
        Assert.Equal((uint)gtt.Length, U32(gtt, 0));
        Assert.Equal(0x10000u, U32(gtt, 4));
        uint glyphs = U32(gtt, 16), runCount = U32(gtt, 20), loRuns = U32(gtt, 24);
        uint loMap = U32(gtt, 36);
        Assert.Equal((uint)Roman8.Map.Count, glyphs);
        Assert.Equal(1u, U32(gtt, 28));
        Assert.Equal(1252u, U32(gtt, (int)U32(gtt, 32)));

        // Walk the runs: glyph handles are numbered in run order.
        var handles = new List<char>();
        for (int r = 0; r < runCount; r++)
        {
            char low = (char)U16(gtt, (int)loRuns + 4 * r);
            int count = U16(gtt, (int)loRuns + 4 * r + 2);
            for (int i = 0; i < count; i++) handles.Add((char)(low + i));
        }
        Assert.Equal(Roman8.Map.Select(m => m.Unicode), handles);

        Assert.Equal(glyphs, U32(gtt, (int)loMap + 4));
        for (int g = 0; g < glyphs; g++)
        {
            int at = (int)loMap + 8 + 4 * g;
            Assert.Equal(0, gtt[at]);         // code page index
            Assert.Equal(2, gtt[at + 1]);     // MTYPE_DIRECT
            Assert.Equal(Roman8.Encode(handles[g]), gtt[at + 2]);
        }
        Assert.Equal(gtt.Length, (int)loMap + (int)U32(gtt, (int)loMap));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void UfmDescribesTheFont(int index)
    {
        ThinkJetFont font = ThinkJet.Fonts[index];
        byte[] ufm = FontMetrics.Ufm(font);
        Assert.Equal((uint)ufm.Length, U32(ufm, 0));
        Assert.Equal(0x10000u, U32(ufm, 4));
        Assert.Equal(FontMetrics.GlyphTableId, I32(ufm, 12));

        int uni = (int)U32(ufm, 16);
        Assert.Equal(192, U16(ufm, uni + 12));        // wXRes
        Assert.Equal(192, U16(ufm, uni + 14));        // wYRes
        int selectLength = (int)U32(ufm, uni + 24), selectOffset = (int)U32(ufm, uni + 28);
        Assert.Equal(font.SelectCommand, ufm.AsSpan(uni + selectOffset, selectLength).ToArray());

        int ifi = (int)U32(ufm, 20);
        uint cjThis = U32(ufm, ifi);
        Assert.Equal(ufm.Length - ifi, (int)cjThis);
        Assert.Equal(font.Name, Utf16z(ufm, ifi + I32(ufm, ifi + 8)));   // family
        Assert.Equal(font.Name, Utf16z(ufm, ifi + I32(ufm, ifi + 16)));  // face
        Assert.Equal(0x31, ufm[ifi + 45]);                                  // FIXED_PITCH | FF_MODERN
        Assert.Equal(24, I16(ufm, ifi + 56));                               // fwdUnitsPerEm: 12 rows
        Assert.Equal(24, I16(ufm, ifi + 60));                               // fwdWinAscender
        Assert.Equal(8, I16(ufm, ifi + 62));                                // fwdWinDescender
        Assert.Equal(font.Width, I16(ufm, ifi + 76));                       // fwdAveCharWidth
        Assert.Equal(font.Width, I16(ufm, ifi + 78));                       // fwdMaxCharInc

        // Bold simulation: same advance, weight 700.
        int sim = ifi + I32(ufm, ifi + 24);
        int bold = sim + I32(ufm, sim);
        Assert.Equal(700, U16(ufm, bold + 4));
        Assert.Equal(font.Width, I16(ufm, bold + 8));
        Assert.Equal(0, I32(ufm, sim + 4));  // no italic
    }

    [Fact]
    public void FontsMatchThePrinterPitches()
    {
        Assert.Equal(new[] { 1, 2, 3, 4 }, ThinkJet.Fonts.Select(f => f.ResourceId));
        Assert.All(ThinkJet.Fonts, f => Assert.Equal(ThinkJet.Width(f.Pitch), f.Width));
        // 80, 142, 40 and 71 characters fill the 1280-unit line, as printed on the bench.
        Assert.Equal(new[] { 80, 142, 40, 71 }, ThinkJet.Fonts.Select(f => ThinkJet.LineWidth / f.Width));
    }
}

public class GpdTests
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

    /// <summary>
    /// In a GPD command string % starts a parameter, so a literal % must be written %%. A lone %
    /// makes Unidrv evaluate a parameter that doesn't exist, which crashes the print spooler.
    /// </summary>
    [Fact]
    public void QuotedStringsEscapePercent()
    {
        var lines = Gpd().Split('\n').Where(l => !l.TrimStart().StartsWith("*%"));
        foreach (string line in lines)
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(line, "\"[^\"]*\""))
                Assert.DoesNotContain("%", m.Value.Replace("%%", ""));
    }

    /// <summary>Without it the default TrueType option is "download", and Courier New etc. print
    /// as graphics instead of in the printer's font.</summary>
    [Fact]
    public void TrueTypeSubstitutionIsOnByDefault() =>
        Assert.Matches(@"(?m)^\*TTFSEnabled\?:\s*TRUE\s*$", Gpd());

    [Fact]
    public void JobSignatureMatchesTheBridge()
    {
        // What Unidrv sends for the CmdStartDoc string, after %% becomes %.
        var start = System.Text.RegularExpressions.Regex.Match(Gpd(), "CmdStartDoc\\s*\\{[^}]*\\*Cmd:\\s*\"([^\"]*)\"");
        string sent = start.Groups[1].Value.Replace("%%", "%").Replace("<1B>", "\x1B");
        Assert.StartsWith(Encoding.ASCII.GetString(Bridge.LayoutParser.Signature), sent);
    }
}

public class ResourceDllTests
{
    [Fact]
    public void ResourcesCanBeFoundInTheImage()
    {
        var resources = FontMetrics.Resources();
        byte[] dll = ResourceDll.Build(resources);
        foreach (var (type, id, data) in resources)
            Assert.Equal(data, FindResource(dll, type, id));
    }

    [Fact]
    public void BuildIsReproducible() =>
        Assert.Equal(FontMetrics.BuildResourceDll(), FontMetrics.BuildResourceDll());

    /// <summary>Loads the DLL with the Windows loader and reads every resource back.</summary>
    [Fact]
    public void WindowsLoadsTheDllAndFindsEveryFont()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;

        string path = Path.Combine(Path.GetTempPath(), $"tj-{Guid.NewGuid():N}.dll");
        File.WriteAllBytes(path, FontMetrics.BuildResourceDll());
        IntPtr module = IntPtr.Zero;
        try
        {
            Assert.Equal(0u, MapFileAndCheckSumW(path, out uint headerSum, out uint computedSum));
            Assert.Equal(computedSum, headerSum);

            module = LoadLibraryExW(path, IntPtr.Zero, 0);
            Assert.True(module != IntPtr.Zero, $"LoadLibraryEx failed: {Marshal.GetLastWin32Error()}");
            foreach (var (type, id, data) in FontMetrics.Resources())
            {
                IntPtr info = FindResourceW(module, id, type);
                Assert.True(info != IntPtr.Zero, $"resource {type}/{id} not found");
                int size = SizeofResource(module, info);
                IntPtr ptr = LockResource(LoadResource(module, info));
                byte[] read = new byte[size];
                Marshal.Copy(ptr, read, 0, size);
                Assert.Equal(data, read);
            }
        }
        finally
        {
            if (module != IntPtr.Zero) FreeLibrary(module);
            File.Delete(path);
        }
    }

    /// <summary>Follows the PE resource directory by hand (type / ID / first language).</summary>
    private static byte[] FindResource(byte[] pe, int type, int id)
    {
        int peHeader = BitConverter.ToInt32(pe, 0x3C);
        int sections = BitConverter.ToUInt16(pe, peHeader + 6);
        int optionalSize = BitConverter.ToUInt16(pe, peHeader + 20);
        int optional = peHeader + 24;
        int rsrcRva = BitConverter.ToInt32(pe, optional + 112 + 2 * 8);
        int sectionTable = optional + optionalSize;
        int rsrcRaw = 0;
        for (int s = 0; s < sections; s++)
        {
            int at = sectionTable + 40 * s;
            if (BitConverter.ToInt32(pe, at + 12) == rsrcRva) rsrcRaw = BitConverter.ToInt32(pe, at + 20);
        }

        int Entry(int dir, int key)
        {
            int count = BitConverter.ToUInt16(pe, rsrcRaw + dir + 12) + BitConverter.ToUInt16(pe, rsrcRaw + dir + 14);
            for (int i = 0; i < count; i++)
            {
                int e = rsrcRaw + dir + 16 + 8 * i;
                if (key < 0 || BitConverter.ToInt32(pe, e) == key) return (int)(BitConverter.ToUInt32(pe, e + 4) & 0x7FFFFFFF);
            }
            throw new KeyNotFoundException($"{type}/{id}");
        }

        int dataEntry = Entry(Entry(Entry(0, type), id), -1);
        int rva = BitConverter.ToInt32(pe, rsrcRaw + dataEntry);
        int size = BitConverter.ToInt32(pe, rsrcRaw + dataEntry + 4);
        return pe.AsSpan(rsrcRaw + rva - rsrcRva, size).ToArray();
    }

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
    [DllImport("kernel32")]
    private static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindResourceW(IntPtr module, IntPtr name, IntPtr type);
    private static IntPtr FindResourceW(IntPtr module, int name, int type) => FindResourceW(module, name, (IntPtr)type);
    private static IntPtr FindResourceW(IntPtr module, int name, IntPtr type) => FindResourceW(module, (IntPtr)name, type);
    [DllImport("kernel32")]
    private static extern int SizeofResource(IntPtr module, IntPtr info);
    [DllImport("kernel32")]
    private static extern IntPtr LoadResource(IntPtr module, IntPtr info);
    [DllImport("kernel32")]
    private static extern IntPtr LockResource(IntPtr data);
    [DllImport("imagehlp", CharSet = CharSet.Unicode)]
    private static extern uint MapFileAndCheckSumW(string file, out uint headerSum, out uint checkSum);
}
