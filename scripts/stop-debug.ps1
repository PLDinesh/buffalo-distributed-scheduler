<#
.SYNOPSIS
    Stops the local Scheduler.Manager, Scheduler.Agent, React Vite UI processes,
    and Docker Compose infrastructure (PostgreSQL 18 + NATS + OpenObserve).

.PARAMETER CleanVolumes
    Also remove named persistent Docker volumes (deletes all local DB and log data).
#>
[CmdletBinding()]
param(
    [switch]$CleanVolumes
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $repoRoot

function Stop-ProcessTree([int]$TargetPid, [string]$Label) {
    $proc = Get-Process -Id $TargetPid -ErrorAction SilentlyContinue
    if ($null -ne $proc) {
        Write-Host "Stopping $Label (PID $TargetPid)..." -ForegroundColor Cyan
        & taskkill /PID $TargetPid /T /F 2>$null | Out-Null
    }
}

# 1. Stop processes recorded by start-debug.ps1
$pidFile = Join-Path $repoRoot '.debug-pids.json'
if (Test-Path $pidFile) {
    try {
        $entries = Get-Content -Path $pidFile -Raw | ConvertFrom-Json
        foreach ($entry in @($entries)) {
            if ($entry.pid) {
                $label = if ($entry.name) { [string]$entry.name } else { 'Process' }
                Stop-ProcessTree -TargetPid ([int]$entry.pid) -Label $label
            }
        }
    } catch {
        Write-Warning "Could not parse .debug-pids.json: $($_.Exception.Message)"
    }
    Remove-Item -Path $pidFile -Force -ErrorAction SilentlyContinue
}

# 2. Fallback sweep for lingering processes started without .debug-pids.json
$escapedRoot = [regex]::Escape($repoRoot)
try {
    $candidates = Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
        $_.ProcessId -ne $PID -and
        $_.CommandLine -and (
            $_.CommandLine -match 'Scheduler\.Manager' -or
            $_.CommandLine -match 'Scheduler\.Agent' -or
            ($_.CommandLine -match $escapedRoot -and $_.Name -in @('dotnet.exe', 'node.exe', 'powershell.exe', 'pwsh.exe'))
        )
    }
    foreach ($p in $candidates) {
        Stop-ProcessTree -TargetPid ([int]$p.ProcessId) -Label $p.Name
    }
} catch {
    Write-Warning "Fallback process sweep skipped: $($_.Exception.Message)"
}

# 3. Stop any listener still bound to dev ports 5000 (Manager) or 5173 (Vite UI)
foreach ($port in @(5000, 5173)) {
    try {
        $conns = Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue
        foreach ($conn in $conns) {
            if ($conn.OwningProcess -gt 0 -and $conn.OwningProcess -ne $PID) {
                Stop-ProcessTree -TargetPid ([int]$conn.OwningProcess) -Label "Port $port listener"
            }
        }
    } catch {
        # Ignore if Get-NetTCPConnection is unavailable
    }
}

# 4. Stop Docker Compose infrastructure
$composeFile = Join-Path $repoRoot 'deploy\docker-compose.yml'

if ($CleanVolumes) {
    Write-Host "Stopping containers and removing persistent volumes..." -ForegroundColor Yellow
    docker compose -f $composeFile down -v
} else {
    Write-Host "Stopping containers (preserving persistent volumes)..." -ForegroundColor Cyan
    docker compose -f $composeFile down
}

if ($LASTEXITCODE -ne 0) {
    throw "docker compose down failed with exit code $LASTEXITCODE."
}

Write-Host "Done." -ForegroundColor Green
