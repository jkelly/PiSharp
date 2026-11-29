#!/usr/bin/env pwsh
# Decision 0019 (PiSharp Desktop, P9): starts a published PiSharp Desktop folder (tools/desktop/publish-desktop.ps1) on a temporary data
# folder and checks that it runs: the host with --faux --port 0 --no-autostart (so no provider, no free-port clash and no HKCU Run entry),
# its /healthz and /v1/desk/status, then the app on the same data folder (PISHARP_DESKTOP_DATA), which must find that host and stay up.
# Both processes are stopped afterwards and the data folder is deleted. Use -SkipApp where no desktop session is available.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Folder,
    [int]$Seconds = 10,
    [switch]$SkipApp
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Folder = (Resolve-Path -LiteralPath $Folder).Path
$hostExe = Join-Path $Folder 'PiSharp.Desktop.Host.exe'
$appExe = Join-Path $Folder 'PiSharp.Desktop.exe'
$data = Join-Path ([IO.Path]::GetTempPath()) ('pisharp-desktop-smoke-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force -Path $data | Out-Null
$processes = [Collections.Generic.List[Diagnostics.Process]]::new()
try {
    $hostProcess = Start-Process -FilePath $hostExe -ArgumentList @('--faux', '--port', '0', '--data', "`"$data`"", '--no-autostart') -PassThru -WindowStyle Hidden `
        -RedirectStandardError (Join-Path $data 'smoke-host.err') -RedirectStandardOutput (Join-Path $data 'smoke-host.out')
    $processes.Add($hostProcess)
    $discovery = Join-Path $data 'host.json'
    $limit = [DateTime]::UtcNow.AddSeconds(30)
    while (-not (Test-Path -LiteralPath $discovery)) {
        if ($hostProcess.HasExited) { throw "The host exited with code $($hostProcess.ExitCode): $(Get-Content -Raw (Join-Path $data 'smoke-host.err'))" }
        if ([DateTime]::UtcNow -gt $limit) { throw 'The host wrote no host.json within 30 s.' }
        Start-Sleep -Milliseconds 200
    }
    $url = (Get-Content -LiteralPath $discovery -Raw | ConvertFrom-Json).url
    $health = Invoke-RestMethod -Uri "$url/healthz" -TimeoutSec 10
    if (-not $health.ok) { throw "/healthz answered $($health | ConvertTo-Json -Compress)." }
    $token = (Get-Content -LiteralPath (Join-Path $data 'token') -TotalCount 1).Trim()
    $status = Invoke-RestMethod -Uri "$url/v1/desk/status" -Headers @{ Authorization = "Bearer $token" } -TimeoutSec 10
    if (-not $status.faux) { throw '/v1/desk/status does not report the faux host.' }
    Write-Host "Host $($status.version) (pid $($hostProcess.Id)) answers on $url."

    if (-not $SkipApp) {
        $env:PISHARP_DESKTOP_DATA = $data
        try { $app = Start-Process -FilePath $appExe -PassThru }
        finally { Remove-Item Env:PISHARP_DESKTOP_DATA }
        $processes.Add($app)
        Start-Sleep -Seconds $Seconds
        if ($app.HasExited) { throw "The app exited with code $($app.ExitCode) within $Seconds s." }
        if ($hostProcess.HasExited) { throw "The host exited with code $($hostProcess.ExitCode) while the app ran." }
        # The app found the running host instead of starting another one on the same folder.
        $hosts = @(Get-Process -Name 'PiSharp.Desktop.Host' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $hostExe })
        if ($hosts.Count -ne 1) { throw "Expected one host from this folder, found $($hosts.Count)." }
        Invoke-RestMethod -Uri "$url/healthz" -TimeoutSec 10 | Out-Null
        Write-Host "App (pid $($app.Id)) and host both stayed up for $Seconds s."
    }
}
finally {
    foreach ($process in $processes) {
        if (-not $process.HasExited) { try { $process.Kill($true); $process.WaitForExit(10000) | Out-Null } catch { } }
    }
    Remove-Item -LiteralPath $data -Recurse -Force -ErrorAction SilentlyContinue
}
