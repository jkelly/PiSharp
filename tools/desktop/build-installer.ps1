#!/usr/bin/env pwsh
# Decision 0019 (PiSharp Desktop): compiles the Inno Setup 6 Windows installer
# (artifacts/desktop/PiSharp.Desktop-<rid>-<version>-setup.exe) from a published
# PiSharp Desktop folder produced by tools/desktop/publish-desktop.ps1.
#
#   ./tools/desktop/build-installer.ps1 -Folder artifacts/desktop/PiSharp.Desktop-win-x64-1.8.0
#   ./tools/desktop/build-installer.ps1 -Folder ... -Version 1.8.0 -Rid win-x64
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Folder,
    [string]$Version = '',
    [ValidateSet('win-x64', 'win-arm64')][string]$Rid = 'win-x64',
    [string]$OutputDirectory = 'artifacts/desktop',
    [string]$IsccPath = '',
    [string]$AppIdGuid = '9F3E6B7E-4D7A-4A5B-9E8C-1D2C5F6A7B80'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

function Resolve-Iscc {
    param([string]$ExplicitPath)
    if ($ExplicitPath -ne '') {
        if (-not (Test-Path -LiteralPath $ExplicitPath)) { throw "Inno Setup compiler not found at '$ExplicitPath'." }
        return (Resolve-Path -LiteralPath $ExplicitPath).Path
    }
    if ($env:ISCC_PATH -and (Test-Path -LiteralPath $env:ISCC_PATH)) {
        return (Resolve-Path -LiteralPath $env:ISCC_PATH).Path
    }
    $cmd = Get-Command 'iscc.exe' -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $candidates = @(
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
    )
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate)) { return $candidate }
    }
    throw 'Inno Setup 6 (ISCC.exe) was not found. Install Inno Setup 6 (https://jrsoftware.org/isinfo.php or choco install innosetup) or pass -IsccPath.'
}

$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$Folder = (Resolve-Path -LiteralPath $Folder).Path
foreach ($required in @('PiSharp.Desktop.exe', 'PiSharp.Desktop.Host.exe', 'WebView2Loader.dll', 'e_sqlite3.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $Folder $required))) {
        throw "Published folder '$Folder' is missing required file '$required'."
    }
}

$leaf = Split-Path -Leaf $Folder
if ($Version -eq '') {
    if ($leaf -cmatch '^PiSharp\.Desktop-(win-(?:x64|arm64))-(.+)$') {
        $Rid = $Matches[1]
        $Version = $Matches[2]
    }
    else {
        $appProject = Join-Path $repo 'src/PiSharp.Desktop/PiSharp.Desktop.csproj'
        $Version = (dotnet msbuild $appProject -nologo -getProperty:Version).Trim()
    }
}
if ($Version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?(-[0-9A-Za-z.-]+)?$') {
    throw "Invalid version '$Version'."
}
if ($AppIdGuid -cnotmatch '^[0-9A-Fa-f]{8}-([0-9A-Fa-f]{4}-){3}[0-9A-Fa-f]{12}$') {
    throw "Invalid AppIdGuid '$AppIdGuid'."
}

$coreVersion = ($Version -split '-', 2)[0]
$parts = @($coreVersion.Split('.'))
while ($parts.Count -lt 4) { $parts += '0' }
$numericVersion = ($parts[0..3]) -join '.'

$out = [IO.Path]::GetFullPath([IO.Path]::Combine($repo, $OutputDirectory))
New-Item -ItemType Directory -Force -Path $out | Out-Null

$baseName = "PiSharp.Desktop-$Rid-$Version-setup"
$installerPath = Join-Path $out "$baseName.exe"
if (Test-Path -LiteralPath $installerPath) { Remove-Item -LiteralPath $installerPath -Force }

$iscc = Resolve-Iscc -ExplicitPath $IsccPath
$issPath = Join-Path $PSScriptRoot 'installer.iss'

Write-Host "Building PiSharp Desktop installer ($Rid, $Version) with $iscc"
& $iscc '/Q' `
    "/DMyAppVersion=$Version" `
    "/DMyNumericVersion=$numericVersion" `
    "/DMyAppRid=$Rid" `
    "/DSourceDir=$Folder" `
    "/DOutputDir=$out" `
    "/DOutputBaseFilename=$baseName" `
    "/DAppIdGuid=$AppIdGuid" `
    $issPath

if (-not (Test-Path -LiteralPath $installerPath)) {
    throw "ISCC exited cleanly but did not produce '$installerPath'."
}
$bytes = (Get-Item -LiteralPath $installerPath).Length
if ($bytes -le 0) {
    throw "Generated installer '$installerPath' is empty."
}
$sha = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "Wrote $installerPath ($bytes bytes, sha256 $sha)"
