param(
    [string]$InstallRoot = $PSScriptRoot,
    [switch]$StartServices
)

$ErrorActionPreference = 'Stop'

$managerExe = Join-Path $InstallRoot 'manager\Scheduler.Manager.exe'
$agentExe = Join-Path $InstallRoot 'agent\Scheduler.Agent.exe'

if (-not (Test-Path $managerExe)) {
    throw "Scheduler.Manager.exe not found at '$managerExe'."
}
if (-not (Test-Path $agentExe)) {
    throw "Scheduler.Agent.exe not found at '$agentExe'."
}

function Register-ServiceIfMissing {
    param([string]$Name, [string]$DisplayName, [string]$BinPath)
    $existing = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($null -eq $existing) {
        sc.exe create $Name binPath= "`"$BinPath`"" start= auto DisplayName= "`"$DisplayName`"" | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to create Windows service '$Name'."
        }
        Write-Host "Registered Windows service '$Name'."
    } else {
        Write-Host "Windows service '$Name' already exists; updating binary path."
        sc.exe config $Name binPath= "`"$BinPath`"" start= auto | Out-Null
    }
}

Register-ServiceIfMissing -Name 'SchedulerManager' -DisplayName 'Distributed Job Scheduler Manager' -BinPath $managerExe
Register-ServiceIfMissing -Name 'SchedulerAgent' -DisplayName 'Distributed Job Scheduler Agent' -BinPath $agentExe

if ($StartServices) {
    Start-Service -Name 'SchedulerManager'
    Start-Service -Name 'SchedulerAgent'
    Write-Host 'Started SchedulerManager and SchedulerAgent services.'
}
