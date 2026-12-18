#!/usr/bin/env pwsh
# Decision 0019 (PiSharp Desktop, P9): publishes the WPF app (src/PiSharp.Desktop) and its per-user host (src/PiSharp.Desktop.Host) into
# one self-contained folder, because the app starts PiSharp.Desktop.Host.exe from its own folder (docs/desktop-host-api.md, section 1),
# zips it as artifacts/desktop/PiSharp.Desktop-<rid>-<version>.zip, and (when Inno Setup 6 ISCC.exe is installed) builds the Windows
# installer artifacts/desktop/PiSharp.Desktop-<rid>-<version>-setup.exe. Windows only. Nothing is signed, installed or uploaded.
# Security review 2026-12-17 (M13): the release lists both files in SHA256SUMS and attests their build provenance (release.yml).
# Authenticode signing waits for a certificate (Azure Trusted Signing or SignPath, say): sign the PiSharp executables and DLLs in the
# folder before it is zipped, add a SignTool to installer.iss so Inno Setup signs the uninstaller, and sign the setup.exe it writes.
#
#   ./tools/desktop/publish-desktop.ps1                      # Release, win-x64, version from Directory.Build.props
#   ./tools/desktop/publish-desktop.ps1 -Version 1.8.0       # stamps that version
#   ./tools/desktop/publish-desktop.ps1 -NoZip               # skip portable zip
#   ./tools/desktop/publish-desktop.ps1 -NoInstaller         # skip Inno Setup installer
#   ./tools/desktop/publish-desktop.ps1 -RequireInstaller    # fail if Inno Setup 6 (ISCC.exe) is missing
#
# A RID-specific restore adds a runtime section to every packages.lock.json in the build graph. The script puts the lock files back as
# they were afterwards, so a local publish leaves the tree clean.
[CmdletBinding()]
param(
    [string]$Version = '',
    [ValidateSet('win-x64', 'win-arm64')][string]$Rid = 'win-x64',
    [string]$Configuration = 'Release',
    [string]$OutputDirectory = 'artifacts/desktop',
    [string]$PackageSource = '',
    [switch]$NoZip,
    [switch]$NoInstaller,
    [switch]$RequireInstaller,
    [string]$IsccPath = ''
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$appProject = Join-Path $repo 'src/PiSharp.Desktop/PiSharp.Desktop.csproj'
$hostProject = Join-Path $repo 'src/PiSharp.Desktop.Host/PiSharp.Desktop.Host.csproj'

if ($Version -eq '') {
    $Version = (dotnet msbuild $appProject -nologo -getProperty:Version).Trim()
}
if ($Version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?(-[0-9A-Za-z.-]+)?$') { throw "Invalid version '$Version'." }

$out = [IO.Path]::GetFullPath([IO.Path]::Combine($repo, $OutputDirectory))
$name = "PiSharp.Desktop-$Rid-$Version"
$staging = Join-Path $out 'staging'
$folder = Join-Path $out $name
$zip = Join-Path $out "$name.zip"
foreach ($path in @($staging, $folder)) { if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force } }
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
New-Item -ItemType Directory -Force -Path $staging, $folder | Out-Null

$common = @('-c', $Configuration, '-r', $Rid, '--self-contained', 'true', '--nologo', "-p:Version=$Version",
    '-p:RestoreLockedMode=false', '-p:DebugType=none', '-p:GenerateDocumentationFile=false')
if ($PackageSource -ne '') { $common += "-p:RestoreSources=$PackageSource" }

# Snapshot the lock files the RID-specific restore rewrites.
$locks = @{}
foreach ($root in @('src', 'tests')) {
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $repo $root) -Recurse -Filter 'packages.lock.json' -File) {
        $locks[$file.FullName] = [IO.File]::ReadAllBytes($file.FullName)
    }
}
try {
    Write-Host "Publishing PiSharp.Desktop.Host ($Rid, $Version)"
    dotnet publish $hostProject @common -o (Join-Path $staging 'host')
    Write-Host "Publishing PiSharp.Desktop ($Rid, $Version)"
    dotnet publish $appProject @common -o (Join-Path $staging 'app')
}
finally {
    $restored = 0
    foreach ($entry in $locks.GetEnumerator()) {
        if (-not (Test-Path -LiteralPath $entry.Key)) { continue }
        $now = [IO.File]::ReadAllBytes($entry.Key)
        if (-not [Linq.Enumerable]::SequenceEqual($now, [byte[]]$entry.Value)) {
            [IO.File]::WriteAllBytes($entry.Key, [byte[]]$entry.Value)
            $restored++
        }
    }
    if ($restored -gt 0) { Write-Host "Put back $restored packages.lock.json file(s) the RID-specific restore rewrote." }
}

