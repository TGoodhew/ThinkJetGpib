<#
  Runs inside Windows Sandbox, started by packaging\Invoke-SandboxTest.ps1, as SYSTEM.
  C:\Installer holds Setup and this script (read-only); C:\Results is written back to the host.

  1. Without NI-VISA, Setup must stop and install nothing.
  2. With a stand-in visa32.dll (a renamed 32-bit Windows DLL: it loads, but has no VISA functions, so
     opening the printer only warns), a silent install must set up the driver, port, printer, service
     and certificate.
  3. Running Setup again with another address must upgrade in place.
  4. With a slow stand-in printer (packaging\FakeVisa), jobs waiting behind a long page must never show
     Error, and must print in order; a cancelled job must stop; a job must wait while paper is out.
  5. Uninstalling must leave nothing behind.
  Writes C:\Results\summary.txt (one PASS/FAIL line per check), then shuts the sandbox down.
#>
$ErrorActionPreference = 'Continue'
$results = 'C:\Results'
Start-Transcript -Path "$results\transcript.txt" -Force | Out-Null
$checks = New-Object System.Collections.Generic.List[string]
$failed = 0
function Check([string] $name, [bool] $ok, [string] $detail = '') {
    $line = '{0}  {1}{2}' -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $name, $(if ($detail) { "  ($detail)" } else { '' })
    $script:checks.Add($line); Write-Host $line
    if (-not $ok) { $script:failed++ }
}
function Run-Setup([string] $arguments, [string] $log) {
    $p = Start-Process -FilePath $setup -ArgumentList "$arguments /LOG=`"$results\$log`"" -Wait -PassThru
    return $p.ExitCode
}
# Prints a small page through the driver to a file, as an application would.
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class PrintCheck
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DOCINFO { public int cbSize; public string lpszDocName; public string lpszOutput; public string lpszDatatype; public int fwType; }
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateDC(string drv, string dev, string port, IntPtr dm);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern int StartDoc(IntPtr dc, ref DOCINFO di);
    [DllImport("gdi32.dll")] static extern int EndDoc(IntPtr dc);
    [DllImport("gdi32.dll")] static extern int StartPage(IntPtr dc);
    [DllImport("gdi32.dll")] static extern int EndPage(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool PatBlt(IntPtr dc, int x, int y, int w, int h, uint rop);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateBitmap(int w, int h, uint planes, uint bpp, byte[] bits);
    [DllImport("gdi32.dll")] static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dc, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] static extern int StretchDIBits(IntPtr dc, int xd, int yd, int wd, int hd, int xs, int ys, int ws, int hs, byte[] bits, byte[] bmi, uint usage, uint rop);

    // Below the black square: a blue (21, 101, 192) shape painted through a mask, the way Acrobat draws
    // embedded fonts (64 x 32 at 0, 256; the shape is the middle 32 x 16), and a 64 x 32 picture of one
    // colour (200, 100, 50) at 96, 256.
    static void DrawMaskAndPicture(IntPtr dc)
    {
        var mask = new byte[8 * 32];
        for (int y = 0; y < 32; y++) for (int x = 0; x < 8; x++) mask[y * 8 + x] = (byte)(y >= 8 && y < 24 && x >= 2 && x < 6 ? 0 : 255);
        IntPtr mem = CreateCompatibleDC(dc), bmp = CreateBitmap(64, 32, 1, 1, mask), brush = CreateSolidBrush(0xC06515);
        IntPtr oldBmp = SelectObject(mem, bmp), oldBrush = SelectObject(dc, brush);
        BitBlt(dc, 0, 256, 64, 32, mem, 0, 0, 0x00B8074A); // PSDPxax: the brush where the mask is black
        SelectObject(dc, oldBrush); SelectObject(mem, oldBmp);
        DeleteObject(brush); DeleteObject(bmp); DeleteDC(mem);

        var header = new byte[40]; header[0] = 40; header[4] = 64; header[8] = 32; header[12] = 1; header[14] = 24;
        var bits = new byte[64 * 3 * 32];
        for (int i = 0; i < bits.Length; i += 3) { bits[i] = 50; bits[i + 1] = 100; bits[i + 2] = 200; }
        StretchDIBits(dc, 96, 256, 64, 32, 0, 0, 64, 32, bits, header, 0, 0x00CC0020);
    }

    // The colour the driver sent for one dot of the page, "r,g,b", or "blank" where it sent nothing.
    public static string Dot(string file, int px, int py)
    {
        byte[] d = System.IO.File.ReadAllBytes(file);
        int y = 0;
        for (int i = 0; i + 3 < d.Length; )
        {
            if (d[i] != 0x1B || d[i + 1] != (byte)'*') { i++; continue; }
            int j = i + 3, v = 0;
            while (j < d.Length && d[j] >= (byte)'0' && d[j] <= (byte)'9') v = v * 10 + d[j++] - '0';
            if (j >= d.Length) break;
            char group = (char)d[i + 2], param = (char)d[j++];
            if (group == 'p' && param == 'Y') y = v;
            if (group == 'b' && param == 'W')
            {
                if (y == py && 3 * px + 2 < v) return d[j + 3 * px] + "," + d[j + 3 * px + 1] + "," + d[j + 3 * px + 2];
                y++; j += v;
            }
            i = j;
        }
        return "blank";
    }
    public static string ToFile(string printer, string output)
    {
        IntPtr dc = CreateDC("WINSPOOL", printer, null, IntPtr.Zero);
        if (dc == IntPtr.Zero) return "CreateDC failed, error " + Marshal.GetLastWin32Error();
        try
        {
            var di = new DOCINFO { cbSize = Marshal.SizeOf(typeof(DOCINFO)), lpszDocName = "ThinkJetGpib print check", lpszOutput = output };
            if (StartDoc(dc, ref di) <= 0) return "StartDoc failed, error " + Marshal.GetLastWin32Error();
            StartPage(dc); PatBlt(dc, 0, 0, 192, 192, 0x00000042); DrawMaskAndPicture(dc); EndPage(dc); EndDoc(dc);
            return "printed";
        }
        finally { DeleteDC(dc); }
    }
}
"@
# Sends text to a printer's queue unchanged, as one RAW job.
Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
public static class RawPrint
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DOC_INFO_1 { public string pDocName; public string pOutputFile; public string pDatatype; }
    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool OpenPrinter(string name, out IntPtr h, IntPtr defaults);
    [DllImport("winspool.drv")] static extern bool ClosePrinter(IntPtr h);
    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)] static extern int StartDocPrinter(IntPtr h, int level, ref DOC_INFO_1 di);
    [DllImport("winspool.drv", SetLastError = true)] static extern bool WritePrinter(IntPtr h, byte[] data, int count, out int written);
    [DllImport("winspool.drv", SetLastError = true)] static extern bool EndDocPrinter(IntPtr h);
    public static void Send(string printer, string name, string text)
    {
        IntPtr h; int written;
        byte[] data = System.Text.Encoding.ASCII.GetBytes(text);
        if (!OpenPrinter(printer, out h, IntPtr.Zero)) throw new Win32Exception();
        try
        {
            var di = new DOC_INFO_1 { pDocName = name, pDatatype = "RAW" };
            if (StartDocPrinter(h, 1, ref di) == 0) throw new Win32Exception();
            if (!WritePrinter(h, data, data.Length, out written) || !EndDocPrinter(h)) throw new Win32Exception();
        }
        finally { ClosePrinter(h); }
    }
}
"@
$setup = (Get-ChildItem C:\Installer -Filter 'ThinkJetGpib-Setup-*.exe' | Select-Object -First 1).FullName
$app = "${env:ProgramFiles(x86)}\ThinkJetGpib"
$data = "$env:ProgramData\ThinkJetGpib"
$arp = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\{13490F82-A56B-4398-9E85-05D39FB89E2C}_is1'
$silent = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART'

try {
    Check 'setup is signed' ((Get-AuthenticodeSignature $setup).Status -eq 'Valid') (Get-AuthenticodeSignature $setup).Status

    # ---- 1. no NI-VISA: setup stops and leaves nothing
    $code = Run-Setup "$silent /ADDRESS=7 /MERGETASKS=`"!testpage`"" 'setup-novisa.log'
    Check 'no VISA: setup exits non-zero' ($code -ne 0) "exit $code"
    Check 'no VISA: nothing installed' (-not (Test-Path $app) -and -not (Test-Path $arp))

    # ---- 2. a stand-in visa32.dll: any 32-bit DLL makes LoadLibrary succeed; viOpen* are missing, so
    #         opening the resource fails, which setup only warns about.
    Copy-Item "$env:windir\SysWOW64\version.dll" "$env:windir\SysWOW64\visa32.dll"

    $code = Run-Setup "$silent /ADDRESS=7 /LISTENONLY=1 /MERGETASKS=`"!testpage`"" 'setup-install.log'
    Check 'install: exit 0' ($code -eq 0) "exit $code"
    Check 'install: exe is signed' ((Get-AuthenticodeSignature "$app\ThinkJetGpib.exe").Status -eq 'Valid')
    Check 'install: Settings > Apps entry' (Test-Path $arp)
    Check 'install: printer' ([bool](Get-Printer -Name 'HP 2225 ThinkJet' -ErrorAction SilentlyContinue))
    Check 'install: driver' ([bool](Get-PrinterDriver -Name 'HP 2225 ThinkJet (GPIB)' -ErrorAction SilentlyContinue))
    $files = @((Get-PrinterDriver -Name 'HP 2225 ThinkJet (GPIB)' -ErrorAction SilentlyContinue).DependentFiles)
    $inSpool = Test-Path "$env:windir\System32\spool\drivers\x64\3\TJ2225.DLL"
    Check 'install: driver has its font DLL (TJ2225.DLL)' ([bool]($files | Where-Object { $_ -like '*\TJ2225.DLL' }) -or $inSpool) "dependent: $([bool]($files -like '*TJ2225.DLL')), in spool folder: $inSpool"
    # The sandbox enforces application control: an unsigned TJ2225.DLL makes CreateDC fail (error 4551),
    # as it would on a PC with Smart App Control, and nothing prints.
    $spoolDll = "$env:windir\System32\spool\drivers\x64\3\TJ2225.DLL"
    Check 'install: font DLL is signed' ((Get-AuthenticodeSignature $spoolDll).Status -eq 'Valid') (Get-AuthenticodeSignature $spoolDll).Status
    $printed = [PrintCheck]::ToFile('HP 2225 ThinkJet', "$results\print-check.prn")
    # The spooler writes the file after EndDoc returns.
    foreach ($i in 1..20) { if ((Test-Path "$results\print-check.prn") -and (Get-Item "$results\print-check.prn").Length -gt 0) { break }; Start-Sleep -Seconds 1 }
    $job = if (Test-Path "$results\print-check.prn") { Get-Content "$results\print-check.prn" -Raw } else { '' }
    Check 'install: an application can print (to a file)' ($printed -eq 'printed' -and $job -match 'TJLAYOUT') "$printed, $($job.Length) bytes"
    if ($job) {
        # Colour mode (issue #2): in 8-bit colour the shape and its background came out swapped.
        $prn = "$results\print-check.prn"
        Check 'install: colour is the default, sent as true colour' ($job.Contains("$([char]27)*t24G"))
        $in = [PrintCheck]::Dot($prn, 32, 272); $out = [PrintCheck]::Dot($prn, 4, 272)
        Check 'install: a shape drawn through a mask has its own colour' ($in -eq '21,101,192') $in
        Check 'install: the background of the mask stays white' ($out -in '255,255,255', 'blank') $out
        $picture = [PrintCheck]::Dot($prn, 128, 272)
        Check 'install: a picture keeps its colour' ($picture -eq '200,100,50') $picture
    }
    Check 'install: port' ([bool](Get-PrinterPort -Name 'ThinkJetGpib_127.0.0.1_9100' -ErrorAction SilentlyContinue))
    $svc = Get-Service ThinkJetGpib -ErrorAction SilentlyContinue
    Check 'install: service running' ($svc -and $svc.Status -eq 'Running') "$($svc.Status)"
    $svcPath = (Get-CimInstance Win32_Service -Filter "Name='ThinkJetGpib'").PathName
    Check 'install: service runs the installed exe' ($svcPath -like "*$app\ThinkJetGpib.exe*") $svcPath
    Check 'install: bridge.ini has address 7' ((Get-Content "$data\bridge.ini" -Raw) -match 'Resource=GPIB0::7::INSTR')
    Check 'install: bridge.ini has listen only on' ((Get-Content "$data\bridge.ini" -Raw) -match 'ListenOnly=true')
    Check 'install: setup.log written' (Test-Path "$data\setup.log")
    Check 'install: warning about the resource in setup.log' ((Get-Content "$data\setup.log" -Raw) -match 'Warning: Could not open')
    Check 'install: no legacy ARP key' (-not (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ThinkJetGpib'))
    $client = New-Object System.Net.Sockets.TcpClient
    try { $client.Connect('127.0.0.1', 9100); $listening = $true } catch { $listening = $false } finally { $client.Dispose() }
    Check 'install: bridge listening on 9100' $listening
    $certs = @(Get-ChildItem Cert:\LocalMachine\Root, Cert:\LocalMachine\TrustedPublisher | Where-Object Subject -like '*ThinkJetGpib*')
    Check 'install: local driver cert trusted (Root + TrustedPublisher)' ($certs.Count -eq 2) "$($certs.Count)"
    Check 'install: no private key left' (-not (Get-ChildItem Cert:\LocalMachine\My | Where-Object Subject -like '*ThinkJetGpib*'))

    # ---- 3. upgrade in place with a new address (the service holds the exe open)
    $code = Run-Setup "$silent /ADDRESS=8 /LISTENONLY=0 /MERGETASKS=`"!testpage`"" 'setup-upgrade.log'
    Check 'upgrade: exit 0' ($code -eq 0) "exit $code"
    Check 'upgrade: bridge.ini has address 8' ((Get-Content "$data\bridge.ini" -Raw) -match 'Resource=GPIB0::8::INSTR')
    Check 'upgrade: bridge.ini has listen only off' ((Get-Content "$data\bridge.ini" -Raw) -match 'ListenOnly=false')
    $svc = Get-Service ThinkJetGpib -ErrorAction SilentlyContinue
    Check 'upgrade: service running' ($svc -and $svc.Status -eq 'Running') "$($svc.Status)"
    Check 'upgrade: printer' ([bool](Get-Printer -Name 'HP 2225 ThinkJet' -ErrorAction SilentlyContinue))
    $certs = @(Get-ChildItem Cert:\LocalMachine\Root, Cert:\LocalMachine\TrustedPublisher | Where-Object Subject -like '*ThinkJetGpib*')
    Check 'upgrade: old cert replaced, one pair left' ($certs.Count -eq 2) "$($certs.Count)"
    $pkgs = @((& pnputil /enum-drivers) | Select-String -Pattern ':\s*tj2225\.inf\s*$')
    Check 'upgrade: one driver package in the store' ($pkgs.Count -eq 1) "$($pkgs.Count)"

    # ---- 4. the print queue (issue #11), with raw jobs through the real spooler
    $queue = 'HP 2225 ThinkJet'
    $printedFile = "$results\printed.bin"
    function Printed {
        if (-not (Test-Path $printedFile)) { return '' }
        # Shared, so that it never gets in the stand-in printer's way.
        $file = New-Object IO.FileStream($printedFile, 'Open', 'Read', 'ReadWrite, Delete')
        try { (New-Object IO.StreamReader($file, [Text.Encoding]::ASCII)).ReadToEnd() } finally { $file.Dispose() }
    }
    function Wait-For([scriptblock] $condition, [int] $seconds) {
        $until = (Get-Date).AddSeconds($seconds)
        while ((Get-Date) -lt $until) { if (& $condition) { return $true }; Start-Sleep -Milliseconds 500 }
        return [bool](& $condition)
    }
    Stop-Service ThinkJetGpib -Force
    Copy-Item C:\Installer\fake-visa32.dll "$env:windir\SysWOW64\visa32.dll" -Force
    Set-Content "$results\fake-ms.txt" 1000   # a second for each 1 KB
    Start-Service ThinkJetGpib
    $pageSeconds = [int](Get-Content C:\Installer\page-seconds.txt)

    [RawPrint]::Send($queue, 'cancelled', ('x' * 200KB))
    [RawPrint]::Send($queue, 'after', '[4]')
    if (-not (Wait-For { Printed } 20)) { Copy-Item "$data\bridge.log" "$results\bridge.log"; throw 'Nothing reached the stand-in printer; see bridge.log' }
    $started = Wait-For { (Printed).Length -ge 3KB } 30
    Get-PrintJob -PrinterName $queue | Where-Object DocumentName -eq 'cancelled' | Remove-PrintJob
    $next = Wait-For { (Printed).EndsWith('[4]') } 30
    $text = Printed
    Check 'queue: a cancelled job stops, the printer is cleared, and the next job prints' ($started -and $next -and $text -match '^x+<CLEAR>\[4\]$' -and $text.Length -lt 40KB) "$($text.Length) bytes"

    Remove-Item $printedFile
    Set-Content "$results\paper-out.txt" ''
    [RawPrint]::Send($queue, 'held', '[5]')
    Start-Sleep -Seconds 12
    $early = Printed
    Remove-Item "$results\paper-out.txt"
    $held = Wait-For { (Printed) -eq '[5]' } 20
    Check 'queue: a job sent while paper is out waits, then prints' ($early -eq '' -and $held) "before: '$early', after: '$(Printed)'"

    # Listen only: the printer isn't addressed, so a cancel must send a reset as data, not a Device Clear.
    Stop-Service ThinkJetGpib -Force
    (Get-Content "$data\bridge.ini") -replace '^ListenOnly=.*', 'ListenOnly=true' | Set-Content "$data\bridge.ini"
    Remove-Item $printedFile
    Start-Service ThinkJetGpib
    [RawPrint]::Send($queue, 'cancelled 2', ('x' * 200KB))
    [RawPrint]::Send($queue, 'after 2', '[6]')
    $started = Wait-For { (Printed).Length -ge 3KB } 30
    Get-PrintJob -PrinterName $queue | Where-Object DocumentName -eq 'cancelled 2' | Remove-PrintJob
    $next = Wait-For { (Printed).EndsWith('[6]') } 30
    $text = Printed
    Check 'queue: in listen only, a cancelled job is followed by a data reset and the next job' ($started -and $next -and $text -match '^x+\x00{160}\x1bE\[6\]$' -and $text.Length -lt 40KB) "$($text.Length) bytes"

    Remove-Item $printedFile
    [RawPrint]::Send($queue, 'long page', '[1' + ('.' * ($pageSeconds * 1024 - 3)) + ']')
    [RawPrint]::Send($queue, 'second', '[2]')
    [RawPrint]::Send($queue, 'third', '[3]')
    $clock = [Diagnostics.Stopwatch]::StartNew(); $errors = @(); $last = ''
    while ($clock.Elapsed.TotalSeconds -lt $pageSeconds + 60) {
        $jobs = @(Get-PrintJob -PrinterName $queue -ErrorAction SilentlyContinue)
        $now = ($jobs | ForEach-Object { "$($_.DocumentName): $($_.JobStatus)" }) -join '; '
        if ($now -ne $last) { Write-Host ('{0,6:F1} s  {1}' -f $clock.Elapsed.TotalSeconds, $now); $last = $now }
        $errors += @($jobs | Where-Object { "$($_.JobStatus)" -match 'Error' } | ForEach-Object DocumentName)
        if ((Printed).EndsWith('[3]') -and -not $jobs) { break }
        Start-Sleep -Milliseconds 500
    }
    Check "queue: no Error behind a $pageSeconds s page" ($errors.Count -eq 0 -and $clock.Elapsed.TotalSeconds -ge $pageSeconds - 5) (($errors | Select-Object -Unique) -join ', ')
    $text = Printed
    Check 'queue: all three jobs print whole and in order' ($text -match '^\[1\.+\]\[2\]\[3\]$' -and $text.Length -eq $pageSeconds * 1024 + 6) "$($text.Length) bytes"
    Copy-Item "$data\bridge.log" "$results\bridge.log"

    # ---- 5. uninstall
    $uninstaller = "$app\unins000.exe"
    Start-Process $uninstaller -ArgumentList "$silent /LOG=`"$results\uninstall.log`"" -Wait
    # The uninstaller hands over to a copy of itself in %TEMP%; wait for that to finish too.
    foreach ($i in 1..120) { if (-not (Test-Path $arp) -and -not (Test-Path $app)) { break }; Start-Sleep -Seconds 1 }
    Check 'uninstall: Settings > Apps entry gone' (-not (Test-Path $arp))
    Check 'uninstall: install folder gone' (-not (Test-Path $app))
    Check 'uninstall: settings folder gone' (-not (Test-Path $data))
    Check 'uninstall: service gone' (-not (Get-Service ThinkJetGpib -ErrorAction SilentlyContinue))
    Check 'uninstall: printer gone' (-not (Get-Printer -Name 'HP 2225 ThinkJet' -ErrorAction SilentlyContinue))
    Check 'uninstall: port gone' (-not (Get-PrinterPort -Name 'ThinkJetGpib_127.0.0.1_9100' -ErrorAction SilentlyContinue))
    Check 'uninstall: driver gone' (-not (Get-PrinterDriver -Name 'HP 2225 ThinkJet (GPIB)' -ErrorAction SilentlyContinue))
    $pkgs = @((& pnputil /enum-drivers) | Select-String -Pattern ':\s*tj2225\.inf\s*$')
    Check 'uninstall: driver store clean' ($pkgs.Count -eq 0) "$($pkgs.Count)"
    Check 'uninstall: certs gone' (-not (Get-ChildItem Cert:\LocalMachine\Root, Cert:\LocalMachine\TrustedPublisher | Where-Object Subject -like '*ThinkJetGpib*'))
}
catch {
    Check "test script error: $($_.Exception.Message)" $false
}
finally {
    $checks.Add($(if ($failed) { "RESULT: $failed check(s) FAILED" } else { 'RESULT: all passed' }))
    $checks | Set-Content "$results\summary.txt"
    Stop-Transcript | Out-Null
    shutdown.exe /s /f /t 5
}
