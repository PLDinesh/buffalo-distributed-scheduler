$ErrorActionPreference = 'Stop'

foreach ($name in @('SchedulerAgent', 'SchedulerManager')) {
    $svc = Get-Service -Name $name -ErrorAction SilentlyContinue
    if ($null -ne $svc) {
        if ($svc.Status -ne 'Stopped') {
            Stop-Service -Name $name -Force -ErrorAction SilentlyContinue
        }
        sc.exe delete $name | Out-Null
        Write-Host "Removed Windows service '$name'."
    } else {
        Write-Host "Windows service '$name' is not installed."
    }
}