# Merge: the app's files first, then the host's. Both are self-contained on the same runtime, so most shared files are identical. When they
# differ, the higher file version wins (an assembly loads when its version is at least the one referenced), else the app's copy stays.
Copy-Item -Path (Join-Path $staging 'app/*') -Destination $folder -Recurse -Force
$hostRoot = (Resolve-Path (Join-Path $staging 'host')).Path
$hostPrefix = $hostRoot.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
$conflicts = [Collections.Generic.List[string]]::new()
foreach ($file in Get-ChildItem -LiteralPath $hostRoot -Recurse -File) {
    $relative = $file.FullName.Substring($hostPrefix.Length)
    $target = Join-Path $folder $relative
    if (-not (Test-Path -LiteralPath $target)) {
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $target
        continue
    }
    if ((Get-FileHash -LiteralPath $target).Hash -eq (Get-FileHash -LiteralPath $file.FullName).Hash) { continue }
    $theirs = [Diagnostics.FileVersionInfo]::GetVersionInfo($file.FullName)
    $ours = [Diagnostics.FileVersionInfo]::GetVersionInfo($target)
    $hostVersion = [version]::new($theirs.FileMajorPart, $theirs.FileMinorPart, $theirs.FileBuildPart, $theirs.FilePrivatePart)
    $appVersion = [version]::new($ours.FileMajorPart, $ours.FileMinorPart, $ours.FileBuildPart, $ours.FilePrivatePart)
    if ($hostVersion -gt $appVersion) {
        Copy-Item -LiteralPath $file.FullName -Destination $target -Force
        $conflicts.Add("$relative (host $hostVersion over app $appVersion)")
    }
    else {
        $conflicts.Add("$relative (app $appVersion kept over host $hostVersion)")
    }
}
foreach ($conflict in $conflicts) { Write-Host "  differs: $conflict" }

foreach ($required in @('PiSharp.Desktop.exe', 'PiSharp.Desktop.Host.exe', 'WebView2Loader.dll', 'e_sqlite3.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $folder $required))) { throw "The published folder has no $required." }
}

# Licences: PiSharp's, the notices, and the texts of what the folder ships (THIRD-PARTY-NOTICES.md, "PiSharp Desktop").
Copy-Item -LiteralPath (Join-Path $repo 'LICENSE') -Destination $folder
Copy-Item -LiteralPath (Join-Path $repo 'THIRD-PARTY-NOTICES.md') -Destination $folder
$licenses = Join-Path $folder 'licenses'
New-Item -ItemType Directory -Force -Path $licenses | Out-Null
foreach ($text in @('CommunityToolkit.Mvvm.LICENSE.md', 'CommunityToolkit.Mvvm.ThirdPartyNotices.txt', 'AvalonEdit.LICENSE.txt',
        'Microsoft.Web.WebView2.LICENSE.txt', 'Microsoft.Web.WebView2.NOTICE.txt', 'Markdig.LICENSE.txt', 'Cronos.LICENSE.txt',
        'Microsoft.Data.Sqlite.LICENSE.txt', 'SQLitePCLRaw.LICENSE.txt', 'SQLitePCLRaw.NOTICE.txt', 'SQLite.NOTICE.txt',
        'durable-pi.LICENSE.txt', 'Jint.LICENSE.txt', 'Acornima.LICENSE.txt', 'Acornima.NOTICE.txt', 'jsdiff.LICENSE.txt',
        'ripgrep-ignore.LICENSE-MIT.txt', 'google-auth-library.LICENSE.txt', 'Microsoft.Extensions.AI.Abstractions.LICENSE.txt')) {
    $source = Join-Path $repo "third-party/$text"
    if (-not (Test-Path -LiteralPath $source)) { throw "Missing third-party/$text." }
    Copy-Item -LiteralPath $source -Destination $licenses
}
foreach ($text in @('xterm.LICENSE.txt', 'addon-fit.LICENSE.txt')) {
    Copy-Item -LiteralPath (Join-Path $repo "src/PiSharp.Desktop.Panels/Terminal/web/$text") -Destination $licenses
}
Copy-Item -LiteralPath (Join-Path $repo 'src/PiSharp.Web.Common/wwwroot/img/providers/LICENSE') -Destination (Join-Path $licenses 'lobe-icons.LICENSE.txt')

$readme = @"
PiSharp Desktop $Version ($Rid), experimental

Run PiSharp.Desktop.exe. It starts PiSharp.Desktop.Host.exe from this folder when no host is running, and the host adds itself
to your sign-in programs (HKCU Run, "PiSharp Desktop Host") so Agent Tasks run while the window is closed.

Needs the Microsoft Edge WebView2 Runtime for the terminal panel (built into Windows 11; for Windows 10 see
https://developer.microsoft.com/microsoft-edge/webview2/). Data: %LOCALAPPDATA%\PiSharpDesktop, or PISHARP_DESKTOP_DATA.

Guide: https://github.com/jkelly/PiSharp/blob/main/docs/desktop.md
"@
[IO.File]::WriteAllText((Join-Path $folder 'README.txt'), ($readme -replace "`r?`n", "`r`n") + "`r`n", [Text.UTF8Encoding]::new($false))

Remove-Item -LiteralPath $staging -Recurse -Force
if (-not $NoZip) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($folder, $zip, [IO.Compression.CompressionLevel]::Optimal, $true)
    $bytes = (Get-Item -LiteralPath $zip).Length
    $sha = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "Wrote $zip ($bytes bytes, sha256 $sha)"
}
if (-not $NoInstaller) {
    $hasIscc = ($IsccPath -ne '') -or ($env:ISCC_PATH -and (Test-Path -LiteralPath $env:ISCC_PATH)) -or
        [bool](Get-Command 'iscc.exe' -ErrorAction SilentlyContinue) -or
        (Test-Path -LiteralPath (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe')) -or
        (Test-Path -LiteralPath (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')) -or
        (Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'))
    if ($hasIscc -or $RequireInstaller) {
        $installerArgs = @{
            Folder = $folder
            Version = $Version
            Rid = $Rid
            OutputDirectory = $OutputDirectory
        }
        if ($IsccPath -ne '') { $installerArgs.IsccPath = $IsccPath }
        & (Join-Path $PSScriptRoot 'build-installer.ps1') @installerArgs
    }
    else {
        Write-Warning 'Inno Setup 6 (ISCC.exe) not found; skipping Windows installer build. Install Inno Setup 6 or pass -RequireInstaller to enforce it.'
    }
}
Write-Host "Published folder: $folder"
