#Requires -RunAsAdministrator
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$service = Get-Service -Name HarnessHub -ErrorAction SilentlyContinue
if ($null -eq $service) { Write-Host 'HarnessHub service is not installed.'; return }
if ($service.Status -ne 'Stopped') {
    Stop-Service -Name HarnessHub
    $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
}
& sc.exe delete HarnessHub
if ($LASTEXITCODE -ne 0) { throw 'Windows service removal failed.' }
Write-Host 'Removed the Windows service registration. The server files, data directory and credentials were retained.'
