<#
.SYNOPSIS
    Starts local debugging infrastructure (PostgreSQL 18 + NATS + OpenObserve) and optionally
    launches Scheduler.Manager, Scheduler.Agent, and the React Vite UI.

.PARAMETER InfraOnly
    Start only Docker containers (PostgreSQL 18, NATS, and OpenObserve) for IDE debugging.

.PARAMETER NoUi
    Do not start the React Vite dev server.

.PARAMETER NoAgent
    Do not start the Scheduler.Agent worker.
#>
[CmdletBinding()]
param(
    [switch]$InfraOnly,
    [switch]$NoUi,
    [switch]$NoAgent
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $repoRoot

$envFile = Join-Path $repoRoot '.env'
$envExample = Join-Path $repoRoot '.env.example'

if (-not (Test-Path $envFile)) {
    if (Test-Path $envExample) {
        Copy-Item -Path $envExample -Destination $envFile
        Write-Host "Created .env from .env.example." -ForegroundColor Yellow
    } else {
        Write-Warning ".env.example not found; using compose defaults."
    }
}

# Load .env variables into current process environment
if (Test-Path $envFile) {
    foreach ($line in Get-Content $envFile) {
        $trimmed = $line.Trim()
        if ([string]::IsNullOrWhiteSpace($trimmed) -or $trimmed.StartsWith('#')) {
            continue
        }
        $eqIdx = $trimmed.IndexOf('=')
        if ($eqIdx -gt 0) {
            $key = $trimmed.Substring(0, $eqIdx).Trim()
            $val = $trimmed.Substring($eqIdx + 1).Trim()
            [System.Environment]::SetEnvironmentVariable($key, $val, 'Process')
        }
    }
}

$composeFile = Join-Path $repoRoot 'deploy\docker-compose.yml'
Write-Host "Starting PostgreSQL 18, NATS, and OpenObserve containers..." -ForegroundColor Cyan
docker compose -f $composeFile up -d
if ($LASTEXITCODE -ne 0) {
    throw "docker compose up failed with exit code $LASTEXITCODE."
}

# Wait for PostgreSQL 18 to become healthy
Write-Host "Waiting for scheduler-postgres to become healthy..." -ForegroundColor Cyan
$maxAttempts = 30
$healthy = $false
for ($i = 1; $i -le $maxAttempts; $i++) {
    $status = (docker inspect --format '{{.State.Health.Status}}' scheduler-postgres 2>$null)
    if ($status -eq 'healthy') {
        $healthy = $true
        break
    }
    Start-Sleep -Seconds 2
}

if (-not $healthy) {
    throw "PostgreSQL container 'scheduler-postgres' did not become healthy within $($maxAttempts * 2) seconds."
}

Write-Host "PostgreSQL 18, NATS, and OpenObserve are running." -ForegroundColor Green

$pgUser = if ($env:POSTGRES_USER) { $env:POSTGRES_USER } else { 'scheduler' }
$pgDb = if ($env:POSTGRES_DB) { $env:POSTGRES_DB } else { 'scheduler' }
$pgPass = if ($env:POSTGRES_PASSWORD) { $env:POSTGRES_PASSWORD } else { 'change_me_local_dev' }
$adminPass = if ($env:SCHEDULER_ADMIN_PASSWORD) { $env:SCHEDULER_ADMIN_PASSWORD } else { 'Admin@12345!' }
$natsUrl = if ($env:NATS_URL) { $env:NATS_URL } else { 'nats://localhost:4222' }
$ooEnabled = if ($env:OPENOBSERVE_ENABLED) { $env:OPENOBSERVE_ENABLED } else { 'true' }
$ooUrl = if ($env:OPENOBSERVE_URL) { $env:OPENOBSERVE_URL } else { 'http://localhost:5080' }
$ooOrg = if ($env:OPENOBSERVE_ORG) { $env:OPENOBSERVE_ORG } else { 'default' }
$ooStream = if ($env:OPENOBSERVE_STREAM) { $env:OPENOBSERVE_STREAM } else { 'scheduler-logs' }
$ooUser = if ($env:OPENOBSERVE_USER) { $env:OPENOBSERVE_USER } else { 'root@scheduler.local' }
$ooPass = if ($env:OPENOBSERVE_PASSWORD) { $env:OPENOBSERVE_PASSWORD } else { 'OpenObserve@123!' }
$logDays = if ($env:LOG_RETENTION_DAYS) { $env:LOG_RETENTION_DAYS } else { '7' }
$logMaxGb = if ($env:LOG_MAX_SIZE_GB) { $env:LOG_MAX_SIZE_GB } else { '10' }

if (-not $InfraOnly) {
    $connStr = "Host=localhost;Port=5432;Database=$pgDb;Username=$pgUser;Password=$pgPass"
    $pidFile = Join-Path $repoRoot '.debug-pids.json'
    $startedProcesses = @()

    Write-Host "Launching Scheduler.Manager in a new PowerShell window..." -ForegroundColor Cyan
    $managerCmd = @"
Set-Location '$repoRoot'
`$env:ASPNETCORE_ENVIRONMENT = 'Development'
`$env:ConnectionStrings__SchedulerDb = '$connStr'
`$env:Scheduler__AutoMigrateOnStartup = 'true'
`$env:Scheduler__Nats__Url = '$natsUrl'
`$env:OPENOBSERVE_ENABLED = '$ooEnabled'
`$env:OPENOBSERVE_URL = '$ooUrl'
`$env:OPENOBSERVE_ORG = '$ooOrg'
`$env:OPENOBSERVE_STREAM = '$ooStream'
`$env:OPENOBSERVE_USER = '$ooUser'
`$env:OPENOBSERVE_PASSWORD = '$ooPass'
`$env:LOG_RETENTION_DAYS = '$logDays'
`$env:LOG_MAX_SIZE_GB = '$logMaxGb'
dotnet run --project src/Scheduler.Manager --urls http://localhost:5000
"@
    $mgrProc = Start-Process powershell -ArgumentList '-NoExit', '-Command', $managerCmd -PassThru
    $startedProcesses += @{ name = 'Scheduler.Manager'; pid = $mgrProc.Id }

    if (-not $NoAgent) {
        Write-Host "Launching Scheduler.Agent in a new PowerShell window..." -ForegroundColor Cyan
        $agentCmd = @"
Set-Location '$repoRoot'
`$env:DOTNET_ENVIRONMENT = 'Development'
`$env:Agent__ManagerBaseUrl = 'http://localhost:5000'
`$env:Agent__NatsUrl = '$natsUrl'
`$env:Agent__IsCoLocated = 'true'
`$env:OPENOBSERVE_ENABLED = '$ooEnabled'
`$env:OPENOBSERVE_URL = '$ooUrl'
`$env:OPENOBSERVE_ORG = '$ooOrg'
`$env:OPENOBSERVE_STREAM = '$ooStream'
`$env:OPENOBSERVE_USER = '$ooUser'
`$env:OPENOBSERVE_PASSWORD = '$ooPass'
`$env:LOG_RETENTION_DAYS = '$logDays'
`$env:LOG_MAX_SIZE_GB = '$logMaxGb'
dotnet run --project src/Scheduler.Agent
"@
        $agentProc = Start-Process powershell -ArgumentList '-NoExit', '-Command', $agentCmd -PassThru
        $startedProcesses += @{ name = 'Scheduler.Agent'; pid = $agentProc.Id }
    }

    if (-not $NoUi) {
        Write-Host "Launching React UI (Vite) in a new PowerShell window..." -ForegroundColor Cyan
        $uiDir = Join-Path $repoRoot 'ui'
        $uiCmd = @"
Set-Location '$uiDir'
if (-not (Test-Path 'node_modules')) { npm.cmd install }
npm.cmd run dev
"@
        $uiProc = Start-Process powershell -ArgumentList '-NoExit', '-Command', $uiCmd -PassThru
        $startedProcesses += @{ name = 'Scheduler.UI'; pid = $uiProc.Id }
    }

    $startedProcesses | ConvertTo-Json | Set-Content -Path $pidFile -Encoding UTF8
}

Write-Host ""
Write-Host "=== Local Debug Endpoints ===" -ForegroundColor Green
Write-Host "  PostgreSQL 18 : localhost:5432 (db=$pgDb, user=$pgUser)"
Write-Host "  NATS Broker   : $natsUrl"
Write-Host "  NATS Monitor  : http://localhost:8222"
Write-Host "  OpenObserve UI: $ooUrl ($ooUser / $ooPass)"
Write-Host "  Log Retention : ${logDays} days / ${logMaxGb} GB max"
if (-not $InfraOnly) {
    Write-Host "  Manager API   : http://localhost:5000"
    Write-Host "  Swagger UI    : http://localhost:5000/swagger"
    Write-Host "  Health / Ready: http://localhost:5000/health | http://localhost:5000/ready"
    if (-not $NoUi) {
        Write-Host "  Web UI        : http://localhost:5173"
    }
    Write-Host "  Default Admin : admin / $adminPass"
}
Write-Host ""
Write-Host "To stop containers: .\scripts\stop-debug.ps1" -ForegroundColor DarkGray
