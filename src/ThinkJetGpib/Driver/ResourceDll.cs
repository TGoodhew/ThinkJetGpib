namespace ThinkJetGpib.Driver;

/// <summary>
/// Writes a resource-only DLL: a minimal x64 PE image with no code, just a .rsrc section (and an
/// empty .reloc so the loader can place it anywhere). Unidrv loads the driver's fonts from this
/// DLL (the GPD's *ResourceDLL). Building it here means the project needs no C toolchain.
/// </summary>
public static class ResourceDll
{
    /// <summary>Unidrv resource types (minidrv.h).</summary>
    public const int RC_UFM = 260, RC_GTT = 261, RC_HTPATTERN = 264;

    private const int FileAlignment = 0x200;
    private const int SectionAlignment = 0x1000;
    private const int HeadersSize = 0x200;
    private const int RsrcRva = 0x1000;
    private const ulong ImageBase = 0x180000000;

    public static byte[] Build(IEnumerable<(int Type, int Id, byte[] Data)> resources)
    {
        byte[] rsrc = BuildResourceSection(resources.ToList(), RsrcRva);
        int rsrcRaw = Align(rsrc.Length, FileAlignment);
        int relocRva = RsrcRva + Align(rsrc.Length, SectionAlignment);
        const int relocSize = 12;
        int sizeOfImage = relocRva + SectionAlignment;

        var w = new FontMetrics.Writer();

        // DOS header: only e_magic and e_lfanew matter.
        w.U16(0x5A4D);
        w.PadTo(0x3C);
        w.U32(0x40);

        w.U32(0x00004550);              // "PE\0\0"
        w.U16(0x8664);                  // IMAGE_FILE_MACHINE_AMD64
        w.U16(2);                       // sections
        w.U32(0);                       // TimeDateStamp: 0 keeps the build reproducible
        w.U32(0); w.U32(0);
        w.U16(240);                     // SizeOfOptionalHeader (PE32+)
        w.U16(0x2022);                  // EXECUTABLE_IMAGE | LARGE_ADDRESS_AWARE | DLL

        int optionalHeader = w.Position;
        w.U16(0x20B);                   // PE32+
        w.U8(14); w.U8(0);              // linker version
        w.U32(0);                       // SizeOfCode
        w.U32((uint)(rsrcRaw + FileAlignment));
        w.U32(0);
        w.U32(0);                       // AddressOfEntryPoint: none
        w.U32(0);                       // BaseOfCode
        w.U64(ImageBase);
        w.U32(SectionAlignment);
        w.U32(FileAlignment);
        w.U16(6); w.U16(0);             // OS version
        w.U16(1); w.U16(0);             // image version
        w.U16(6); w.U16(0);             // subsystem version
        w.U32(0);
        w.U32((uint)sizeOfImage);
        w.U32(HeadersSize);
        int checksumAt = w.Position;
        w.U32(0);                       // CheckSum, filled in below
        w.U16(2);                       // IMAGE_SUBSYSTEM_WINDOWS_GUI
        w.U16(0x0160);                  // HIGH_ENTROPY_VA | DYNAMIC_BASE | NX_COMPAT
        w.U64(0x100000); w.U64(0x1000); // stack reserve, commit
        w.U64(0x100000); w.U64(0x1000); // heap reserve, commit
        w.U32(0);
        w.U32(16);                      // data directories
        for (int i = 0; i < 16; i++)
        {
            if (i == 2) { w.U32(RsrcRva); w.U32((uint)rsrc.Length); }          // resources
            else if (i == 5) { w.U32((uint)relocRva); w.U32(relocSize); }      // base relocations
            else { w.U32(0); w.U32(0); }
        }
        if (w.Position - optionalHeader != 240) throw new InvalidOperationException("Optional header size.");

        Section(w, ".rsrc", rsrc.Length, RsrcRva, rsrcRaw, HeadersSize, 0x40000040);           // initialized data, read
        Section(w, ".reloc", relocSize, relocRva, FileAlignment, HeadersSize + rsrcRaw, 0x42000040); // + discardable

        w.PadTo(HeadersSize);
        w.Bytes(rsrc);
        w.PadTo(HeadersSize + rsrcRaw);
        // One relocation block with no fixups (two padding entries): there is nothing to relocate.
        w.U32(RsrcRva); w.U32(relocSize); w.U16(0); w.U16(0);
        w.PadTo(HeadersSize + rsrcRaw + FileAlignment);

        byte[] image = w.ToArray();
        uint checksum = Checksum(image, checksumAt);
        BitConverter.TryWriteBytes(image.AsSpan(checksumAt, 4), checksum);
        return image;
    }

