# Test-GrepoPgHba.ps1 — reload pg_hba.conf and verify the grepo login rules (spec section 3g).
# Safe to run more than once. Works in PowerShell ISE (no interactive password prompts).

$ErrorActionPreference = 'Continue'
$psql = 'C:\Program Files\PostgreSQL\18\bin\psql.exe'

cls

function Invoke-Psql {
    param([string]$User, [string]$Db, [string]$Sql)
    # -w: never prompt (ISE has no console input); passwords come from %APPDATA%\postgresql\pgpass.conf
    $out = & $psql -h 127.0.0.1 -U $User -d $Db -w -At -c $Sql 2>&1 | ForEach-Object { "$_" }
    [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = ($out -join "`n") }
}

function Show-Result {
    param([string]$Name, [bool]$Pass, [string]$Detail)
    $color = if ($Pass) { 'Green' } else { 'Red' }
    $tag   = if ($Pass) { 'PASS' } else { 'FAIL' }
    Write-Host ("[{0}] {1}" -f $tag, $Name) -ForegroundColor $color
    if ($Detail) { Write-Host ("       " + $Detail) }
}

if (-not (Test-Path $psql)) { Write-Host "psql not found at $psql" -ForegroundColor Red; return }

# 1. Reload configuration (no restart)
$r = Invoke-Psql -User postgres -Db postgres -Sql 'select pg_reload_conf();'
Show-Result '1. Reload pg_hba.conf' ($r.ExitCode -eq 0 -and $r.Output -eq 't') $r.Output

# 2. Parse errors in pg_hba.conf (expect none)
$r = Invoke-Psql -User postgres -Db postgres -Sql "select line_number || ': ' || error from pg_hba_file_rules where error is not null;"
Show-Result '2. pg_hba.conf parses without errors' ($r.ExitCode -eq 0 -and [string]::IsNullOrWhiteSpace($r.Output)) $r.Output

# 2b. Show the grepo rules as the server loaded them (expect 3 rows, first in the file)
$r = Invoke-Psql -User postgres -Db postgres -Sql "select line_number, type, database, user_name, address, auth_method from pg_hba_file_rules where 'grepo' = any(user_name) or 'grepo_reader' = any(user_name) order by line_number;"
Show-Result '2b. grepo rules loaded' ($r.ExitCode -eq 0 -and ($r.Output -split "`n").Count -eq 3) ("`n       " + ($r.Output -replace "`n", "`n       "))

# 3. grepo into its own database: expect success
$r = Invoke-Psql -User grepo -Db grepo -Sql 'select current_user;'
Show-Result '3. grepo -> grepo database allowed' ($r.ExitCode -eq 0 -and $r.Output -eq 'grepo') $r.Output

# 4. grepo_reader into its own database: expect success
$r = Invoke-Psql -User grepo_reader -Db grepo -Sql 'select current_user;'
Show-Result '4. grepo_reader -> grepo database allowed' ($r.ExitCode -eq 0 -and $r.Output -eq 'grepo_reader') $r.Output

# 5. grepo_reader into another database: expect "pg_hba.conf rejects connection"
#    A dummy password is supplied so psql does not prompt; the reject rule fires before the password is checked.
$env:PGPASSWORD = 'not-the-password'
$r = Invoke-Psql -User grepo_reader -Db postgres -Sql 'select 1;'
Remove-Item Env:PGPASSWORD
Show-Result '5. grepo_reader -> postgres database rejected' ($r.ExitCode -ne 0 -and $r.Output -match 'rejects connection') $r.Output

# 6. grepo into another database: expect rejection
$env:PGPASSWORD = 'not-the-password'
$r = Invoke-Psql -User grepo -Db postgres -Sql 'select 1;'
Remove-Item Env:PGPASSWORD
Show-Result '6. grepo -> postgres database rejected' ($r.ExitCode -ne 0 -and $r.Output -match 'rejects connection') $r.Output
