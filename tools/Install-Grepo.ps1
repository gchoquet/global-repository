<#
.SYNOPSIS
  Installs (or updates) grepo without waiting for running copies.

.DESCRIPTION
  bin\grepo.exe is a small launcher that starts the newest bin\versions\<stamp>\grepo.exe. This script:
    1. publishes the current code into versions\<stamp>.partial, then renames it (the launcher never picks a half-written one);
    2. installs the launcher when it is missing or changed (the first switch from the old single-folder install needs
       every grepo process stopped once: -StopAll does that, and the old build is kept as a version);
    3. restarts the tray so it runs the new version (agent sessions keep theirs until they restart);
    4. removes old versions nothing is running from, keeping the newest -Keep (default 2: the new one and one to roll back to).
  Roll back: rename or remove the newest folder under versions\ and restart the tray.

.EXAMPLE
  pwsh -File tools\Install-Grepo.ps1
.EXAMPLE
  pwsh -File tools\Install-Grepo.ps1 -StopAll      # first switch, or when the launcher itself changed and is in use
#>
param(
    [string]$Bin = (Join-Path $env:LOCALAPPDATA 'grepo\bin'),
    [int]$Keep = 2,
    [switch]$StopAll,
    [switch]$NoTrayRestart
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$versions = Join-Path $Bin 'versions'
New-Item -ItemType Directory -Force $versions | Out-Null

function Get-GrepoProcesses {
    Get-CimInstance Win32_Process -Filter "Name='grepo.exe'" |
        Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($Bin, [StringComparison]::OrdinalIgnoreCase) }
}
function Stop-Grepo($procs, $what) {
    foreach ($p in $procs) {
        Write-Host "  stopping $what (pid $($p.ProcessId)): $($p.CommandLine)"
        try { Stop-Process -Id $p.ProcessId -Force -ErrorAction Stop } catch { }
    }
    if ($procs) { Start-Sleep -Milliseconds 800 }
}

# 1. the new version
$stamp = Get-Date -Format 'yyyy-MM-dd-HHmmss'
$partial = Join-Path $versions "$stamp.partial"
Write-Host "Publishing grepo into versions\$stamp"
dotnet publish (Join-Path $repo 'src\Grepo.Cli') -c Release -o $partial --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw "publish failed (exit $LASTEXITCODE); nothing changed. Folder left for a look: $partial" }

# 2. the launcher (publish to a staging folder; copy into bin only when missing or different)
$stage = Join-Path $env:TEMP "grepo-launcher-$stamp"
dotnet publish (Join-Path $repo 'src\Grepo.Launcher') -c Release -o $stage --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw "launcher publish failed (exit $LASTEXITCODE)" }
$marker = Join-Path $Bin 'grepo-launcher.txt'
$isLauncher = Test-Path $marker
$changed = -not $isLauncher -or (Get-ChildItem $stage -File | Where-Object {
    $t = Join-Path $Bin $_.Name
    -not (Test-Path $t) -or (Get-FileHash $t).Hash -ne (Get-FileHash $_.FullName).Hash }).Count -gt 0

if ($changed) {
    $running = @(Get-GrepoProcesses)
    if ($running.Count -and -not $StopAll) {
        Rename-Item $partial (Join-Path $versions $stamp)
        throw ("The launcher has to be (re)installed, and $($running.Count) grepo process(es) run from $Bin. " +
               "Run again with -StopAll to stop them once (agent sessions reconnect on their next restart). " +
               "The new version is in versions\$stamp.")
    }
    Stop-Grepo $running 'grepo'
    if (-not $isLauncher) {
        # the old single-folder install: keep it as a version (rollback), named by when it was built
        $old = @(Get-ChildItem $Bin -File | Where-Object { $_.Name -notin 'grepo-home.txt' })
        $oldDirs = @(Get-ChildItem $Bin -Directory | Where-Object { $_.Name -ne 'versions' })
        if ($old.Count) {
            $dll = Join-Path $Bin 'grepo.dll'
            $when = if (Test-Path $dll) { (Get-Item $dll).LastWriteTime } else { Get-Date }
            $was = Join-Path $versions ($when.ToString('yyyy-MM-dd-HHmmss'))
            New-Item -ItemType Directory -Force $was | Out-Null
            $old + $oldDirs | Move-Item -Destination $was
            Write-Host "  kept the previous install as versions\$(Split-Path -Leaf $was)"
        }
    }
    Copy-Item (Join-Path $stage '*') $Bin -Recurse -Force
    Set-Content $marker "the grepo.exe in this folder is the launcher; versions\ holds the installed builds" -Encoding utf8
    Write-Host "  launcher installed"
}
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
if (Test-Path $partial) { Rename-Item $partial (Join-Path $versions $stamp) }
if (-not (Test-Path (Join-Path $Bin 'grepo-home.txt'))) { Set-Content (Join-Path $Bin 'grepo-home.txt') $repo -Encoding ascii }
Write-Host "Installed versions\$stamp"

# 3. the tray onto the new version
if (-not $NoTrayRestart) {
    Stop-Grepo @(Get-GrepoProcesses | Where-Object { $_.CommandLine -match '\stray\s*$' }) 'the tray'
    if (Get-ScheduledTask -TaskName 'grepo watch' -ErrorAction SilentlyContinue) {
        Start-ScheduledTask -TaskName 'grepo watch'
        Write-Host "  tray restarted"
    }
}

# 4. old versions nothing runs from (half-written ones from a failed run included)
$inUse = @(Get-GrepoProcesses | ForEach-Object { Split-Path -Parent $_.ExecutablePath })
$all = Get-ChildItem $versions -Directory | Sort-Object Name -Descending
$finished = $all | Where-Object { $_.Name -notlike '*.partial' }
$keepNames = @($finished | Select-Object -First $Keep | ForEach-Object Name)
foreach ($d in $all) {
    if ($d.Name -in $keepNames) { continue }
    if ($inUse | Where-Object { $_ -ieq $d.FullName }) { Write-Host "  versions\$($d.Name) still in use; left for next time"; continue }
    try { Remove-Item $d.FullName -Recurse -Force -ErrorAction Stop; Write-Host "  removed versions\$($d.Name)" }
    catch { Write-Host "  versions\$($d.Name) could not be removed yet: $($_.Exception.Message)" }
}
