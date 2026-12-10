#!/usr/bin/env pwsh
# Decision 0019 (PiSharp Desktop): end-to-end silent install, smoke-run, and silent uninstall
# verification for PiSharp.Desktop-<rid>-<version>-setup.exe.
#
#   ./tools/desktop/smoke-installer.ps1 -Installer artifacts/desktop/PiSharp.Desktop-win-x64-1.8.0-setup.exe -Seconds 15
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Installer,
    [int]$Seconds = 10,
    [switch]$SkipApp,
    [string]$AppIdGuid = '9F3E6B7E-4D7A-4A5B-9E8C-1D2C5F6A7B80'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Installer = (Resolve-Path -LiteralPath $Installer).Path
$installDir = Join-Path ([IO.Path]::GetTempPath()) ('pisharp-desktop-install-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$regKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{$AppIdGuid}_is1"
$uninstaller = Join-Path $installDir 'unins000.exe'

try {
    Write-Host "Installing $Installer silently to $installDir"
    $installProc = Start-Process -FilePath $Installer `
        -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/CURRENTUSER', '/NOICONS', "/DIR=`"$installDir`"") `
        -Wait -PassThru
    if ($installProc.ExitCode -ne 0) {
        throw "Installer exited with code $($installProc.ExitCode)."
    }

    foreach ($required in @('PiSharp.Desktop.exe', 'PiSharp.Desktop.Host.exe', 'WebView2Loader.dll', 'e_sqlite3.dll', 'LICENSE', 'THIRD-PARTY-NOTICES.md', 'unins000.exe')) {
        $path = Join-Path $installDir $required
        if (-not (Test-Path -LiteralPath $path)) {
            throw "Installed folder '$installDir' is missing '$required'."
        }
    }

    if (-not (Test-Path -LiteralPath $regKey)) {
        throw "Expected Uninstall registry key '$regKey' was not created."
    }
    $entry = Get-ItemProperty -LiteralPath $regKey
    $expectedLoc = $installDir.TrimEnd('\')
    $actualLoc = ([string]$entry.InstallLocation).TrimEnd('\')
    if ($actualLoc -ine $expectedLoc) {
        throw "Registry InstallLocation '$actualLoc' does not match '$expectedLoc'."
    }
    Write-Host "Verified installed files and Apps & Features entry ($($entry.DisplayName) $($entry.DisplayVersion))."

    & (Join-Path $PSScriptRoot 'smoke-desktop.ps1') -Folder $installDir -Seconds $Seconds -SkipApp:$SkipApp

    Write-Host "Uninstalling silently via $uninstaller"
    $uninstallProc = Start-Process -FilePath $uninstaller `
        -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') `
        -Wait -PassThru
    if ($uninstallProc.ExitCode -ne 0) {
        throw "Uninstaller exited with code $($uninstallProc.ExitCode)."
    }

    # Inno Setup's uninstaller copies itself to %TEMP% and finishes removing the app directory asynchronously.
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while ([DateTime]::UtcNow -lt $deadline) {
        $stillReg = Test-Path -LiteralPath $regKey
        $stillExe = Test-Path -LiteralPath (Join-Path $installDir 'PiSharp.Desktop.exe')
        $stillDir = Test-Path -LiteralPath $installDir
        if (-not $stillReg -and -not $stillExe -and -not $stillDir) { break }
        Start-Sleep -Milliseconds 250
    }
    if (Test-Path -LiteralPath $regKey) {
        throw "Uninstall registry key '$regKey' still exists after uninstall."
    }
    if (Test-Path -LiteralPath (Join-Path $installDir 'PiSharp.Desktop.exe')) {
        throw "PiSharp.Desktop.exe still exists in '$installDir' after uninstall."
    }
    if (Test-Path -LiteralPath $installDir) {
        throw "Install directory '$installDir' was not removed after uninstall."
    }
    Write-Host 'Verified silent install, smoke run, and clean uninstall.'
}
finally {
    if (Test-Path -LiteralPath $uninstaller) {
        try {
            Start-Process -FilePath $uninstaller -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') -Wait | Out-Null
            Start-Sleep -Seconds 2
        }
        catch { }
    }
    if (Test-Path -LiteralPath $installDir) {
        Remove-Item -LiteralPath $installDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
