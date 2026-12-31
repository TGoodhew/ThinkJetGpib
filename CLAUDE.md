# ThinkJetGpib: notes for Claude

Windows Unidrv (GPD) driver, with printer fonts, plus a GPIB print bridge service for an HP 2225A
ThinkJet. README.md has the architecture.

- Test: `dotnet test tests\ThinkJetGpib.Tests` (no hardware, runs anywhere).
- Build the installer: `packaging\Build-Installer.ps1 [-Version X.Y.Z] -SignScript <path>`
  (or `THINKJETGPIB_SIGN_SCRIPT`). Inno Setup 6. Output `dist\ThinkJetGpib-Setup-<version>.exe`.
- Test the installer: `packaging\Invoke-SandboxTest.ps1` (Windows Sandbox, headless, ~6 min;
  before a release add `-PageSeconds 330`, ~10 min). It needs Visual C++ for the stand-in visa32.dll.
  It runs `wsb exec` as SYSTEM, because the sandbox window never logs on on the dev PC.
- The printer is at **GPIB0::5::INSTR** (confirmed 2026-12-18: serial poll returns 4, Buffer Empty;
  text sent there prints). The bus has an HP-IB extender, so every address lists as present:
  use a serial poll, which times out on empty addresses, to see what is really there.

## ThinkJet facts (from HP manuals and the bench, not guesses)

Manuals: ThinkJet Service Manual 02225-90079 (Nov 86), 2225A Reference Manual 02225-90007
(Jan 84), and the PCL Implementor's Guide, in the manual library (ManualForge, folder `PCL`). In
the Reference Manual, the graphics pages (3-3 to 3-5) and Appendix A are scans with no text layer.

- Raster commands (Service Manual Table 10-3, p. 10-4): `ESC*r640S` low density (640 dots per
  line, 96 x 96 dpi), `ESC*r1280S` high density (1280 dots per line, 192 x 96 dpi), `ESC*rA` start
  raster, `ESC*b#W` one dot row, `ESC*rB` end raster. The ThinkJet speaks PCL Level I.
- The density stays set after a job ends. The 0.1.0 driver never sent `ESC*r#S`, and its test
  page printed at half width (bench, 2026-12-18), so the printer was evidently still in high
  density from an earlier job. Every job must set the density (`PageRenderer.JobStart` does).
- Specs (Service Manual p. 1-6): printable width 6.7 in; dot size 0.007 in; buffer 1 KB. At 96 dpi
  (pitch 0.0104 in) adjacent dots never touch; at 192 dpi across they overlap.
- Pitches (`ESC&k#S`): 0 normal 12 cpi, 1 expanded 6 cpi, 2 compressed 21.3 cpi, 3 expanded-
  compressed 10.7 cpi. Widths in 1/192 in: 16, 32, 9, 18. A space advances exactly one character.
- Text prints in one 12-row pass of the head. Capitals fill rows 1-9 of that cell, descenders 10-11,
  and row 0 lines up with the first graphics row sent after the text. Graphics sent after text
  print over it. Text column c starts at graphics dot 8c (bench, Oct 2026).
- No command moves the head across the line, and paper only feeds forward. A form feed doesn't
  return the head either, so a raw job must start with CR: the last job may have ended mid-line.