    private static void Section(FontMetrics.Writer w, string name, int virtualSize, int rva, int rawSize, int rawPointer, uint characteristics)
    {
        byte[] n = new byte[8];
        System.Text.Encoding.ASCII.GetBytes(name, n);
        w.Bytes(n);
        w.U32((uint)virtualSize);
        w.U32((uint)rva);
        w.U32((uint)rawSize);
        w.U32((uint)rawPointer);
        w.U32(0); w.U32(0); w.U16(0); w.U16(0);
        w.U32(characteristics);
    }

    /// <summary>
    /// The .rsrc section: the three-level directory (type, ID, language), then the data entries,
    /// then the data. Directory offsets are relative to the section; data entries hold RVAs.
    /// </summary>
    private static byte[] BuildResourceSection(List<(int Type, int Id, byte[] Data)> resources, int sectionRva)
    {
        var types = resources.GroupBy(r => r.Type).OrderBy(g => g.Key)
                             .Select(g => (Type: g.Key, Items: g.OrderBy(r => r.Id).ToList())).ToList();
        int count = resources.Count;

        int rootSize = 16 + 8 * types.Count;
        int typeDirsSize = types.Sum(t => 16 + 8 * t.Items.Count);
        int langDirsSize = count * (16 + 8);
        int dataEntries = rootSize + typeDirsSize + langDirsSize;
        int dataStart = Align(dataEntries + 16 * count, 8);

        var w = new FontMetrics.Writer();
        void Directory(int entries)
        {
            w.U32(0); w.U32(0); w.U16(0); w.U16(0);
            w.U16(0);                   // named entries
            w.U16((ushort)entries);     // ID entries
        }
        const uint Subdirectory = 0x80000000;

        // Root: one entry per type.
        Directory(types.Count);
        int next = rootSize;
        foreach (var t in types)
        {
            w.U32((uint)t.Type);
            w.U32(Subdirectory | (uint)next);
            next += 16 + 8 * t.Items.Count;
        }

        // Per type: one entry per ID, each pointing at its language directory.
        int langDir = rootSize + typeDirsSize;
        foreach (var t in types)
        {
            Directory(t.Items.Count);
            foreach (var item in t.Items)
            {
                w.U32((uint)item.Id);
                w.U32(Subdirectory | (uint)langDir);
                langDir += 16 + 8;
            }
        }

        // Per resource: a language directory with one language-neutral entry.
        var ordered = types.SelectMany(t => t.Items).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            Directory(1);
            w.U32(0);                   // LANG_NEUTRAL
            w.U32((uint)(dataEntries + 16 * i));
        }

        int dataOffset = dataStart;
        foreach (var item in ordered)
        {
            w.U32((uint)(sectionRva + dataOffset));
            w.U32((uint)item.Data.Length);
            w.U32(0); w.U32(0);
            dataOffset = Align(dataOffset + item.Data.Length, 8);
        }

        w.PadTo(dataStart);
        foreach (var item in ordered)
        {
            w.Bytes(item.Data);
            w.PadTo(Align(w.Position, 8));
        }
        return w.ToArray();
    }

    /// <summary>The standard PE image checksum (as in imagehlp's CheckSumMappedFile).</summary>
    private static uint Checksum(byte[] image, int checksumAt)
    {
        ulong sum = 0;
        for (int i = 0; i < image.Length; i += 2)
        {
            if (i == checksumAt || i == checksumAt + 2) continue;
            ushort word = (ushort)(image[i] | (i + 1 < image.Length ? image[i + 1] << 8 : 0));
            sum += word;
            sum = (sum & 0xFFFF) + (sum >> 16);
        }
        sum = (sum & 0xFFFF) + (sum >> 16);
        return (uint)(sum + (ulong)image.Length);
    }

    private static int Align(int n, int to) => (n + to - 1) / to * to;
}
