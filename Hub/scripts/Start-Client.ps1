[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Release',
    [switch] $NoBuild,
    [switch] $Pause
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$clientProject = Join-Path $repositoryRoot 'app\HarnessHub.Host\HarnessHub.Host.csproj'
$clientExecutable = Join-Path $repositoryRoot "app\HarnessHub.Host\bin\$Configuration\net10.0-windows\HarnessHub.Host.exe"
$clientExitCode = 0

try {
    if (-not $NoBuild) {
        Write-Host "Building the desktop client ($Configuration)..." -ForegroundColor Cyan
        Push-Location -LiteralPath $repositoryRoot
        try {
            & dotnet.exe build $clientProject --configuration $Configuration
            if ($LASTEXITCODE -ne 0) {
                throw 'Client build failed. If the client is running, exit it from the tray before rebuilding.'
            }
        }
        finally {
            Pop-Location
        }
    }

    if (-not (Test-Path -LiteralPath $clientExecutable -PathType Leaf)) {
        throw "Client executable was not found. Run without -NoBuild first: $clientExecutable"
    }

    # The client owns its saved endpoint and tenant credential. Inherit launch defaults
    # unchanged; do not start a server, read its token, or replace the connection settings.
    $client = Start-Process -FilePath $clientExecutable -WorkingDirectory $repositoryRoot -PassThru
    Write-Host "Client launched (PID $($client.Id))." -ForegroundColor Green
    Write-Host 'The client uses its saved server connection. Server lifecycle is independent.'
}
catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    $clientExitCode = 1
}

if ($Pause) { Read-Host 'Press Enter to close this console' | Out-Null }
exit $clientExitCode
