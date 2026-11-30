# Fails when a file that would be committed contains a term from the private deny list.
# The deny list (private-issues/deny.txt: one case-insensitive regular expression per line, # for comments) is
# gitignored, so what is being hidden never ships. Run before every commit:  pwsh -File tools\Check-Public.ps1
param([string]$DenyList = (Join-Path $PSScriptRoot '..\private-issues\deny.txt'))

$root = Resolve-Path (Join-Path $PSScriptRoot '..')
if (-not (Test-Path $DenyList)) { Write-Error "deny list not found: $DenyList"; exit 2 }
$terms = Get-Content $DenyList | Where-Object { $_ -and -not $_.StartsWith('#') }
$rx = [regex]::new('(' + ($terms -join ')|(') + ')', 'IgnoreCase')

Push-Location $root
try {
    # what a fresh first commit would hold: tracked or new files, minus anything .gitignore now excludes
    $all = git ls-files -co --exclude-standard
    # paths as arguments: through stdin PowerShell adds a carriage return that git echoes back quoted
    $ignored = @(git check-ignore --no-index -- @all)
    $files = $all | Where-Object { $ignored -notcontains $_ -and $_ -ne 'LICENSE' }   # LICENSE names the author on purpose
} finally { Pop-Location }
$hits = 0
foreach ($rel in $files) {
    $path = Join-Path $root $rel
    if (-not (Test-Path $path -PathType Leaf)) { continue }
    if ((Get-Item $path).Length -gt 5MB) { continue }
    $n = 0
    foreach ($line in [IO.File]::ReadLines($path)) {
        $n++
        foreach ($m in $rx.Matches($line)) { "${rel}:${n}: $($m.Value)"; $hits++ }
    }
    if ($rx.IsMatch($rel)) { "${rel}: (file name)"; $hits++ }
}
if ($hits) { Write-Host "$hits match(es): not ready to publish"; exit 1 }
Write-Host "clean: $($files.Count) files checked"
