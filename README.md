# ThinkJetGpib

**A Windows printer driver for the HP 2225 ThinkJet on GPIB.** The ThinkJet shows up as an
ordinary Windows printer, so any app can print to it: Notepad, Word, a browser, a screen capture.
Text set in the printer's own fonts prints in them, and everything else prints as graphics. Jobs
go to the printer over the GPIB bus through NI-VISA.

It installs with a signed Setup program, and uninstalls cleanly from *Settings → Apps*.

```
App ──► Windows spooler ──► "HP 2225 ThinkJet (GPIB)" driver ──► RAW port 127.0.0.1:9100
                         (Unidrv + TJ2225.gpd + TJ2225.DLL fonts:         │
                          text, positions and graphics for each page)     ▼
                       HP 2225 ◄── GPIB0::5::INSTR ◄── NI-VISA ◄── ThinkJet GPIB Print Bridge (service)
                                                                   lays each page out in ThinkJet commands
```

## What it looks like

A full-colour test page, and the same page printed from Acrobat on an HP 2225A at 192 × 96 dpi, then
scanned. Coloured and grey text prints solid black, and shading becomes patterns of dots.

| Original | Printed on the ThinkJet |
|:---:|:---:|
| <img src="docs/images/test-page-original.png" alt="The test page as designed: coloured text, shaded bands, grey steps, colour swatches, lines, a table and a small picture" width="420"> | <img src="docs/images/test-page-thinkjet.jpg" alt="Scan of the same page printed by the ThinkJet in black dots" width="420"> |

A closer look at text on shading, and the grey steps:

| Original | Printed on the ThinkJet |
|:---:|:---:|
| <img src="docs/images/test-page-detail-original.png" alt="Detail of the original: text on 5% to 50% grey and dark blue bands, above grey steps from 0% to 50%" width="420"> | <img src="docs/images/test-page-detail-thinkjet.jpg" alt="The same detail scanned from the print: every line of text is readable and the steps darken evenly" width="420"> |

## Requirements

- 64-bit (x64) Windows 10 or 11
- NI-VISA and NI-488.2, plus a GPIB interface NI-VISA can reach. Developed with an NI
  GPIB-ENET/1000.