- Serial poll status byte (Reference Manual p. D-5, Table D-3; the page is an OCR'd scan): bit 7
  Self Test Failed, 5 Out of Paper, 3 Buffer Full, 2 Buffer Empty, 0 Carriage Motion Disabled;
  6, 4 and 1 are always 0. Idle is 4. A freshly powered printer polled 0 once, before any data.
- Rear switches: Listen Always (if on, it prints everything on the bus and can't be polled), SRQ
  enable, I/O diagnostic, address (Service Manual p. 5-6; Reference Manual p. D-4).
- The printer is designed for about 1 in side margins on 8.5 in paper (Reference Manual p. 1-17).

## How the driver works now

- The GPD gives Windows four printer fonts (ThinkJet 12cpi, 21.3cpi, 6cpi, 10.7cpi), with bold and
  underline. Courier New, Consolas and Lucida Console are substituted with ThinkJet 12cpi
  (`*TTFSEnabled?`). Font metrics are in TJ2225.DLL, which `--configure` generates
  (`src/ThinkJetGpib/Driver/`).
- Unidrv decides which text goes out as printer text, and it doesn't always substitute. On the
  mixed page (2026-12-18), Courier New with underline, and the Courier lines beside a black box
  and over a grey fill, came out of the driver as graphics; "Courier text" inside an outline box
  stayed printer text. Underlining on printer text is drawn as a graphics line, not `ESC&dD`.
  Bold is Ctrl-N/Ctrl-O (Reference Manual p. 2-4); on paper it's subtle, about 40% more ink.
- TJ2225.DLL (fonts and the halftone pattern) is generated at build time (`packaging/FontDll`),
  signed, and carried in the exe's payload. Windows Sandbox enforces application control: with
  the unsigned DLL that `--configure` used to generate, CreateDC fails with error 4551 and
  nothing prints (as it would under Smart App Control). The sandbox test now checks a print.
- Everything else is rendered at 192 x 192 dpi (square units, so pictures keep their shape):
  red, green, blue per dot in colour mode (`ESC*t24G`, the default, halftoned by the bridge), or 1 bpp
  in black and white (`ESC*t1G`). The bridge merges each pair of rows onto the printer's
  192 x 96 grid. Graphics always print in high density: the 96 x 96 option
  (`HighDensityGraphics=false`) was removed in 0.2.3 (#8), and an old bridge.ini that still has
  the key is read without error.
- The GPD describes each page in a small PCL-style language (header of `TJ2225.gpd`), behind a job
  signature. The bridge (`LayoutParser`, `PageRenderer`) lays it out top to bottom. Jobs without
  the signature pass through unchanged.
- In a GPD command string `%` starts a parameter: a literal one is `%%`. An unescaped one crashed
  the spooler (UNIDRV!IProcessTokenStream).

## Print-quality status (December 2026)

- **#1 Clipping, left and right.** The print line is 6.67 in. Documents with margins under about
  0.92 in are cropped; the README says to use "Fit to printable area". The density-test scan
  (300 dpi, 2026-12-18) measured the line at 6.670 in, with a 0.99 in left and 0.84 in right
  margin between the sheet's perforations (8.50 in apart). The GPD's PrintableOrigin assumes
  0.917 in, so the line prints about 0.07 in (14 units) further right than Windows thinks. The
  mixed page's frame (the printable area's full width, scanned at 1200 dpi and corrected for a
  0.9 degree skew) printed whole and 6.67 in long, 0.96 in from the left perforation and 0.87 in
  from the right: about 0.045 in (9 units) right of 0.917. Frame test (bench, 2026-12-19, through
  the driver, measured with a ruler on the sheet): the left line is 24.5 mm (0.965 in) from the
  left edge, the right 22 mm from the right edge, and the top line is 17.5 mm (0.69 in) below the
  top edge, with top of form set with the perforation just above the pinch rollers (Tony's
  loading, and the Reference Manual's normal setting, p. 1-16). The 10.5 in frame ran off the
  bottom. So the GPD now has PrintableOrigin (185, 132) and a 10.0 in printable height on Letter.
  The vertical origin depends on how the paper is loaded: the README says how. Rechecked with
  0.2.2 (same day, ruler): left 24.5 mm, right 22 mm, top 18.5 mm, bottom 8 mm, the whole frame
  on the sheet. The top came out 1 mm lower than on the first sheet. Watch for it growing over a
  long job: that would be feed drift, not the origin. The E4419B record
  (2026-12-18) at 100% is cropped exactly as in October; with Acrobat's Page Sizing "Fit" it
  prints whole. Acrobat's command-line print (`/t`) prints at 100%, so a bench print that must
  fit goes through the Print dialog.
- **#2 Coloured and grey content was dithered** into faint dots. Fixed in 1.0.0. Bench, 0.2.x, E4419B record
  (2026-12-18): black TrueType text is solid, much darker than October. Coloured TrueType text
  (blue headings, green PASS, grey footer) is still dithered and faint, and grey text on a light
  grey band (the table citations) can't be read. GDI dithers everything that isn't pure black.
  Built on branch `halftone`: Option 1, "Solid black, no shading" in the Halftone feature
  (black-and-white mode), and Option 3, colour mode (the default), where the bridge halftones the
  page itself (`Halftoner.cs`).
  - **Bench, 0.3.0-halftone.2, 2026-12-23** (600 dpi scans). Solid black works: all text and lines
    solid, the cut falls between 20% and 30% grey, white 9 pt text on dark blue is thin but
    readable. Colour mode, then 8-bit, printed the E4419B record as unreadable dark blocks with
    white letters: see "8-bit colour inverts masks" below. Its wedge, relative to 100%: 10% 12,
    20% 21, 30% 37, 40% 44, 50% 56, 60% 65, 70% 73, 80% 80, 90% 81, so `DotGain` 1.5 stays.
  - **8-bit colour inverts masks.** GDI's raster operations assume palette index 0 is black and the
    last is white, without looking (WDK, "Using GDI 8-Bit-Per-Pixel CMY Mask Modes"), and Unidrv's
    8-bit palette has white at 0 and black at 7, programmable or not. A shape painted through a
    mask (PSDPxax, or XOR-AND-XOR) comes out swapped with its background; SRCAND black vanishes.
    The E4419B page matches that; Acrobat's own calls were not captured.
  - **24-bit colour works** (Windows Sandbox, 2026-12-23, 28 GPD variants), and 0.3.0-halftone.3
    uses it. `DevBPP`/`DrvBPP` 24 needs `*PaletteSize`: 1 or 256 work, the default 2 makes
    CreateDC fail with error 122, which is why it was first thought to be rejected. `RasterMode`,
    `Color?` and the Halftone feature make no difference. Rows are R, G, B, undithered and exact;
    masks are right and device fonts still go out as text.
  - **Bench, 0.3.0-halftone.3, 2026-12-23** (600 dpi scans; released as 1.0.0). The E4419B record
    is readable throughout, all coloured and grey text solid. Wedge, relative to 100%: 10% 10,
    20% 20, 30% 33, 40% 45, 50% 55, 60% 64, 70% 73, 80% 80, 90% 88; the ramp has no gaps. Grey
    7 pt text on a 5% band is clean, black 9 pt on 50% readable, white 9 pt on dark blue readable
    but rough. Limits: pale table lines print solid black, so tables look heavier than on screen;
    at 78% the record's 7 pt citations touch the rules above and below; tiny text inside a
    picture is only partly readable.
  - **Tuning without paper**: render a PDF at 192 dpi without smoothing (pypdfium2), crop to
    1280 x 1920 at (185, 132), write it as `ESC*t24G` rows and run it through `LayoutParser`.
  - **Which text gets dithered** (bench, 2026-12-19, test PDFs printed from Acrobat, scanned at
    600 dpi). Text that reaches Windows as text prints solid black whatever its colour, even 20%
    grey: non-embedded Helvetica, and Arial embedded as a simple TrueType font. Text in a font
    embedded as Type0 (CIDFontType2, Identity-H) is dithered like any fill, except pure black.
    That is how QuestPDF embeds Lato in the E4419B record, and how most current software embeds
    fonts. QuestPDF's flipped text matrix makes no difference. Evidently Acrobat draws Type0
    text as shapes. Acrobat's "Print in grayscale" changes nothing: the job is byte-identical.
  - **Tone** (same sheets, the grey step wedge, darkness relative to the 100% step): 10% 8,
    20% 24, 30% 41, 40% 53, 50% 64, 60% 71, 70% 81, 80% 93, 90% 100, 100% 99. Mid-tones print
    10-15 points too dark and 80-100% merge. Yellow vanishes, cyan is faint, text on 50% and dark
    blue bands can't be read, thin grey and blue lines break up, photos are coarse.
  - **8-bit from Unidrv** (abandoned, see above). `*Color?: FALSE` at 8 bpp is rejected. Colour at
    any depth needs the printer's default DEVMODE set to colour (`Set-PrintConfiguration -Color
    $true`); when it is monochrome Unidrv picks the 1 bpp option.
  - **Custom halftone pattern** (WDK headers, `minidrv.h`, `winddi.h`): `RC_HTPATTERN` is
    resource type 264; a pattern is `HTNumPatterns` x (w*h rounded up to 4) bytes, sizes 4 to
    256; each byte is an additive-intensity threshold, 0 = always black, 1-255 the grey levels.
    But GDI scales a pattern so its largest cell is 255 (Windows Sandbox, grey swatches printed to
    file in black-and-white mode): a uniform pattern, whatever its value, prints only pure black.
    16 x 16 with every cell T but one at 255 gives a clean cut: T 16 -> greys up to 212 black,
    24 -> 197, 32 -> 183, 40 -> 170, 48 -> 158, 56 -> 147, 64 -> 136, 96 -> 100. The driver uses
    T = 32. The Halftone option is slot 6 of Unidrv's private DEVMODE (UNIDRVEXTRA + 48 + 2 x slot;
    slot 5 is ColorMode), which is how a script picks it without the UI.
    The rejected alternative is a rendering plug-in (`IPrintOemUni::ImageProcessing`, a C++ COM
    DLL), which sees the page before halftoning.
- **#3 192 x 96 dpi.** Done (device-fonts). Bench, 2026-12-18 (`--density-test`, scanned): the
  head fires horizontally adjacent dots at 192 dpi. The 192 solid bar is about 40% darker than
  192 1-on/1-off, which matches 96 solid. A 1200 dpi scan of the same page: along the line the
  dots repeat every 6.25 px (exactly 192 dpi) and the 192 solid bar is nearly flat, so the dots
  merge. In 96 dpi mode only, each 16-row bar showed a pale row after row 8.
- **#8 96 dpi row.** Row test (bench, 2026-12-19, raw job of 48-row staircases, one step per
  row, 1200 dpi scan): in low density (`ESC*r640S`) rows 8, 20, 32 and 44 of a raster block,
  the 9th of every 12-row pass counted from the block's start, print with about a third of the
  ink and about half a row low. Every other row prints normally and in place, so no data is lost
  or shifted. 52-byte and 80-byte rows behave the same, so the 1 KB buffer isn't involved. In
  high density the same rows print normally. So graphics go down in 12-row passes, and the 9th
  nozzle position misbehaves only at 96 dpi. The bridge no longer offers 96 dpi.

## Bench checklist for this build

1. ~~`--density-test`~~ Done 2026-12-18 (see #3 above).
2. ~~The Windows test page~~ Done 2026-12-18: full width, nothing cut off (the title rule ends
   0.88 in from the right perforation, just inside the line), black Segoe UI text solid and
   legible.
   ~~Mixed text and graphics, TrueType substitution~~ Done 2026-12-18 (a GDI page, scanned):
   Courier New, Consolas and Lucida Console print in ThinkJet 12cpi, in column with it; all four
   pitches print; printer text lines up with the graphics around it. Text over a grey fill is
   hard to read (#2).
3. ~~Reprint the E4419B test record with "Fit to printable area"~~ Done 2026-12-18: with "Fit"
   everything prints (company name, title, PASS badge and column, footer); at 100% it's cropped
   as in October. Black text is solid; coloured and grey text was still dithered (#2, fixed in
   1.0.0 and rechecked 2026-12-23).
- **#11 False "Error" in the queue.** Fixed in 1.0.1. How the Standard TCP/IP port monitor treats a
  RAW job (Windows Sandbox, 2026-12-23, real spooler, simulated slow printers):
  - A job it can't finish sending gets Error after 90 s. The printer's `txTimeout` doesn't matter.
  - After sending, it ends its side of the connection and keeps the job in the queue until the
    printer closes. If it hears nothing it drops the job after 120 s. If the printer sends
    something now and then (every 1 s or 30 s) it waits 300 s, then resets the connection. That
    matches `TcpAckTimeout`, a machine-wide setting, which the bridge reads but doesn't change.
  - Cancelling resets the connection, which only shows when the bridge sends something, up to 5 s
    later. Giving up at 300 s looks the same: only the time tells them apart (`JobReceiver`).
    Get this wrong and good pages over 300 s are thrown away.
  - Bench, 1.0.1, 2026-12-23: three jobs queued together (330 s, 99 s, 165 s of printing) printed in
    order; the queue, checked every second, never showed Error. The 330 s job left it at 300 s. Scans: all three
    pages whole, each on its own sheet. 1.1.0 is the same code as 1.0.1.
  - So a job can leave the queue while it still prints: judge it by
    `%ProgramData%\ThinkJetGpib\bridge.log`, not the queue.
- **Listen only printers** (1.2.0). The HP 5371A and Tektronix 2430A need the printer's Listen Always
  switch on. `ListenOnly` in bridge.ini (a checkbox in Setup, `/LISTENONLY=1`) only changes what
  follows a cancelled job: 160 NULs, to finish a cut-short graphics row, then `ESC E`, in place of a
  Device Clear to the printer's address. Writes still go to an address, which must be one that no
  instrument uses. Bench, 1.2.0-listenonly.1, 2026-12-31 (Tony): printing from Windows, a page after
  a cancelled one, and an instrument printing with the PC still connected all work.
