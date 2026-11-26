[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Release',
    [string] $DataDirectory = $(if ($env:HARNESSHUB_DATA_DIR) { $env:HARNESSHUB_DATA_DIR } else { Join-Path $env:LOCALAPPDATA 'HarnessHub' })
)
$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$executable = Join-Path $repositoryRoot "app\HarnessHub.Service\bin\$Configuration\net10.0\HarnessHub.Service.exe"
& $executable --stop --data-dir $DataDirectory
if ($LASTEXITCODE -ne 0) { throw 'No same-session development server was stopped. For an installed service, use Stop-Service HarnessHub.' }