- An HP 2225 ThinkJet with the HP-IB interface, at a known primary address (the default here is 5),
  or set to [listen only](#listen-only-printers)

No .NET runtime is needed. The installer is self-contained.

## Install

1. Download `ThinkJetGpib-Setup-<version>.exe` from [Releases](../../releases), or [build it](#build).
2. Run it and accept the UAC prompt. Setup stops with a link to NI's downloads if NI-VISA isn't
   installed.
3. Enter the printer's GPIB address, and tick the box if the printer is set to
   [listen only](#listen-only-printers). Choose whether to print a Windows test page at the end.

Setup then:

- **Installs the driver's font file (TJ2225.DLL)**, Authenticode-signed when Setup was built,
  then **builds and signs the driver catalog on your PC.** It uses the WDK's Inf2Cat if that's installed, otherwise `New-FileCatalog`. It
  signs with a certificate it creates on the spot. Only the public certificate is trusted
  (LocalMachine *Root* and *TrustedPublisher*). The private key is deleted right after signing,
  so the certificate can't sign anything else.
- **Installs the driver**, a Standard TCP/IP RAW port to `127.0.0.1:9100`, and a printer named
  **HP 2225 ThinkJet**.
- **Installs and starts the *ThinkJet GPIB Print Bridge* service.** It starts automatically, runs
  as LocalSystem, and restarts itself on failure.
- **Registers an entry in Settings → Apps → Installed apps.**

Running setup again upgrades in place and offers the address and listen only setting already in use.

Setup writes what it did to `%ProgramData%\ThinkJetGpib\setup.log`. If it can't set up the
printer, it says so and shows the end of that log.

Unattended install (exit code 10 means the files were installed but the printer could not be set
up; see `setup.log`):

```
ThinkJetGpib-Setup-0.1.0.exe /VERYSILENT /SUPPRESSMSGBOXES /ADDRESS=5 /MERGETASKS="!testpage"
```

Add `/LISTENONLY=1` if the printer is set to listen only.

## Listen only printers

Some instruments print straight to the ThinkJet and need its **Listen Always** switch on (the
HP 5371A and Tektronix 2430A, for example). The printer then ignores its address switches and prints
all data sent on the bus. To print from Windows as well, without changing the switch each time:

- Tick **The printer is set to listen only** in Setup, or set `ListenOnly=true` in `bridge.ini` and
  restart the service.
- Enter a GPIB address that **no instrument on the bus uses**. The printer doesn't need it, but the PC
  has to send to some address, and an instrument there would receive the print data too.
- Don't use the bus for anything else while a page prints. The printer also prints whatever the PC
  and the instruments send each other.

When you cancel a job in this mode, the bridge resets the printer with `ESC E` instead of a Device
Clear. The printer first prints what it already has in its buffer. The printer reads its switches only
when it's turned on, so turn it off and on after changing one.

## Loading paper

The printer can't sense the perforations. Top of form is wherever the paper is when you switch
the printer on or press the blue button. Use the line feed button to bring a perforation **just
above the pinch rollers**, then press the blue button (2225A Reference Manual, p. 1-16). The
driver expects this: the first row prints 0.69 in (17.5 mm) below the perforation.

On Letter, Windows then gets the printable area the printer really has: 6.67 × 10.0 in, with
margins of 0.97 in on the left, 0.87 in on the right, 0.69 in at the top and 0.31 in at the
bottom.

## Colour, grey and shading

The ThinkJet prints only black dots, so anything that isn't black has to be turned into a pattern
of dots. There are two ways, chosen in the printer's **Printing Preferences**:

- **Colour (the default).** Windows sends the page in colour and the bridge does the shading
  itself (`Halftoner.cs`). Text, lines and table rules in any colour or grey print **solid
  black**. Fills, bands and pictures are shaded, with white space kept round any text on them.
  `DotGain` in `bridge.ini` makes the shading lighter or darker (1.0 to 4.0, default 1.5; higher
  is lighter).
- **Black and white.** Windows dithers the page itself, and coloured and grey text prints as faint
  dots. Under **Advanced → Dithering**, **Solid black, no shading** turns dithering off:
  everything as dark as about 28% grey or darker prints solid black, and everything lighter prints
  white. Text stays sharp, but fills and pictures are lost.

If coloured text prints faint, check the colour setting in the program's print dialog: some
programs choose black and white themselves. (Acrobat's *Print in grayscale* makes no difference:
its jobs are the same either way.)

## Uninstall

Use **Settings → Apps → ThinkJet GPIB Printer (HP 2225) → Uninstall**, or run:

```
"C:\Program Files (x86)\ThinkJetGpib\unins000.exe" /VERYSILENT
```

This removes the service, the printer, the port, the driver and every copy of its package in the
driver store, the signing certificate, the settings, and the install folder.

## How it works

### The driver (`driver/`)

`TJ2225.gpd` is a **Unidrv minidriver**, a text description of the printer for Windows' built-in
universal printer driver. It gives Windows four **printer fonts**, one per ThinkJet pitch:

| Font | Pitch | Characters per line |
| --- | --- | --- |
| ThinkJet 12cpi | normal | 80 |
| ThinkJet 21.3cpi | compressed | 142 |
| ThinkJet 6cpi | expanded | 40 |
| ThinkJet 10.7cpi | expanded-compressed | 71 |

All four can be bold and underlined. Windows lists them as 9 pt fonts; single-spaced, they print
at the printer's 6 lines per inch. Courier New, Consolas and Lucida Console print in ThinkJet
12cpi. Everything else (other fonts, pictures, lines) is rendered to a bitmap at 192 × 192 dpi:
red, green and blue for each dot in colour mode, which the bridge shades, or one bit per dot in black
and white (see [Colour, grey and shading](#colour-grey-and-shading)). The bridge merges each
pair of rows, so it prints on the ThinkJet's high-density grid of 192 dpi across by 96 dpi down.
Windows sees square pixels, because many applications size pictures by the horizontal resolution
alone and would stretch them on a 192 × 96 dpi printer. The print line is 1280 dots (6.67 in)
wide.

The fonts' metrics (UFM files), the Unicode to Roman-8 table (GTT) and the "Solid black"
halftone pattern are in `TJ2225.DLL`, a resource-only DLL that the build generates
(`src/ThinkJetGpib/Driver/`, `packaging/FontDll/`), so the project needs no C toolchain. The build
signs it: Smart App Control and other application control policies block an unsigned driver DLL,
and then nothing prints. `TJ2225.inf` is a package-aware INF that depends on the inbox Unidrv
core driver.

The ThinkJet can only feed paper forward, and it has no command that moves the head across the
line, so the driver doesn't talk to it directly. For each page it sends absolute positions, text
and graphics rows in a small PCL-style language (described at the top of `TJ2225.gpd`), and the
bridge turns that into ThinkJet commands.

### The bridge (`src/ThinkJetGpib/Bridge/`)

A small Windows service listens on **loopback only** (`127.0.0.1:9100`). It forwards each job to
the printer through the NI-VISA C API (`visa32.dll`):

- **Page layout.** Jobs from the driver start with a signature. The bridge collects each page and
  prints it top to bottom (`LayoutParser.cs`, `PageRenderer.cs`):
  - down the page with line feeds and empty graphics rows (`ESC*b0W`, 1/96 in each);
  - across the line, from a carriage return, with spaces in a mix of pitches. A space advances
    exactly one character in every pitch, so this reaches any position to within half a dot;
  - text before the graphics that overlap it, since graphics sent after text print over it,
    starting at the top of the text's 12-row cell.

  Any other job, such as a file sent with `--print-file`, goes to the printer unchanged.
- **Shading.** In colour mode each graphics row arrives in true colour (24 bits per dot). The
  bridge compares each dot with the commonest shade around it: thin features that stand out
  (text, lines) print solid with white space beside them, white text on a dark area stays white,
  and the rest is error-diffused onto the printer's grid (`Halftoner.cs`). The mode must not be
  8-bit: Unidrv's 8-bit palette has white at index 0, where Windows' raster operations expect
  black, so text drawn through a mask (as Acrobat draws most embedded fonts) comes out inverted.
- **Queueing.** Every job is received as soon as Windows sends it (`JobReceiver.cs`), into a
  temporary file, and jobs print one at a time in order. A job that Windows can't finish sending
  shows "Error" after 90 s, although nothing is wrong. While a job waits or prints, the bridge
  sends Windows a byte every second, which keeps the job in the Windows queue for up to 5 minutes
  after it was sent.
- **Chunks.** It writes 1 KB at a time, with EOI asserted only on the job's last byte.
- **Printer not ready.** If the printer is out of paper or offline, or the GPIB interface is
  unreachable, the job is **held, not failed**. The bridge retries every 3 s from the exact byte
  it reached, so the page continues cleanly once the printer is ready.
- **Cancelled jobs.** Cancelling a job in Windows makes the bridge drop it, within a few seconds. If
  it was printing, the bridge sends a Device Clear: the printer stops, empties its buffer and
  feeds the rest of the page out. A job that has left the Windows queue (see Queueing) can't be
  cancelled there: restart the "ThinkJet GPIB Print Bridge" service, which drops every job it
  holds.

The process is 32-bit, to match the 32-bit NI-VISA .NET stack this was developed alongside.
Calling the C API directly means there are no VISA.NET assembly versions to track.

### The installer (`packaging/`, `src/ThinkJetGpib/Setup/`)

Setup is built with [Inno Setup](https://jrsoftware.org/isinfo.php) (`packaging/ThinkJetGpib.iss`).
It copies `ThinkJetGpib.exe` to `Program Files (x86)\ThinkJetGpib`, then runs
`ThinkJetGpib.exe --configure`, which does the Windows configuration. Uninstalling runs
`ThinkJetGpib.exe --unconfigure` before removing the files.

The bridge and the configuration code are the same single-file .NET exe. The driver files and the
PowerShell scripts that do the configuration (`Scripts/install.ps1`, `uninstall.ps1`) are
embedded in it as resources. `--configure` extracts them next to the exe. To change the address
or rebuild the printer without Setup, run `ThinkJetGpib.exe --configure` from an elevated prompt.

## Settings and logs

| File | Purpose |
| --- | --- |
| `%ProgramData%\ThinkJetGpib\bridge.ini` | VISA resource, whether the printer is set to listen only (`ListenOnly`), TCP port, I/O timeout, chunk size, how dark shading prints (`DotGain`), and a folder to save a copy of every job in (`CaptureDir`). Restart the service after editing. |
| `%ProgramData%\ThinkJetGpib\bridge.log` | One line per job, plus waits and errors. Rolls over at 1 MB. |

## Troubleshooting

| Symptom | What to check |
| --- | --- |
| Job stays "Printing" and nothing comes out | `bridge.log`. The printer is probably off, offline or out of paper, or the GPIB interface is unreachable. The job resumes when the printer is ready. |
| A long page leaves the Windows queue before it finishes | Normal. Windows stops waiting 5 minutes after sending a job. The bridge has all of it and keeps printing; `bridge.log` gets a line when it's done. |
| Setup fails at `pnputil` or `Add-PrinterDriver` | `%ProgramData%\ThinkJetGpib\setup.log` has the details. Install the Windows Driver Kit so setup uses Inf2Cat, then run setup again. *Windows protected print mode* blocks all third-party drivers. Setup reports it if it's on. |
| Pages start too high or too low, or print across the perforation | Set top of form again with the perforation just above the pinch rollers (see [Loading paper](#loading-paper)). |
| A4 pages drift down the paper | The 2225's form feed uses its own form length (11 in by default). Set the printer's form length to A4, or print on Letter. |
| Test the bus without Windows printing | Stop the service, then run `ThinkJetGpib.exe --print-file job.prn` (raw bytes straight to the printer) or `ThinkJetGpib.exe --console` (the bridge in a window, logging to the console). |
| See exactly what Windows sends | Set `CaptureDir=` in `bridge.ini` and restart the service; each job is saved as it arrives. `ThinkJetGpib.exe --translate job.prn out.prn` writes the ThinkJet commands the bridge makes from it, and `--print-file job.prn` prints it. |
| Text or tables are cut off at the left and right edges | The print line is 6.67 in, so Windows reports margins of about 0.9 in at each side on Letter. Print wide documents with the app's "Fit to printable area" or "Shrink oversized pages" option (Acrobat, Edge, Chrome). |
| Coloured or grey text prints as faint dots | The job was printed in black and white. Choose colour in the print dialog, or **Solid black, no shading** (see [Colour, grey and shading](#colour-grey-and-shading)). |
| Nothing prints, and programs report a printer error | With Smart App Control or another application control policy on, the driver's `TJ2225.DLL` must be signed. Install a release Setup, not one built without a signing script. |
| Compare 96 and 192 dpi graphics on paper | Stop the service, then run `ThinkJetGpib.exe --density-test`. It prints solid, 1-on/1-off, 2-on/2-off and single-dot bars at both densities. |

## Build

You need the .NET 10 SDK and Inno Setup 6 (`winget install JRSoftware.InnoSetup`).

```powershell
packaging\Build-Installer.ps1                       # version from the .csproj
packaging\Build-Installer.ps1 -Version 0.2.0 -SignScript C:\path\to\Sign-Files.ps1
```

It runs the tests, publishes `ThinkJetGpib.exe` (self-contained, single file, trimmed), and
compiles `dist\ThinkJetGpib-Setup-<version>.exe`, about 6 MB.

**Signing.** With `-SignScript`, or `THINKJETGPIB_SIGN_SCRIPT` set, the driver's `TJ2225.DLL`,
`ThinkJetGpib.exe`, Setup and its uninstaller are Authenticode-signed with that script. It is
given the file paths, and must sign and timestamp them. The signing account and tools stay
outside this repository. The build checks every signature and fails if one isn't valid. Without
a script the build is unsigned, and warns. (The driver catalog is a different matter: Setup still
builds and signs it on the target PC, as described above.)

**Testing the installer.** `packaging\Invoke-SandboxTest.ps1` runs the newest `dist` Setup in a
throwaway Windows Sandbox (no window, about 6 minutes). It checks that Setup stops without NI-VISA,
then installs with a stand-in `visa32.dll`, upgrades in place with a new address, and uninstalls,
checking the driver, port, printer, service and certificates at each step. The sandbox enforces
application control, so it also checks that the driver DLL is signed and that a program can print
(to a file). It also prints through
the real Windows queue to a slow stand-in printer (`packaging/FakeVisa`, built with Visual C++):
jobs waiting behind a long page, a cancelled job, and a job sent while paper is out. Before a
release, `-PageSeconds 330` makes the page outlast Windows' 5-minute wait.

## Project layout

```
driver/               TJ2225.gpd (Unidrv minidriver), TJ2225.inf
packaging/            Inno Setup script, Build-Installer.ps1, Sign-OwnFiles.ps1, FontDll (writes TJ2225.DLL)
src/ThinkJetGpib/
  Bridge/             VISA P/Invoke, job pump, page layout, shading, TCP server, Windows service, config, log
  Driver/             font metrics (UFM, GTT), the halftone pattern, and the resource DLL that holds them
  Printer/            the ThinkJet's pitches, commands and Roman-8 character set
  Setup/              --configure / --unconfigure (Windows configuration)
  Scripts/            install.ps1, uninstall.ps1 (embedded in the exe)
  Program.cs          command-line modes
tests/                unit tests: job pump, settings, page layout (checked against a model of the
                      printer), shading, font files (run anywhere, no hardware)
```

## Notes

- Microsoft's direction for new printers is the IPP class driver plus Print Support Apps. A
  GPD/Unidrv driver like this one still installs and works locally. It just isn't distributed
  through Windows Update.
- The printer's fonts only print across the paper, so landscape pages print entirely as graphics.
- Characters that the printer's Roman-8 set lacks print as the closest one it has (curly quotes
  as straight ones, for example) or as `?`. Text set in a TrueType font prints exactly as on
  screen, as graphics.

## License

[MIT](LICENSE) © 2026 Tony Goodhew
