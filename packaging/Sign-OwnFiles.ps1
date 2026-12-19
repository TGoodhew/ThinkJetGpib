<#
.SYNOPSIS
    Signs ThinkJetGpib's own program in a folder with a maintainer's signing script, and checks it is signed.

.DESCRIPTION
    Only this repository's own binaries are signed: ThinkJetGpib.exe and the driver's TJ2225.DLL. A file that already carries a valid
    signature is not signed again.

    The signing script is given the files to sign, and must sign and timestamp them and fail if it cannot. The
    signing account and its tools live outside this repository, so its path is passed in (or comes from
    THINKJETGPIB_SIGN_SCRIPT), never written here. GPIB-MCP and ManualForge sign the same way.

.EXAMPLE
    ./packaging/Sign-OwnFiles.ps1 -Directory .\dist\installer-stage -SignScript C:\signing\Sign-Files.ps1
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Directory,
    [Parameter(Mandatory)][string] $SignScript
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path $SignScript)) { throw "No signing script at $SignScript." }

$own = @(Get-ChildItem $Directory -File | Where-Object { $_.Name -match '^(ThinkJetGpib\.exe|TJ2225\.DLL)$' } | ForEach-Object FullName)
if (-not $own) { throw "No ThinkJetGpib.exe or TJ2225.DLL in $Directory to sign." }

$toSign = @($own | Where-Object { (Get-AuthenticodeSignature $_).Status -ne 'Valid' })
if ($toSign) {
    & $SignScript @toSign
    if (-not $?) { throw "The signing script failed." }
}

$unsigned = @($own | Where-Object { (Get-AuthenticodeSignature $_).Status -ne 'Valid' })
if ($unsigned) { throw "Still not validly signed: $($unsigned -join ', ')" }
Write-Host ("    {0} file(s) signed by {1}" -f $own.Count, (Get-AuthenticodeSignature $own[0]).SignerCertificate.Subject)
