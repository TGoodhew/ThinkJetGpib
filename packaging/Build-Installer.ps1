<#
.SYNOPSIS
    Builds ThinkJetGpib's installer, ThinkJetGpib-Setup-<version>.exe, with Inno Setup.

.DESCRIPTION
    1. Runs the unit tests (unless -SkipTests).
    2. Generates the driver's font DLL, TJ2225.DLL (packaging\FontDll), into dist\driver-stage and signs it,
       when there is a signing script: application control policies such as Smart App Control block an
       unsigned driver DLL, and then nothing prints.
    3. Publishes ThinkJetGpib.exe, Release win-x86, self-contained single file, stamped with -Version and
       carrying that DLL, into dist\installer-stage, and checks the exe says it is that version.
    4. Signs it (Sign-OwnFiles.ps1), when there is a signing script.
    5. Compiles packaging\ThinkJetGpib.iss into dist\. Inno Setup signs Setup and the uninstaller it builds
       with the same script.

    The signing script is given the files to sign, and must sign and timestamp them and fail if it cannot.
    The signing account and its tools live outside this repository, so the script's path is given here, or
    in THINKJETGPIB_SIGN_SCRIPT, never written into it. Without one the build is unsigned, and says so.

    Nothing NI publishes is in the package. Setup checks for NI-VISA before it installs anything.

.EXAMPLE
    ./packaging/Build-Installer.ps1
.EXAMPLE
    ./packaging/Build-Installer.ps1 -Version 0.2.0 -SignScript C:\signing\Sign-Files.ps1
#>
[CmdletBinding()]
param(
    [string] $Version,
    [switch] $SkipTests,
    [string] $OutputDir,
    [string] $SignScript = $env:THINKJETGPIB_SIGN_SCRIPT,
    [string] $Iscc = (@("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
                        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1)
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
if (-not $OutputDir) { $OutputDir = Join-Path $repo 'dist' }
$project = Join-Path $repo 'src\ThinkJetGpib\ThinkJetGpib.csproj'
$stage = Join-Path $OutputDir 'installer-stage'
$driverStage = Join-Path $OutputDir 'driver-stage'

function Write-Step([string] $text) { Write-Host "==> $text" -ForegroundColor Cyan }

if (-not $Version) {
    $Version = ([xml](Get-Content $project)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}
if ($Version -notmatch '^\d+\.\d+\.\d+([-.].+)?$') { throw "Version '$Version' is not an X.Y.Z version." }
if (-not $Iscc) { throw 'Inno Setup 6 was not found. Install it (winget install JRSoftware.InnoSetup), or pass -Iscc.' }

# ---- 1. test --------------------------------------------------------------------------------------
if (-not $SkipTests) {
    Write-Step 'Running the unit tests'
    & dotnet test (Join-Path $repo 'tests\ThinkJetGpib.Tests') -c Release --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "tests failed (exit $LASTEXITCODE)" }
}

# ---- 2. font DLL ----------------------------------------------------------------------------------
Write-Step "Generating TJ2225.DLL -> $driverStage"
if (Test-Path $driverStage) { Remove-Item -LiteralPath $driverStage -Recurse -Force }
New-Item -ItemType Directory -Force $driverStage | Out-Null
$fontDll = Join-Path $driverStage 'TJ2225.DLL'
& dotnet run --project (Join-Path $PSScriptRoot 'FontDll') -c Release -v q -- $fontDll
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $fontDll)) { throw "generating TJ2225.DLL failed (exit $LASTEXITCODE)" }
if ($SignScript) {
    Write-Step 'Signing TJ2225.DLL'
    & (Join-Path $PSScriptRoot 'Sign-OwnFiles.ps1') -Directory $driverStage -SignScript $SignScript
}

# ---- 3. publish -----------------------------------------------------------------------------------
Write-Step "Publishing ThinkJetGpib.exe $Version -> $stage"
if (Test-Path $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
& dotnet publish $project -c Release "-p:Version=$Version" "-p:FontDll=$fontDll" -o $stage --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "publish failed (exit $LASTEXITCODE)" }
Get-ChildItem $stage -Recurse -Include *.pdb | Remove-Item -Force

$exe = Join-Path $stage 'ThinkJetGpib.exe'
if (-not (Test-Path $exe)) { throw "The publish produced no ThinkJetGpib.exe in $stage." }
$extra = @(Get-ChildItem $stage -File | Where-Object Name -ne 'ThinkJetGpib.exe')
if ($extra) { throw "Expected a single-file publish, but $stage also has: $($extra.Name -join ', ')" }

# The exe asks for administrator rights, so its version is read from the file rather than by running it.
$reported = ((Get-Item $exe).VersionInfo.ProductVersion -split '\+')[0]
if ($reported -ne $Version) { throw "The published ThinkJetGpib.exe says it is '$reported', not $Version." }
Write-Host ("    ThinkJetGpib.exe {0}: {1:N1} MB" -f $reported, ((Get-Item $exe).Length / 1MB))

# ---- 4. sign --------------------------------------------------------------------------------------
if ($SignScript) {
    Write-Step 'Signing ThinkJetGpib.exe'
    & (Join-Path $PSScriptRoot 'Sign-OwnFiles.ps1') -Directory $stage -SignScript $SignScript
}
else {
    Write-Warning 'Not signed: no -SignScript and no THINKJETGPIB_SIGN_SCRIPT.'
}

# ---- 5. compile -----------------------------------------------------------------------------------
Write-Step 'Compiling the installer'
$defines = [ordered]@{
    AppVersion  = $Version
    # The four-part number Windows shows in the file's properties.
    FileVersion = ($Version -replace '[+-].*$', '') + '.0'
    StageDir    = $stage
    OutputDir   = $OutputDir
    RepoDir     = $repo
}
$arguments = @($defines.GetEnumerator() | ForEach-Object { "/D$($_.Key)=$($_.Value)" })
if ($SignScript) {
    # Inno Setup runs this for Setup and for the uninstaller it builds into it; $f is the file, $q a quote.
    $shell = (Get-Process -Id $PID).Path
    $arguments += '/DSign', "/Sthinkjetgpib=`$q$shell`$q -NoProfile -ExecutionPolicy Bypass -File `$q$((Resolve-Path $SignScript).Path)`$q `$f"
}
$arguments += Join-Path $PSScriptRoot 'ThinkJetGpib.iss'
& $Iscc /Q @arguments
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed (exit $LASTEXITCODE)." }

$package = Join-Path $OutputDir "ThinkJetGpib-Setup-$Version.exe"
if (-not (Test-Path $package)) { throw "Inno Setup reported success but $package is not there." }
if ($SignScript) {
    $signature = Get-AuthenticodeSignature $package
    if ($signature.Status -ne 'Valid') { throw "$package is not validly signed ($($signature.Status))." }
}
$hash = (Get-FileHash $package -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host ("    {0}: {1:N1} MB, SHA-256 {2}" -f (Split-Path $package -Leaf), ((Get-Item $package).Length / 1MB), $hash)

# For callers that attach it to a release.
$package
