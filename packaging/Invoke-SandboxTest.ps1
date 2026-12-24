<#
.SYNOPSIS
    Tests the installer in a throwaway Windows Sandbox: install, upgrade and uninstall (test-in-sandbox.ps1).

.DESCRIPTION
    Starts a sandbox from the command line, with no window, runs packaging\test-in-sandbox.ps1 inside it as
    SYSTEM, prints its summary and makes sure the sandbox is gone afterwards. The test needs no desktop
    session; on some PCs the sandbox's window never manages to log on, so it isn't opened.

    The sandbox sees a copy of Setup and the test script, taken when it starts (dist\sandbox\kit). Results
    land in dist\sandbox\results-<time>. Exits 0 when every check passed, 1 otherwise.

    Needs Windows Sandbox with its command line, wsb.exe (Windows 11 24H2 and later).

    The print queue checks need a stand-in visa32.dll (packaging\FakeVisa), compiled here with Visual C++.
    -PageSeconds is how long its slow page takes: over 90 s to catch the false Error of issue #11, and
    over 300 s, for a release, to see a page through after Windows stops waiting for it. The sandbox
    won't load an unsigned DLL, so the stand-in is signed with -SignScript, as Build-Installer.ps1 does;
    it stays in dist\sandbox.

.EXAMPLE
    ./packaging/Invoke-SandboxTest.ps1
.EXAMPLE
    ./packaging/Invoke-SandboxTest.ps1 -PageSeconds 330
#>
[CmdletBinding()]
param(
    [string] $Setup = (Get-ChildItem (Join-Path (Split-Path $PSScriptRoot -Parent) 'dist') -Filter 'ThinkJetGpib-Setup-*.exe' -ErrorAction SilentlyContinue |
                       Sort-Object LastWriteTime | Select-Object -Last 1).FullName,
    [int] $PageSeconds = 110,
    [string] $SignScript = $env:THINKJETGPIB_SIGN_SCRIPT,
    [int] $TimeoutMinutes = 20
)

$ErrorActionPreference = 'Stop'
if (-not $Setup -or -not (Test-Path $Setup)) { throw 'No Setup to test. Run packaging\Build-Installer.ps1 first, or pass -Setup.' }
if (-not (Get-Command wsb.exe -ErrorAction SilentlyContinue)) { throw 'wsb.exe was not found. Turn on Windows Sandbox (Windows 11 24H2 or later).' }

$root = Join-Path (Split-Path $PSScriptRoot -Parent) 'dist\sandbox'
$kit = Join-Path $root 'kit'
$results = Join-Path $root ('results-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Force $kit, $results | Out-Null
Get-ChildItem $kit -File | Remove-Item -Force
Copy-Item -LiteralPath $Setup, (Join-Path $PSScriptRoot 'test-in-sandbox.ps1') -Destination $kit
Set-Content -LiteralPath (Join-Path $kit 'page-seconds.txt') $PageSeconds

# The stand-in visa32.dll: 32-bit, no runtime DLLs needed.
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = if (Test-Path $vswhere) { & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath }
if (-not $vs) { throw 'Visual C++ was not found. The print queue checks need it to build packaging\FakeVisa.' }
$fake = Join-Path $root 'fake-visa'
New-Item -ItemType Directory -Force $fake | Out-Null
$source = Join-Path $PSScriptRoot 'FakeVisa'
$script = Join-Path $fake 'build.cmd'
Set-Content -LiteralPath $script @(
    "@call `"$vs\VC\Auxiliary\Build\vcvarsall.bat`" x64_x86 || exit /b 1"
    "@cl /nologo /O2 /MT /LD /D_CRT_SECURE_NO_WARNINGS `"/Fo$fake\\`" `"/Fe$fake\visa32.dll`" `"$source\visa32.c`" /link `"/DEF:$source\visa32.def`"")
$output = & cmd.exe /c $script 2>&1
if ($LASTEXITCODE -ne 0) { throw "Building the stand-in visa32.dll failed:`n$($output -join "`n")" }
if ($SignScript) {
    & $SignScript (Join-Path $fake 'visa32.dll') | Out-Null
    if ((Get-AuthenticodeSignature (Join-Path $fake 'visa32.dll')).Status -ne 'Valid') { throw 'Signing the stand-in visa32.dll failed.' }
}
else { Write-Warning 'No -SignScript: the sandbox may block the unsigned stand-in visa32.dll, and the queue checks then fail.' }
Copy-Item (Join-Path $fake 'visa32.dll') (Join-Path $kit 'fake-visa32.dll')

$config = @"
<Configuration>
  <MappedFolders>
    <MappedFolder><HostFolder>$kit</HostFolder><SandboxFolder>C:\Installer</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$results</HostFolder><SandboxFolder>C:\Results</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
  </MappedFolders>
  <Networking>Disable</Networking>
  <VGpu>Disable</VGpu>
</Configuration>
"@

$started = & wsb.exe start --config $config 2>&1 | Out-String
$id = [regex]::Match($started, '[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}').Value
if (-not $id) { throw "The sandbox did not start: $started" }
Write-Host "Sandbox ${id}: testing $(Split-Path $Setup -Leaf)"

try {
    $job = Start-Job {
        param($id)
        # Right after start the sandbox may not take commands yet.
        foreach ($i in 1..6) {
            $out = & wsb.exe exec --id $id -c 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\Installer\test-in-sandbox.ps1' -r System 2>&1 | Out-String
            if ($out -notmatch 'Failed to start') { return $out }
            Start-Sleep -Seconds 15
        }
        $out
    } -ArgumentList $id
    if (-not (Wait-Job $job -Timeout ($TimeoutMinutes * 60))) { Write-Warning "The test did not finish within $TimeoutMinutes minutes." }
    Receive-Job $job -ErrorAction SilentlyContinue | Out-Null
    Remove-Job $job -Force
}
finally {
    # The test shuts the sandbox down itself; this is for when it didn't get that far.
    if ((& wsb.exe list 2>$null) -match $id) { & wsb.exe stop --id $id 2>&1 | Out-Null }
}

$summary = Join-Path $results 'summary.txt'
if (-not (Test-Path $summary)) { Write-Host "No summary. See $results." -ForegroundColor Red; exit 1 }
Get-Content $summary | ForEach-Object { Write-Host $_ -ForegroundColor $(if ($_ -like 'FAIL*' -or $_ -like '*FAILED*') { 'Red' } else { 'Gray' }) }
Write-Host "Logs: $results"
if ((Get-Content $summary -Tail 1) -ne 'RESULT: all passed') { exit 1 }
