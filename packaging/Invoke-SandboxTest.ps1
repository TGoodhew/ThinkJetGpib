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

.EXAMPLE
    ./packaging/Invoke-SandboxTest.ps1
#>
[CmdletBinding()]
param(
    [string] $Setup = (Get-ChildItem (Join-Path (Split-Path $PSScriptRoot -Parent) 'dist') -Filter 'ThinkJetGpib-Setup-*.exe' -ErrorAction SilentlyContinue |
                       Sort-Object LastWriteTime | Select-Object -Last 1).FullName,
    [int] $TimeoutMinutes = 15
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
